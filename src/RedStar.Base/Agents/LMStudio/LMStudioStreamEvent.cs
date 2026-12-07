using System.Text.Json;

namespace RedStar.Base.Agents.LMStudio;

/// <summary>
/// One parsed SSE <c>data:</c> payload from LM Studio's native <c>POST /api/v1/chat</c> stream. Only the
/// fields RedStar uses are surfaced; unknown event types parse fine (just with <see cref="Type"/> set) so a
/// newer server adding events never breaks the client.
/// </summary>
public sealed record LMStudioStreamEvent(
    string Type,
    string? Content = null,
    string? Tool = null,
    string? Provider = null,
    string? Output = null,
    string? Reason = null,
    string? ErrorMessage = null,
    string? ResponseId = null,
    int? InputTokens = null,
    int? OutputTokens = null)
{
    public const string ChatEnd = "chat.end";
    public const string ReasoningDelta = "reasoning.delta";
    public const string MessageDelta = "message.delta";
    public const string ToolCallStart = "tool_call.start";
    public const string ToolCallArguments = "tool_call.arguments";
    public const string ToolCallSuccess = "tool_call.success";
    public const string ToolCallFailure = "tool_call.failure";
    public const string Error = "error";

    /// <summary>Parses one event's JSON, or null when it isn't a JSON object with a string <c>type</c>.</summary>
    public static LMStudioStreamEvent? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Str(root, "type") is not { } type)
            {
                return null;
            }

            var providerInfo = root.TryGetProperty("provider_info", out var pi) && pi.ValueKind == JsonValueKind.Object ? pi : (JsonElement?)null;
            var provider = providerInfo is { } p ? Str(p, "server_label") ?? Str(p, "plugin_id") : null;

            string? errorMessage = null;
            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                errorMessage = Str(err, "message");
            }

            string? responseId = null;
            int? inputTokens = null, outputTokens = null;
            if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object)
            {
                responseId = Str(result, "response_id");
                if (result.TryGetProperty("stats", out var stats) && stats.ValueKind == JsonValueKind.Object)
                {
                    inputTokens = Int(stats, "input_tokens");
                    outputTokens = Int(stats, "total_output_tokens");
                }
            }

            return new LMStudioStreamEvent(
                type, Str(root, "content"), Str(root, "tool") ?? ToolFromMetadata(root), provider,
                Str(root, "output"), Str(root, "reason"), errorMessage, responseId, inputTokens, outputTokens);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ToolFromMetadata(JsonElement root) =>
        root.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object ? Str(m, "tool_name") : null;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}
