using System.Text.Json;
using System.Text.Json.Serialization;

namespace RedStar.Agent.Tapes;

/// <summary>
/// The tape's entry kinds. A plain string (not an enum) so a tape written by a newer build with a kind this
/// build doesn't know still reads back -- unknown kinds are simply never projected into a view.
/// </summary>
internal static class TapeEntryKinds
{
    /// <summary>A conversation message. Payload: <c>{ role: "user"|"assistant", content, reasoning? }</c>.</summary>
    public const string Message = "message";

    /// <summary>A model-issued tool call batch. Payload: <c>{ content?, calls: [{ id, name, arguments }] }</c>.</summary>
    public const string ToolCall = "tool_call";

    /// <summary>Results for a <see cref="ToolCall"/> batch. Payload: <c>{ results: [{ call_id, name, output, is_error }] }</c>.</summary>
    public const string ToolResult = "tool_result";

    /// <summary>A phase checkpoint. Payload: <c>{ name, state? }</c> where state is an <see cref="AnchorState"/>.</summary>
    public const string Anchor = "anchor";

    /// <summary>A runtime event (handoff, fork, merge, correction, ...). Payload: <c>{ name, data? }</c>.</summary>
    public const string Event = "event";

    /// <summary>A recorded failure. Payload: <c>{ message, kind }</c>.</summary>
    public const string Error = "error";
}

/// <summary>Well-known <c>meta.origin</c> values: who appended an entry (ownership stays traceable).</summary>
internal static class TapeOrigins
{
    public const string User = "user";
    public const string Agent = "agent";
    public const string Tool = "tool";
    public const string Runtime = "runtime";
}

/// <summary>Well-known <see cref="TapeEntryKinds.Event"/> names.</summary>
internal static class TapeEventNames
{
    public const string Handoff = "handoff";
    public const string Correction = "correction";
    public const string Fork = "fork";
    public const string Merge = "merge";

    /// <summary>The orchestrator's plan (<c>plan_update</c>): <c>data.items</c>, the whole plan each time.</summary>
    public const string Plan = "plan";
}

/// <summary>
/// An immutable fact on a tape. <see cref="Id"/> is monotonic per tape and assigned by the store at append
/// time; <see cref="Payload"/>/<see cref="Meta"/> are <see cref="JsonElement"/>s (immutable, unlike
/// <c>JsonNode</c>) so an entry handed out by a store can never be edited in place -- corrections are new
/// entries (see <see cref="TapeEventNames.Correction"/>), never rewrites.
/// </summary>
internal sealed record TapeEntry(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("payload")] JsonElement Payload,
    [property: JsonPropertyName("meta")] JsonElement Meta,
    [property: JsonPropertyName("date")] DateTimeOffset Date)
{
    /// <summary><c>meta.origin</c>, or null when absent.</summary>
    [JsonIgnore]
    public string? Origin => TapeJson.GetString(Meta, "origin");

    /// <summary>
    /// False only when <c>meta.context</c> is explicitly <c>false</c>: the entry stays on the tape (it's still a
    /// fact) but is excluded from every assembled view.
    /// </summary>
    [JsonIgnore]
    public bool InContext => !(Meta.ValueKind == JsonValueKind.Object
                               && Meta.TryGetProperty("context", out var c)
                               && c.ValueKind == JsonValueKind.False);

    /// <summary>For an anchor entry: its <c>payload.name</c>.</summary>
    [JsonIgnore]
    public string? AnchorName => Kind == TapeEntryKinds.Anchor ? TapeJson.GetString(Payload, "name") : null;

    /// <summary>For an event entry: its <c>payload.name</c>.</summary>
    [JsonIgnore]
    public string? EventName => Kind == TapeEntryKinds.Event ? TapeJson.GetString(Payload, "name") : null;

    /// <summary>For an anchor entry: its parsed <c>payload.state</c>, or null when it carries none.</summary>
    public AnchorState? GetAnchorState()
    {
        if (Kind != TapeEntryKinds.Anchor || Payload.ValueKind != JsonValueKind.Object
            || !Payload.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return state.Deserialize<AnchorState>(TapeJson.Options);
    }
}

/// <summary>
/// What a caller hands a store to append: everything but the store-assigned <see cref="TapeEntry.Id"/> and
/// <see cref="TapeEntry.Date"/>.
/// </summary>
internal sealed record TapeEntryDraft(string Kind, JsonElement Payload, JsonElement Meta);

/// <summary>
/// The handoff "state contract" an anchor carries forward into the next phase. Field names follow
/// tape.systems' state-contract example verbatim: <c>phase</c>, <c>summary</c>, <c>next_steps</c>,
/// <c>source_ids</c>, <c>owner</c>. <see cref="Summary"/> is a hint, not authority -- it cites
/// <see cref="SourceIds"/> so the raw entries can be read back when the hint isn't enough.
/// </summary>
internal sealed record AnchorState
{
    [JsonPropertyName("phase")]
    public string Phase { get; init; } = "";

    [JsonPropertyName("summary")]
    public string Summary { get; init; } = "";

    [JsonPropertyName("next_steps")]
    public IReadOnlyList<string> NextSteps { get; init; } = [];

    [JsonPropertyName("source_ids")]
    public IReadOnlyList<long> SourceIds { get; init; } = [];

    [JsonPropertyName("owner")]
    public string Owner { get; init; } = TapeOrigins.Agent;
}