using System.Text.Json;

using RedStar.Agent.Tapes;

namespace RedStar.Agent.Context;

/// <summary>Reads typed values back out of tape entry payloads.</summary>
internal static class TapeProjection
{
    public static IEnumerable<RecordedToolCall> ReadCalls(TapeEntry entry) =>
        ReadArray<RecordedToolCall>(entry, TapeEntryKinds.ToolCall, "calls");

    public static IEnumerable<RecordedToolResult> ReadResults(TapeEntry entry) =>
        ReadArray<RecordedToolResult>(entry, TapeEntryKinds.ToolResult, "results");

    /// <summary>The human-readable text of an entry, for search, transcripts and display.</summary>
    public static string Describe(TapeEntry entry)
    {
        var p = entry.Payload;
        return entry.Kind switch
        {
            TapeEntryKinds.Message => $"{TapeJson.GetString(p, "role")}: {TapeJson.GetString(p, "content")}",
            TapeEntryKinds.ToolCall => string.Join(
                "; ",
                ReadCalls(entry).Select(c => $"call {c.Name}({c.Arguments.GetRawText()})")
                    .Prepend(TapeJson.GetString(p, "content") ?? "")
                    .Where(s => s.Length > 0)),
            TapeEntryKinds.ToolResult => string.Join("; ", ReadResults(entry).Select(r => $"{r.Name} -> {r.Output}")),
            TapeEntryKinds.Anchor => DescribeAnchor(entry),
            TapeEntryKinds.Event => $"event {entry.EventName}: {(p.TryGetProperty("data", out var d) ? d.GetRawText() : "")}",
            TapeEntryKinds.Error => $"error {TapeJson.GetString(p, "kind")}: {TapeJson.GetString(p, "message")}",
            _ => p.GetRawText(),
        };
    }

    public static string DescribeAnchor(TapeEntry anchor)
    {
        var state = anchor.GetAnchorState();
        if (state is null)
        {
            return $"anchor '{anchor.AnchorName}'";
        }

        var text = $"anchor '{anchor.AnchorName}' phase={state.Phase}: {state.Summary}";
        if (state.NextSteps.Count > 0)
        {
            text += $" | next: {string.Join("; ", state.NextSteps)}";
        }

        if (state.SourceIds.Count > 0)
        {
            text += $" | sources: {string.Join(", ", state.SourceIds.Select(id => "#" + id))}";
        }

        return text;
    }

    private static IEnumerable<T> ReadArray<T>(TapeEntry entry, string kind, string property)
    {
        if (entry.Kind != kind || entry.Payload.ValueKind != JsonValueKind.Object
            || !entry.Payload.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var item in array.EnumerateArray())
        {
            var value = item.Deserialize<T>(TapeJson.Options);
            if (value is not null)
            {
                yield return value;
            }
        }
    }
}