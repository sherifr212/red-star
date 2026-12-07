using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;

using Microsoft.Extensions.AI;

namespace RedStar.Base.Agents.LMStudio;

/// <summary>
/// <see cref="IChatClient"/> over LM Studio's <em>native</em> <c>POST /api/v1/chat</c> -- the only endpoint
/// that accepts <c>integrations</c>, i.e. the only way to let the model use the MCP servers configured in
/// LM Studio's <c>mcp.json</c> (the OpenAI-compatible <c>/v1/chat/completions</c> has no MCP support). LM
/// Studio runs the whole tool loop server-side, so this client never executes a tool; it only forwards the
/// plugin ids and relays the stream.
///
/// Conversation state is held by the server: LM Studio returns a <c>response_id</c> in <c>chat.end</c> and
/// this client sends it back as <c>previous_response_id</c> on the next call, so only the newest user message
/// is ever sent (same model as <c>ClaudeCodeChatClient</c> -- RedStar's own history becomes a shadow copy).
/// The system prompt is sent as <c>system_prompt</c> on the first turn only, for the same reason. One
/// instance therefore represents exactly one conversation.
///
/// Mapping onto <see cref="ChatResponseUpdate"/>: <c>reasoning.delta</c> -> <see cref="TextReasoningContent"/>,
/// <c>message.delta</c> -> text, <c>chat.end</c> -> <see cref="UsageContent"/>; <c>tool_call.*</c> events become
/// content-less updates whose <see cref="ChatResponseUpdate.RawRepresentation"/> is the original JSON string,
/// which <see cref="LMStudioAgentResponseExtractor"/> turns into tool-status labels. <c>context_length</c> is
/// deliberately never sent: LM Studio treats it as a load parameter and, with JIT loading disabled, rejects
/// the request with <c>model_not_found</c> even though the model is loaded (observed on 0.4.x).
/// </summary>
public sealed class LMStudioNativeChatClient : IChatClient
{
    private readonly HttpClient _httpClient;
    private readonly Uri _endpoint;
    private readonly string? _apiKey;
    private readonly string _modelId;
    private readonly IReadOnlyList<string> _pluginIds;
    private string? _previousResponseId;

    public LMStudioNativeChatClient(
        HttpClient httpClient, Uri endpoint, string? apiKey, string modelId, IReadOnlyList<string> pluginIds)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrEmpty(modelId);
        ArgumentNullException.ThrowIfNull(pluginIds);

        _httpClient = httpClient;
        _endpoint = endpoint;
        _apiKey = apiKey;
        _modelId = modelId;
        _pluginIds = pluginIds;
    }

    /// <summary>The <c>response_id</c> the next request will chain from; null before the first completed turn.</summary>
    public string? PreviousResponseId => _previousResponseId;

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var lastUser = messages.LastOrDefault(m => m.Role == ChatRole.User)
            ?? throw new InvalidOperationException("LMStudioNativeChatClient requires at least one user message.");
        var body = BuildRequestBody(lastUser, options);
        if (body is null)
        {
            throw new InvalidOperationException("LMStudioNativeChatClient requires a non-empty user message.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(_apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException(
                $"LM Studio /api/v1/chat returned {(int)response.StatusCode} {response.ReasonPhrase}: {errorBody}", null, response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? streamError = null;
        var producedText = false;
        var data = new StringBuilder();

        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length > 0)
            {
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0)
                    {
                        data.Append('\n');
                    }

                    data.Append(line.AsSpan(5).TrimStart());
                }

                continue; // "event:" lines are redundant -- the payload carries its own "type".
            }

            if (data.Length == 0)
            {
                continue;
            }

            var json = data.ToString();
            data.Clear();

            if (LMStudioStreamEvent.TryParse(json) is not { } evt)
            {
                continue;
            }

            switch (evt.Type)
            {
                case LMStudioStreamEvent.ReasoningDelta when !string.IsNullOrEmpty(evt.Content):
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(evt.Content)]) { RawRepresentation = json };
                    break;

                case LMStudioStreamEvent.MessageDelta when !string.IsNullOrEmpty(evt.Content):
                    producedText = true;
                    yield return new ChatResponseUpdate(ChatRole.Assistant, evt.Content) { RawRepresentation = json };
                    break;

                case LMStudioStreamEvent.ToolCallStart:
                case LMStudioStreamEvent.ToolCallArguments:
                case LMStudioStreamEvent.ToolCallSuccess:
                case LMStudioStreamEvent.ToolCallFailure:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, (string?)null) { RawRepresentation = json };
                    break;

                case LMStudioStreamEvent.Error:
                    streamError = evt.ErrorMessage ?? "unknown error";
                    break;

                case LMStudioStreamEvent.ChatEnd:
                    _previousResponseId = evt.ResponseId ?? _previousResponseId;
                    var end = new ChatResponseUpdate(ChatRole.Assistant, (string?)null)
                    {
                        RawRepresentation = json,
                        ResponseId = evt.ResponseId,
                    };
                    if (evt.OutputTokens is { } output)
                    {
                        end.Contents.Add(new UsageContent(new UsageDetails
                        {
                            InputTokenCount = evt.InputTokens,
                            OutputTokenCount = output,
                        }));
                    }

                    yield return end;
                    break;
            }
        }

        // The docs say the stream continues after an "error" event and chat.end still carries the partial
        // output -- so only surface it when nothing usable came out, instead of discarding a partial answer.
        if (streamError is not null && !producedText)
        {
            throw new InvalidOperationException($"LM Studio reported an error: {streamError}");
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

    public void Dispose()
    {
    }

    private JsonObject? BuildRequestBody(ChatMessage userMessage, ChatOptions? options)
    {
        var items = new JsonArray();
        foreach (var content in userMessage.Contents)
        {
            switch (content)
            {
                case TextContent { Text.Length: > 0 } text:
                    items.Add(new JsonObject { ["type"] = "text", ["content"] = text.Text });
                    break;
                case DataContent data when data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase):
                    items.Add(new JsonObject { ["type"] = "image", ["data_url"] = data.Uri.ToString() });
                    break;
            }
        }

        if (items.Count == 0)
        {
            return null;
        }

        var onlyText = items.Count == 1 && items[0]!["type"]!.GetValue<string>() == "text";
        var body = new JsonObject
        {
            ["model"] = _modelId,
            ["input"] = onlyText ? items[0]!["content"]!.GetValue<string>() : items,
            ["stream"] = true,
        };

        if (_pluginIds.Count > 0)
        {
            var integrations = new JsonArray();
            foreach (var id in _pluginIds)
            {
                integrations.Add(id);
            }

            body["integrations"] = integrations;
        }

        if (_previousResponseId is not null)
        {
            body["previous_response_id"] = _previousResponseId;
        }
        else if (!string.IsNullOrEmpty(options?.Instructions))
        {
            body["system_prompt"] = options.Instructions;
        }

        if (options?.Temperature is { } temperature)
        {
            body["temperature"] = temperature;
        }

        if (options?.TopP is { } topP)
        {
            body["top_p"] = topP;
        }

        if (options?.MaxOutputTokens is { } maxTokens)
        {
            body["max_output_tokens"] = maxTokens;
        }

        return body;
    }
}
