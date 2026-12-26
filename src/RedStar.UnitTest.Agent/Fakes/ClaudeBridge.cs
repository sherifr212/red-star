using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using RedStar.Agent.Orchestration;

namespace RedStar.UnitTest.Agent.Fakes;

/// <summary>
/// The real <c>claude</c> CLI for the <c>Claude</c> test category: where it is, which model the tests use, and a
/// <see cref="FactAttribute"/> that skips when it can't run.
/// </summary>
internal static class ClaudeCli
{
    private static readonly Lazy<string?> Found = new(() => ClaudeCodeAgentConnector.FindCli("claude"));

    /// <summary>The <c>claude</c> executable on PATH, or null.</summary>
    public static string? Path => Found.Value;

    /// <summary>The model the tests ask for: <c>REDSTAR_CLAUDE_TEST_MODEL</c>, or <c>haiku</c> (fast and cheap).</summary>
    public static string Model =>
        System.Environment.GetEnvironmentVariable("REDSTAR_CLAUDE_TEST_MODEL") is { Length: > 0 } model ? model : "haiku";

    /// <summary>Why the Claude tests can't run here, or null when they can.</summary>
    public static string? SkipReason =>
        System.Environment.GetEnvironmentVariable("REDSTAR_CLAUDE_TESTS") == "0"
            ? "REDSTAR_CLAUDE_TESTS=0 turns the Claude tests off."
            : Path is null
                ? "The claude CLI is not on PATH; install and log in to Claude Code to run the Claude tests."
                : null;
}

/// <summary>A test that needs the real <c>claude</c> CLI; skipped, with the reason, when it isn't available.</summary>
internal sealed class ClaudeFactAttribute : FactAttribute
{
    public ClaudeFactAttribute()
    {
        if (ClaudeCli.SkipReason is { } reason)
        {
            Skip = reason;
        }
    }
}

/// <summary>
/// Puts Claude behind <see cref="FakeModelServer"/>, so a real <c>redstar-agent</c> run (orchestrator and workers,
/// over the Kilo provider and the OpenAI SDK) is driven by a real model's decisions instead of a script. Each
/// chat-completions request becomes one <c>claude --print</c> call with no tools of its own, answered with one JSON
/// object: a tool call from the declared tools, or a final text.
/// </summary>
/// <remarks>
/// The request goes in on stdin (an orchestrator's instructions and tool schemas are too long for a Windows command
/// line), and <c>claude</c> runs in an empty temp folder with no session saved, so the repo's own CLAUDE.md and
/// settings stay out of it. Parallel requests (workers in the same stage) are separate processes. The answer is
/// asked for as plain JSON text, not with <c>--json-schema</c>: Claude Code implements that as a tool, which puts
/// Claude in tool-calling mode, where it tries the declared tools as its own, is told they don't exist and now and
/// then gives up on them.
/// </remarks>
internal static class ClaudeBridge
{
    private const string SystemPrompt =
        "You are the language model behind a chat-completions API, called by an agent program. The request on stdin " +
        "holds the program's instructions, the tools it declared and the conversation so far. You cannot call any " +
        "tool yourself. The program runs the declared tools for you: to use one, write the call in your answer and " +
        "the program shows you its result on its next request. Your entire reply must be exactly one JSON object and " +
        "nothing else, no prose and no code fence: either " +
        "{\"call\":{\"name\":\"<a declared tool>\",\"arguments\":{...matching its parameters...}}} or " +
        "{\"say\":\"<the final text for the user>\"}. Follow the program's instructions as if they were your own system prompt.";

    private static readonly Lazy<string> WorkFolder = new(() => AgentBuild.NewTempFolder("claude-bridge"));

    /// <summary>A <see cref="FakeModelServer"/> script that asks Claude for every answer.</summary>
    public static Func<ModelRequest, Task<ModelAnswer>> Script(string model) => request => AnswerAsync(request, model);

    public static async Task<ModelAnswer> AnswerAsync(ModelRequest request, string model)
    {
        var startInfo = new ProcessStartInfo(ClaudeCli.Path ?? throw new InvalidOperationException("claude is not on PATH."))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = WorkFolder.Value,
        };
        foreach (var argument in new[]
        {
            "--print", "--model", model, "--output-format", "json", "--no-session-persistence", "--tools", "",
            "--strict-mcp-config", "--system-prompt", SystemPrompt,
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(Render(request));
        process.StandardInput.Close();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(request.Aborted);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        var output = await stdout;
        var result = output.Length > 0 && output.TrimStart().StartsWith('{') ? JsonNode.Parse(output) : null;
        if (process.ExitCode != 0 || result?["is_error"]?.GetValue<bool>() != false || ParseAnswer(result["result"]?.GetValue<string>()) is not { } answer)
        {
            throw new InvalidOperationException($"claude failed (exit {process.ExitCode}): {Shorten(output)} {Shorten(await stderr)}");
        }

        return answer["call"] is JsonObject call && call["name"]?.GetValue<string>() is { Length: > 0 } name
            ? ModelAnswer.Call(name, call["arguments"] ?? new JsonObject())
            : ModelAnswer.Say(answer["say"]?.GetValue<string>() ?? "");
    }

    /// <summary>The request as plain text: instructions, declared tools, then the conversation.</summary>
    internal static string Render(ModelRequest request)
    {
        var text = new StringBuilder();
        text.AppendLine("# Instructions").AppendLine(request.Instructions).AppendLine();
        text.AppendLine("# Tools");
        foreach (var tool in request.Tools)
        {
            text.Append("- ").Append(tool.Name).Append(": ").AppendLine(tool.Description);
            text.Append("  parameters: ").AppendLine(tool.Parameters);
        }

        if (request.Tools.Count == 0)
        {
            text.AppendLine("(none: answer with 'say')");
        }

        text.AppendLine().AppendLine("# Conversation");
        foreach (var message in request.Messages.Where(m => m.Role is not ("system" or "developer")))
        {
            switch (message.Role)
            {
                case "tool":
                    text.Append("[result of ").Append(request.ToolNameOf(message) ?? "tool").AppendLine("]").AppendLine(message.Text);
                    break;
                case "assistant" when message.ToolCalls.Count > 0:
                    foreach (var call in message.ToolCalls)
                    {
                        text.Append("[assistant called ").Append(call.Name).Append("] ").AppendLine(call.Arguments);
                    }

                    break;
                default:
                    text.Append('[').Append(message.Role).AppendLine("]").AppendLine(message.Text);
                    break;
            }

            text.AppendLine();
        }

        return text.AppendLine("# Your turn")
            .AppendLine("Give the assistant's next message: a 'call' to one of the tools above, or the final 'say'.")
            .ToString();
    }

    /// <summary>The JSON object in Claude's reply, tolerating a code fence or words around it; null when there is none.</summary>
    private static JsonObject? ParseAnswer(string? text)
    {
        var start = text?.IndexOf('{') ?? -1;
        var end = text?.LastIndexOf('}') ?? -1;
        if (start < 0 || end < start)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text![start..(end + 1)]) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Shorten(string text) => text.Length > 600 ? text[..600] + "..." : text;
}
