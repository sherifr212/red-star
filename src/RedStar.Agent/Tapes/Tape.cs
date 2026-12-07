using System.Text.Json;
using System.Text.Json.Serialization;

using RedStar.Agent.Context;

namespace RedStar.Agent.Tapes;

/// <summary>One tool call as recorded in a <see cref="TapeEntryKinds.ToolCall"/> entry.</summary>
internal sealed record RecordedToolCall(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] JsonElement Arguments);

/// <summary>One tool result as recorded in a <see cref="TapeEntryKinds.ToolResult"/> entry.</summary>
internal sealed record RecordedToolResult(
    [property: JsonPropertyName("call_id")] string CallId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("output")] string Output,
    [property: JsonPropertyName("is_error")] bool IsError = false);

/// <summary>
/// A named tape over an <see cref="ITapeStore"/>: typed append helpers for each entry kind plus the three
/// tape.systems mechanisms -- <b>append</b> (every method here only ever appends), <b>anchor</b>
/// (<see cref="AppendAnchorAsync"/>) and <b>handoff</b> (<see cref="HandoffAsync"/>) -- and the fork/merge
/// strategy (<see cref="ForkAsync"/>/<see cref="MergeIntoParentAsync"/>). Corrections are appended
/// (<see cref="CorrectAsync"/>); nothing here edits or deletes an existing entry.
/// </summary>
internal sealed class Tape
{
    /// <summary>Anchor every tape starts with, so "entries since the last anchor" is always defined.</summary>
    public const string SessionStartAnchor = "session/start";

    public Tape(ITapeStore store, string name)
    {
        ArgumentNullException.ThrowIfNull(store);
        TapeNames.Validate(name);
        Store = store;
        Name = name;
    }

    public ITapeStore Store { get; }

    public string Name { get; }

    public Task<IReadOnlyList<TapeEntry>> ReadAsync(CancellationToken cancellationToken = default) =>
        Store.ReadAsync(Name, cancellationToken);

    public Task<TapeEntry> AppendAsync(
        string kind, object payload, string origin, IReadOnlyDictionary<string, object?>? meta = null,
        CancellationToken cancellationToken = default)
    {
        var metaValues = new Dictionary<string, object?> { ["origin"] = origin };
        if (meta is not null)
        {
            foreach (var (key, value) in meta)
            {
                metaValues[key] = value;
            }
        }

        return Store.AppendAsync(
            Name, new TapeEntryDraft(kind, TapeJson.ToElement(payload), TapeJson.ToElement(metaValues)), cancellationToken);
    }

    public Task<TapeEntry> AppendMessageAsync(
        string role, string content, string origin, string? reasoning = null,
        IReadOnlyDictionary<string, object?>? meta = null, CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?> { ["role"] = role, ["content"] = content };
        if (!string.IsNullOrEmpty(reasoning))
        {
            payload["reasoning"] = reasoning;
        }

        return AppendAsync(TapeEntryKinds.Message, payload, origin, meta, cancellationToken);
    }

    public Task<TapeEntry> AppendToolCallAsync(
        IReadOnlyList<RecordedToolCall> calls, string? content = null, string? reasoning = null,
        IReadOnlyDictionary<string, object?>? meta = null, CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?> { ["calls"] = calls };
        if (!string.IsNullOrEmpty(content))
        {
            payload["content"] = content;
        }

        if (!string.IsNullOrEmpty(reasoning))
        {
            payload["reasoning"] = reasoning;
        }

        return AppendAsync(TapeEntryKinds.ToolCall, payload, TapeOrigins.Agent, meta, cancellationToken);
    }

    public Task<TapeEntry> AppendToolResultAsync(
        IReadOnlyList<RecordedToolResult> results, IReadOnlyDictionary<string, object?>? meta = null,
        CancellationToken cancellationToken = default) =>
        AppendAsync(TapeEntryKinds.ToolResult, new { results }, TapeOrigins.Tool, meta, cancellationToken);

    public Task<TapeEntry> AppendAnchorAsync(
        string name, AnchorState? state, string origin, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var payload = new Dictionary<string, object?> { ["name"] = name };
        if (state is not null)
        {
            payload["state"] = state;
        }

        return AppendAsync(TapeEntryKinds.Anchor, payload, origin, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Appends an event. Events stay out of every view by default (<c>meta.context = false</c>) unless
    /// <paramref name="inContext"/> says otherwise -- they're runtime bookkeeping, not conversation.
    /// </summary>
    public Task<TapeEntry> AppendEventAsync(
        string name, object? data, string origin, bool inContext = false, CancellationToken cancellationToken = default)
    {
        var meta = inContext ? null : new Dictionary<string, object?> { ["context"] = false };
        return AppendAsync(TapeEntryKinds.Event, new { name, data }, origin, meta, cancellationToken);
    }

    public Task<TapeEntry> AppendErrorAsync(string message, string kind, CancellationToken cancellationToken = default) =>
        AppendAsync(
            TapeEntryKinds.Error, new { message, kind }, TapeOrigins.Runtime,
            new Dictionary<string, object?> { ["context"] = false }, cancellationToken);

    /// <summary>Writes <see cref="SessionStartAnchor"/> if the tape has no anchor yet. Idempotent.</summary>
    public async Task EnsureSessionStartAsync(CancellationToken cancellationToken = default)
    {
        var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!entries.Any(e => e.Kind == TapeEntryKinds.Anchor))
        {
            await AppendAnchorAsync(SessionStartAnchor, null, TapeOrigins.Runtime, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The handoff mechanism: (1) writes a new anchor, (2) attaching the minimum inherited
    /// <paramref name="state"/>, which (3) shifts the default view's origin past it -- views are assembled from
    /// the latest anchor (see <c>ViewAssembler</c>). Also appends a <see cref="TapeEventNames.Handoff"/> event
    /// pointing at the anchor, for observability. Returns the anchor entry.
    /// </summary>
    public async Task<TapeEntry> HandoffAsync(
        string name, AnchorState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        var anchor = await AppendAnchorAsync(name, state, state.Owner, cancellationToken).ConfigureAwait(false);
        await AppendEventAsync(
            TapeEventNames.Handoff, new { anchor_id = anchor.Id, name, phase = state.Phase }, state.Owner,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return anchor;
    }

    /// <summary>
    /// Records a correction to entry <paramref name="entryId"/> as a new fact (the original is kept). Correction
    /// events are projected into views, so the model sees the correction wherever it sees the original.
    /// </summary>
    public async Task<TapeEntry> CorrectAsync(
        long entryId, string correction, string origin, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(correction);
        var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!entries.Any(e => e.Id == entryId))
        {
            throw new ArgumentException($"Entry #{entryId} does not exist on tape '{Name}'.", nameof(entryId));
        }

        return await AppendEventAsync(
            TapeEventNames.Correction, new { corrects = entryId, text = correction }, origin, inContext: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gives every recorded tool call that never got a result (the process died or was cancelled mid-step) an
    /// "interrupted" error result, appended now -- providers reject a history with a dangling tool call, and the
    /// fact that it was interrupted is itself worth recording. Returns how many calls were repaired.
    /// </summary>
    public async Task<int> RepairInterruptedToolCallsAsync(CancellationToken cancellationToken = default)
    {
        var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var answered = entries
            .Where(e => e.Kind == TapeEntryKinds.ToolResult)
            .SelectMany(TapeProjection.ReadResults)
            .Select(r => r.CallId)
            .ToHashSet(StringComparer.Ordinal);

        var dangling = entries
            .Where(e => e.Kind == TapeEntryKinds.ToolCall)
            .SelectMany(TapeProjection.ReadCalls)
            .Where(c => !answered.Contains(c.Id))
            .Select(c => new RecordedToolResult(c.Id, c.Name, "error: interrupted before a result was recorded", IsError: true))
            .ToList();

        if (dangling.Count > 0)
        {
            await AppendToolResultAsync(
                dangling, new Dictionary<string, object?> { ["repair"] = "interrupted" }, cancellationToken).ConfigureAwait(false);
        }

        return dangling.Count;
    }

    /// <summary>
    /// Forks this tape at entry <paramref name="atId"/> (default: the current tail): the fork starts as a verbatim
    /// copy of entries <c>1..atId</c> (same ids) and then records its own entries independently. Returns the fork.
    /// </summary>
    public async Task<Tape> ForkAsync(long? atId = null, CancellationToken cancellationToken = default)
    {
        var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var at = atId ?? (entries.Count == 0 ? 0 : entries[^1].Id);
        if (atId is not null && !entries.Any(e => e.Id == atId))
        {
            throw new ArgumentException($"Entry #{atId} does not exist on tape '{Name}'.", nameof(atId));
        }

        var existing = Store.ListTapes();
        var n = 1;
        string forkName;
        do
        {
            forkName = $"{Name}{TapeNames.ForkSeparator}{n++}";
        }
        while (existing.Contains(forkName, StringComparer.Ordinal));

        var fork = new Tape(Store, forkName);
        await Store.SeedAsync(forkName, [.. entries.Where(e => e.Id <= at)], cancellationToken).ConfigureAwait(false);
        await fork.AppendEventAsync(TapeEventNames.Fork, new { parent = Name, at }, TapeOrigins.Runtime, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return fork;
    }

    /// <summary>
    /// Merges a fork back into its parent by appending only the delta -- the fork's own entries recorded after
    /// the fork point (or after its previous merge) -- to the parent's tail, each tagged
    /// <c>meta.merged_from = { tape, id }</c>. The parent's existing entries are never rewritten. Returns the
    /// parent tape and the number of entries merged.
    /// </summary>
    public async Task<(Tape Parent, int Merged)> MergeIntoParentAsync(CancellationToken cancellationToken = default)
    {
        var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
        // LastOrDefault: a fork of a fork is seeded with its parent's own fork event too; this tape's is the latest.
        var forkEvent = entries.LastOrDefault(e => e.EventName == TapeEventNames.Fork)
            ?? throw new InvalidOperationException($"Tape '{Name}' is not a fork.");
        var data = forkEvent.Payload.GetProperty("data");
        var parentName = TapeJson.GetString(data, "parent")
            ?? throw new InvalidOperationException($"Fork event on '{Name}' names no parent.");

        var lastMerge = entries.LastOrDefault(e => e.EventName == TapeEventNames.Merge && e.Id > forkEvent.Id);
        var after = lastMerge?.Id ?? forkEvent.Id;
        var delta = entries
            .Where(e => e.Id > after && e.EventName is not (TapeEventNames.Fork or TapeEventNames.Merge))
            .ToList();

        var parent = new Tape(Store, parentName);
        if (delta.Count == 0)
        {
            return (parent, 0); // nothing new: record nothing on either tape
        }

        var mergedIds = new List<long>();
        foreach (var entry in delta)
        {
            var meta = TapeJson.WithMeta(
                entry.Meta, new Dictionary<string, object?> { ["merged_from"] = new { tape = Name, id = entry.Id } });
            var appended = await Store.AppendAsync(parentName, new TapeEntryDraft(entry.Kind, entry.Payload, meta), cancellationToken)
                .ConfigureAwait(false);
            mergedIds.Add(appended.Id);
        }

        await parent.AppendEventAsync(
            TapeEventNames.Merge, new { fork = Name, count = delta.Count, source_ids = mergedIds }, TapeOrigins.Runtime,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await AppendEventAsync(
            TapeEventNames.Merge, new { into = parentName, count = delta.Count }, TapeOrigins.Runtime,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return (parent, delta.Count);
    }

    /// <summary>The fork's parent tape name, or null when this tape isn't a fork.</summary>
    public async Task<string?> GetForkParentAsync(CancellationToken cancellationToken = default)
    {
        var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var forkEvent = entries.LastOrDefault(e => e.EventName == TapeEventNames.Fork);
        return forkEvent is null ? null : TapeJson.GetString(forkEvent.Payload.GetProperty("data"), "parent");
    }
}