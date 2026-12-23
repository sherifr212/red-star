using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using Microsoft.Extensions.AI;

namespace RedStar.Base.Agents.ClaudeCode;

/// <summary>
/// Claude, through the <c>claude</c> CLI, as a plain chat model: each call sends the whole conversation and the
/// caller's tool declarations, and answers with text and/or <see cref="FunctionCallContent"/> for the caller to run.
/// For hosts that own the tool loop and the history themselves (<c>redstar-agent</c>), so they can run on a Claude
/// Code login instead of a model API.
/// </summary>
/// <remarks>
/// <para><b>Versus <see cref="ClaudeCodeChatClient"/>.</b> That one drives Claude Code as an <em>agent</em>: its own
/// session, its own tools, only the newest user message sent. This one is stateless and gives Claude Code no tools
/// (<see cref="StatelessClaudeCodeProcessRunner"/>), so everything it knows is in the request.</para>
/// <para><b>Tool calls are text.</b> The CLI has no way to declare a caller's tools, so the request describes them and
/// asks for calls as one <c>&lt;tool_calls&gt;[...]&lt;/tool_calls&gt;</c> block. Text before the block streams as it
/// arrives; anything after it (a model inventing the results) is dropped. <c>--json-schema</c> is not used: Claude
/// Code implements it as a tool, which makes Claude try the declared tools as its own. A block that isn't valid is
/// asked for once more, with the reason, before the call fails.</para>
/// <para>Message bodies can hold anything (file contents, command output), so a <c>message</c> tag inside one is
/// escaped: no tool result can end its own message and forge a user turn.</para>
/// <para><b>Images</b> (<see cref="DataContent"/>) go in after the text, in order, and the conversation says where each
/// belongs. Claude Code takes JPEG, PNG, GIF and WebP; any other media, audio included, is refused, never dropped.</para>
/// </remarks>
public sealed class ClaudeCodeModelChatClient(IClaudeCodeProcessRunner runner) : IChatClient
{
    internal const string OpenTag = "<tool_calls>";
    internal const string CloseTag = "</tool_calls>";

    /// <summary>Claude Code's system prompt for these calls. One line without quotes, because it is a command-line
    /// argument that may pass through an npm <c>claude.cmd</c> shim; everything else goes over stdin.</summary>
    internal const string SystemPrompt =
        "You are the language model inside an agent program. The input holds the program's instructions, the tools it " +
        "declares and the conversation so far. Follow the program's instructions as your own system prompt. You have " +
        "no tools of your own: the program runs the declared tools for you when you ask for them in the format the " +
        "input describes, and shows you the results in its next request.";

    private const int Attempts = 2;

    private static readonly string[] ImageTypes = ["image/jpeg", "image/png", "image/gif", "image/webp"];

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var tools = options?.Tools?.OfType<AIFunctionDeclaration>().ToList() ?? [];
        var conversation = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        var images = conversation.SelectMany(m => m.Contents).OfType<DataContent>().ToList();
        if (images.Find(i => !ImageTypes.Contains(i.MediaType)) is { } unsupported)
        {
            throw new NotSupportedException($"Claude Code takes images ({string.Join(", ", ImageTypes)}), not '{unsupported.MediaType}'.");
        }

        var prompt = Render(conversation, options?.Instructions, tools);
        var saidSomething = false;
        for (var attempt = 1; ; attempt++)
        {
            var text = new StringBuilder();
            var emitted = 0;
            var blockStart = -1;
            var silent = attempt > 1 && saidSomething; // the first attempt's text already went out
            ClaudeCodeResultMessage? result = null;

            await foreach (var line in runner.SendAsync(prompt, images, SystemPrompt, cancellationToken).ConfigureAwait(false))
            {
                if (ClaudeCodeStreamJsonParser.TryParseLine(line) is not { } parsed)
                {
                    continue;
                }

                if (parsed.Result is { } final)
                {
                    if (final.IsError)
                    {
                        throw new ClaudeCodeProcessException(
                            0, $"claude reported an error (subtype '{final.Subtype ?? "unknown"}'): {final.ResultText ?? "no details"}");
                    }

                    result = final;
                    break;
                }

                if (parsed.TextDelta is not { } delta)
                {
                    continue;
                }

                text.Append(delta);
                if (blockStart >= 0)
                {
                    continue;
                }

                var (ready, block) = Scan(text.ToString(), tools.Count > 0);
                blockStart = block;
                if (ready > emitted)
                {
                    var chunk = text.ToString(emitted, ready - emitted);
                    emitted = ready;
                    if (!silent)
                    {
                        saidSomething = true;
                        yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
                    }
                }
            }

            if (result is null)
            {
                throw new ClaudeCodeProcessException(0, "claude ended without a result.");
            }

            if (text.Length == 0)
            {
                text.Append(result.ResultText); // no partial messages: the result line carries the whole answer
            }

            var answer = text.ToString();
            if (blockStart < 0 && tools.Count > 0)
            {
                blockStart = answer.IndexOf(OpenTag, StringComparison.Ordinal);
            }

            var end = blockStart < 0 ? answer.Length : blockStart;
            if (end > emitted && !silent)
            {
                saidSomething = true;
                yield return new ChatResponseUpdate(ChatRole.Assistant, answer[emitted..end]);
            }

            string? problem = null;
            if (blockStart >= 0)
            {
                problem = TryParseCalls(answer[(blockStart + OpenTag.Length)..], out var calls);
                if (problem is null)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [.. calls]);
                }
            }

            if (result.OutputTokens is { } outputTokens)
            {
                yield return new ChatResponseUpdate(
                    ChatRole.Assistant, [new UsageContent(new UsageDetails { OutputTokenCount = outputTokens })]);
            }

            if (problem is null)
            {
                yield break;
            }

            if (attempt == Attempts)
            {
                throw new InvalidOperationException($"Claude asked for a tool in a form that can't be read: {problem}");
            }

            prompt += $"\nYour previous answer to this request had an invalid {OpenTag} block: {problem} Answer again, with a valid one.\n";
        }
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            updates.Add(update);
        }

        return updates.ToChatResponse();
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose() => runner.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// How much of <paramref name="text"/> is certainly plain text, and where the tool block starts (-1 for none yet).
    /// An ending that could still grow into the opening tag is held back.
    /// </summary>
    internal static (int Ready, int BlockStart) Scan(string text, bool hasTools)
    {
        if (!hasTools)
        {
            return (text.Length, -1);
        }

        var block = text.IndexOf(OpenTag, StringComparison.Ordinal);
        if (block >= 0)
        {
            return (block, block);
        }

        for (var held = Math.Min(OpenTag.Length - 1, text.Length); held > 0; held--)
        {
            if (text.EndsWith(OpenTag[..held], StringComparison.Ordinal))
            {
                return (text.Length - held, -1);
            }
        }

        return (text.Length, -1);
    }

    /// <summary>Reads the calls after an opening tag; returns what is wrong with them, or null when they are fine.</summary>
    /// <remarks>Reads one JSON value and ignores the rest, so a closing tag inside an argument (a file's content, say)
    /// doesn't cut the call short.</remarks>
    internal static string? TryParseCalls(string block, out List<FunctionCallContent> calls)
    {
        calls = [];
        var start = block.IndexOfAny(['[', '{']);
        if (start < 0)
        {
            return "it holds no JSON.";
        }

        JsonElement root;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(block[start..]));
            root = JsonElement.ParseValue(ref reader);
        }
        catch (JsonException ex)
        {
            return $"it is not valid JSON ({ex.Message})";
        }

        foreach (var call in root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : [root])
        {
            if (call.ValueKind != JsonValueKind.Object
                || !call.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(name.GetString()))
            {
                return "each call must be an object with a 'name' and 'arguments'.";
            }

            var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (call.TryGetProperty("arguments", out var given) && given.ValueKind != JsonValueKind.Null)
            {
                if (given.ValueKind != JsonValueKind.Object)
                {
                    return $"the 'arguments' of {name.GetString()} must be a JSON object.";
                }

                foreach (var argument in given.EnumerateObject())
                {
                    arguments[argument.Name] = argument.Value.Clone();
                }
            }

            calls.Add(new FunctionCallContent("call_" + Guid.NewGuid().ToString("N")[..12], name.GetString()!, arguments));
        }

        return calls.Count == 0 ? "it holds no calls." : null;
    }

    /// <summary>The whole request as text: instructions, declared tools, conversation, and how to answer.</summary>
    internal static string Render(IEnumerable<ChatMessage> messages, string? instructions, IReadOnlyList<AIFunctionDeclaration> tools)
    {
        var text = new StringBuilder();
        text.Append("# Instructions\n").Append(instructions).Append("\n\n");
        if (tools.Count > 0)
        {
            text.Append("# Tools\n");
            foreach (var tool in tools)
            {
                text.Append("- ").Append(tool.Name).Append(": ").Append(tool.Description).Append('\n')
                    .Append("  parameters: ").Append(tool.JsonSchema.GetRawText()).Append('\n');
            }

            text.Append('\n');
        }

        text.Append("# Conversation\n");
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var image = 0;
        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextReasoningContent:
                        break; // a model's private reasoning is never replayed
                    case TextContent { Text.Length: > 0 } said:
                        AppendMessage(text, message.Role.Value, null, said.Text);
                        break;
                    case DataContent:
                        AppendMessage(text, message.Role.Value, null, $"(image {++image} of those attached after this text)");
                        break;
                    case FunctionCallContent call:
                        names[call.CallId] = call.Name;
                        AppendMessage(text, message.Role.Value, null, OpenTag + JsonSerializer.Serialize(
                            new[] { new { name = call.Name, arguments = call.Arguments ?? new Dictionary<string, object?>() } }, Json) + CloseTag);
                        break;
                    case FunctionResultContent result:
                        AppendMessage(text, "tool", names.GetValueOrDefault(result.CallId), result.Result switch
                        {
                            null => "",
                            string s => s,
                            JsonElement { ValueKind: JsonValueKind.String } s => s.GetString()!,
                            var other => JsonSerializer.Serialize(other, Json),
                        });
                        break;
                }
            }
        }

        text.Append("\n# Your turn\nWrite the assistant's next message.\n");
        if (tools.Count == 0)
        {
            return text.Append("Write only its text.\n").ToString();
        }

        return text
            .Append("To use tools, end the message with exactly one block in this form, and write nothing after it:\n")
            .Append(OpenTag).Append("[{\"name\":\"a declared tool\",\"arguments\":{}}]").Append(CloseTag).Append('\n')
            .Append("The block holds a JSON array (escape quotes, backslashes and line breaks inside strings), and each ")
            .Append("call's arguments match that tool's parameters. Never write a tool's result yourself: stop after the block and wait for it.\n")
            .Append("When you need no tool, write only the message's text, with no block and no JSON around it.\n")
            .ToString();
    }

    private static void AppendMessage(StringBuilder text, string role, string? tool, string body)
    {
        text.Append("<message role=\"").Append(role).Append('"');
        if (tool is not null)
        {
            text.Append(" tool=\"").Append(tool).Append('"');
        }

        text.Append(">\n")
            .Append(body
                .Replace("</message", "&lt;/message", StringComparison.OrdinalIgnoreCase)
                .Replace("<message", "&lt;message", StringComparison.OrdinalIgnoreCase))
            .Append("\n</message>\n");
    }
}
