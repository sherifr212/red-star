using System.Text;
using System.Text.Json;

using Microsoft.Extensions.AI;

using RedStar.Agent.Tapes;

namespace RedStar.Agent.Context;

/// <summary>Where a view starts reading the tape from.</summary>
internal abstract record ViewOrigin
{
    /// <summary>Strictly after the most recent anchor (the default -- "context is constructed, not inherited").</summary>
    public static ViewOrigin LastAnchor { get; } = new LastAnchorOrigin();

    /// <summary>The whole tape, from entry 1.</summary>
    public static ViewOrigin Everything { get; } = new EverythingOrigin();

    /// <summary>Strictly after the most recent anchor with this name.</summary>
    public static ViewOrigin Named(string name) => new NamedAnchorOrigin(name);

    private sealed record LastAnchorOrigin : ViewOrigin;

    private sealed record EverythingOrigin : ViewOrigin;

    internal sealed record NamedAnchorOrigin(string Name) : ViewOrigin;
}

/// <summary>
/// A task-oriented context window assembled from a tape: the anchor it starts from, the tape entries it covers,
/// and those entries projected into chat messages. A view is derived and disposable -- rebuilding it never
/// changes the tape.
/// </summary>
internal sealed record TapeView(
    TapeEntry? Anchor,
    IReadOnlyList<TapeEntry> Entries,
    IReadOnlyList<ChatMessage> Messages,
    int EstimatedTokens)
{
    /// <summary>The current phase: the start anchor's <c>state.phase</c>, else its name, else "session".</summary>
    public string Phase => Anchor?.GetAnchorState()?.Phase is { Length: > 0 } phase ? phase : Anchor?.AnchorName ?? "session";
}

/// <summary>
/// Builds a <see cref="TapeView"/> from a tape's entries. Algorithm:
/// <list type="number">
/// <item>Pick the origin anchor (<see cref="ViewOrigin"/>) and take the entries strictly after it.</item>
/// <item>Drop entries whose <c>meta.context</c> is <c>false</c>.</item>
/// <item>Open with the anchor's inherited state (if any) as a user-role note: the handoff's "minimum inherited
/// state". Its summary is labelled a hint that cites source ids, never authority.</item>
/// <item>Project messages, tool calls and tool results into chat messages, keeping only tool calls whose result
/// is also in view (and vice versa) -- a handoff in the middle of a step leaves the call before the anchor and
/// its result after it, and providers reject either half on its own.</item>
/// <item>In-view corrections and anchors become user-role notes, deferred past any open tool batch so they
/// never split a call from its result.</item>
/// </list>
/// </summary>
internal static class ViewAssembler
{
    public static TapeView Assemble(IReadOnlyList<TapeEntry> entries, ViewOrigin? origin = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        origin ??= ViewOrigin.LastAnchor;

        var anchor = origin switch
        {
            ViewOrigin.NamedAnchorOrigin named => entries.LastOrDefault(e => e.AnchorName == named.Name)
                ?? throw new ArgumentException($"No anchor named '{named.Name}' on this tape."),
            _ when ReferenceEquals(origin, ViewOrigin.Everything) => null,
            _ => entries.LastOrDefault(e => e.Kind == TapeEntryKinds.Anchor),
        };

        var startAfter = anchor?.Id ?? 0;
        var inView = entries.Where(e => e.Id > startAfter && e.InContext).ToList();

        var callIds = inView.SelectMany(TapeProjection.ReadCalls).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var resultIds = inView.SelectMany(TapeProjection.ReadResults).Select(r => r.CallId).ToHashSet(StringComparer.Ordinal);

        var messages = new List<ChatMessage>();
        if (anchor?.GetAnchorState() is { } state)
        {
            messages.Add(new ChatMessage(ChatRole.User, FormatInheritedState(anchor, state)));
        }

        var deferredNotes = new List<string>();
        var openCalls = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in inView)
        {
            switch (entry.Kind)
            {
                case TapeEntryKinds.Message:
                    AddMessage(messages, entry);
                    break;

                case TapeEntryKinds.ToolCall:
                    var calls = TapeProjection.ReadCalls(entry).Where(c => resultIds.Contains(c.Id)).ToList();
                    var text = TapeJson.GetString(entry.Payload, "content");
                    var contents = new List<AIContent>();
                    if (!string.IsNullOrEmpty(text))
                    {
                        contents.Add(new TextContent(text));
                    }

                    foreach (var call in calls)
                    {
                        contents.Add(new FunctionCallContent(call.Id, call.Name, ToArguments(call.Arguments)));
                        openCalls.Add(call.Id);
                    }

                    if (contents.Count > 0)
                    {
                        messages.Add(new ChatMessage(ChatRole.Assistant, contents));
                    }

                    break;

                case TapeEntryKinds.ToolResult:
                    var results = TapeProjection.ReadResults(entry).Where(r => callIds.Contains(r.CallId)).ToList();
                    if (results.Count > 0)
                    {
                        messages.Add(new ChatMessage(
                            ChatRole.Tool,
                            [.. results.Select(r => (AIContent)new FunctionResultContent(r.CallId, r.Output))]));
                        foreach (var r in results)
                        {
                            openCalls.Remove(r.CallId);
                        }
                    }

                    break;

                case TapeEntryKinds.Event when entry.EventName == TapeEventNames.Correction:
                    var data = entry.Payload.GetProperty("data");
                    deferredNotes.Add(
                        $"[tape #{entry.Id}] Correction to entry #{TapeJson.GetInt64(data, "corrects")}: {TapeJson.GetString(data, "text")}");
                    break;

                case TapeEntryKinds.Anchor:
                    deferredNotes.Add($"[tape #{entry.Id}] Phase boundary: {TapeProjection.DescribeAnchor(entry)}");
                    break;
            }

            if (openCalls.Count == 0 && deferredNotes.Count > 0)
            {
                messages.Add(new ChatMessage(ChatRole.User, string.Join("\n", deferredNotes)));
                deferredNotes.Clear();
            }
        }

        if (deferredNotes.Count > 0)
        {
            messages.Add(new ChatMessage(ChatRole.User, string.Join("\n", deferredNotes)));
        }

        // Every provider wants the conversation to open with a user turn; a view that starts mid-step (right
        // after a handoff with no state, say) gets a minimal one rather than an invalid request.
        if (messages.Count == 0 || messages[0].Role != ChatRole.User)
        {
            messages.Insert(0, new ChatMessage(
                ChatRole.User,
                anchor is null
                    ? "[tape] Start of the tape."
                    : $"[tape] Context starts after anchor '{anchor.AnchorName}' (#{anchor.Id}). Continue the current task."));
        }

        var merged = MergeAdjacentUserTurns(messages);
        return new TapeView(anchor, inView, merged, EstimateTokens(merged));
    }

    /// <summary>Rough token estimate (~4 characters per token) of everything a view sends.</summary>
    public static int EstimateTokens(IEnumerable<ChatMessage> messages)
    {
        long chars = 0;
        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                chars += content switch
                {
                    TextContent t => t.Text?.Length ?? 0,
                    FunctionCallContent c => c.Name.Length + (c.Arguments is null ? 0 : JsonSerializer.Serialize(c.Arguments).Length),
                    FunctionResultContent r => r.Result?.ToString()?.Length ?? 0,
                    _ => 0,
                };
            }
        }

        return (int)Math.Min(int.MaxValue, chars / 4);
    }

    /// <summary>Plain-text rendering of a view, used for compaction prompts and the <c>,view</c> command.</summary>
    public static string ToTranscript(IEnumerable<TapeEntry> entries)
    {
        var builder = new StringBuilder();
        foreach (var entry in entries)
        {
            builder.Append('#').Append(entry.Id).Append(' ').AppendLine(TapeProjection.Describe(entry));
        }

        return builder.ToString();
    }

    private static string FormatInheritedState(TapeEntry anchor, AnchorState state)
    {
        var builder = new StringBuilder()
            .Append("[tape] Inherited state from anchor '").Append(anchor.AnchorName).Append("' (#").Append(anchor.Id).AppendLine(")")
            .Append("phase: ").AppendLine(state.Phase)
            .Append("summary (a hint, not authority; read the cited entries with tape_read when details matter): ")
            .AppendLine(state.Summary);

        if (state.NextSteps.Count > 0)
        {
            builder.AppendLine("next_steps:");
            foreach (var step in state.NextSteps)
            {
                builder.Append("- ").AppendLine(step);
            }
        }

        if (state.SourceIds.Count > 0)
        {
            builder.Append("source_ids: ").AppendLine(string.Join(", ", state.SourceIds));
        }

        builder.Append("owner: ").Append(state.Owner);
        return builder.ToString();
    }

    private static void AddMessage(List<ChatMessage> messages, TapeEntry entry)
    {
        var content = TapeJson.GetString(entry.Payload, "content");
        if (string.IsNullOrEmpty(content))
        {
            return;
        }

        var role = TapeJson.GetString(entry.Payload, "role") == "assistant" ? ChatRole.Assistant : ChatRole.User;
        messages.Add(new ChatMessage(role, content));
    }

    private static Dictionary<string, object?> ToArguments(JsonElement arguments)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in arguments.EnumerateObject())
            {
                result[property.Name] = property.Value.Clone();
            }
        }

        return result;
    }

    private static List<ChatMessage> MergeAdjacentUserTurns(List<ChatMessage> messages)
    {
        var merged = new List<ChatMessage>(messages.Count);
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.User && merged.Count > 0 && merged[^1].Role == ChatRole.User
                && merged[^1].Contents.All(c => c is TextContent) && message.Contents.All(c => c is TextContent))
            {
                merged[^1] = new ChatMessage(ChatRole.User, [.. merged[^1].Contents, .. message.Contents]);
                continue;
            }

            merged.Add(message);
        }

        return merged;
    }
}