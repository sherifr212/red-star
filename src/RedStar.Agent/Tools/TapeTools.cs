using System.Text.Json;

using Microsoft.Extensions.AI;

using RedStar.Agent.Context;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;

namespace RedStar.Agent.Tools;

/// <summary>The outcome of one tool invocation, as recorded in the tape's tool_result entry.</summary>
internal sealed record ToolOutcome(string Output, bool IsError = false);

/// <summary>Who is calling a tool: the model's call id, and where a long-running tool reports output as it arrives.</summary>
/// <param name="CallId">The tool call's id, as recorded on the tape.</param>
/// <param name="Progress">Receives partial output (shell lines) while the tool runs; null to drop it.</param>
internal sealed record ToolInvocation(string CallId, Action<string>? Progress = null);

/// <summary>
/// The model-callable tape tools. They are handed to the provider as <em>declarations only</em>
/// (<see cref="AIFunctionFactory.CreateDeclaration"/>), so Microsoft.Extensions.AI's function-invoking client
/// passes every call back out to <c>TapeAgentRunner</c> instead of running it itself -- the runner records the
/// call, runs it here, records the result, and rebuilds the view from the tape before the next step.
/// </summary>
internal sealed class TapeTools
{
    public const string Handoff = "tape_handoff";
    public const string Search = "tape_search";
    public const string Read = "tape_read";
    public const string Anchors = "tape_anchors";
    public const string Recall = "tape_recall";
    public const string Info = "tape_info";
    public const string Correct = "tape_correct";
    public const string SessionQuery = "session_query";
    public const string PlanUpdate = "plan_update";

    /// <summary>The statuses a <see cref="PlanUpdate"/> item may have.</summary>
    public static readonly IReadOnlyList<string> PlanStatuses = ["pending", "in_progress", "done", "failed", "blocked"];

    private const int MaxReadEntries = 50;
    private const int MaxOutputChars = 12_000;

    private readonly TapeSession _session;
    private readonly bool _allowCrossSession;
    private readonly SubAgentTools? _subAgents;
    private readonly WorkspaceTools? _workspace;
    private readonly bool _plan;

    /// <param name="session">The tape the tools act on.</param>
    /// <param name="allowCrossSession">Adds <see cref="SessionQuery"/>.</param>
    /// <param name="subAgents">The orchestrator's sub-agent tools, offered and dispatched alongside the tape tools;
    /// null for a solo agent or a sub-agent.</param>
    /// <param name="workspace">The workspace tools this agent was granted; null for none.</param>
    /// <param name="plan">Adds <see cref="PlanUpdate"/> (the orchestrator's plan).</param>
    public TapeTools(
        TapeSession session, bool allowCrossSession, SubAgentTools? subAgents = null, WorkspaceTools? workspace = null, bool plan = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _allowCrossSession = allowCrossSession;
        _subAgents = subAgents;
        _workspace = workspace;
        _plan = plan;
        var declarations = BuildDeclarations(allowCrossSession);
        if (plan)
        {
            declarations.Add(PlanDeclaration());
        }

        if (subAgents is not null)
        {
            declarations.AddRange(subAgents.Declarations);
        }

        if (workspace is not null)
        {
            declarations.AddRange(workspace.Declarations);
        }

        Declarations = declarations;
    }

    /// <summary>The workspace tools this agent has, if any.</summary>
    public WorkspaceTools? Workspace => _workspace;

    public IReadOnlyList<AITool> Declarations { get; }

    public async Task<ToolOutcome> InvokeAsync(
        string name, IDictionary<string, object?>? arguments, CancellationToken cancellationToken = default, ToolInvocation? invocation = null)
    {
        var args = new ToolArguments(arguments);
        try
        {
            return name switch
            {
                Handoff => await HandoffAsync(args, cancellationToken).ConfigureAwait(false),
                Search => await SearchAsync(_session.Current, args, cancellationToken).ConfigureAwait(false),
                Read => await ReadAsync(args, cancellationToken).ConfigureAwait(false),
                Anchors => await AnchorsAsync(cancellationToken).ConfigureAwait(false),
                Recall => await RecallAsync(args, cancellationToken).ConfigureAwait(false),
                Info => await InfoAsync(cancellationToken).ConfigureAwait(false),
                Correct => await CorrectAsync(args, cancellationToken).ConfigureAwait(false),
                SessionQuery when _allowCrossSession => await SessionQueryAsync(args, cancellationToken).ConfigureAwait(false),
                PlanUpdate when _plan => await PlanAsync(args, cancellationToken).ConfigureAwait(false),
                _ when _subAgents is not null && SubAgentTools.Handles(name) =>
                    await _subAgents.InvokeAsync(name, args, cancellationToken, invocation?.CallId).ConfigureAwait(false),
                _ when _workspace?.Handles(name) == true =>
                    await _workspace.InvokeAsync(name, args, invocation?.Progress, cancellationToken).ConfigureAwait(false),
                _ => new ToolOutcome($"error: unknown tool '{name}'", IsError: true),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException or FormatException
                                       or IOException or UnauthorizedAccessException)
        {
            return new ToolOutcome($"error: {ex.Message}", IsError: true);
        }
    }

    /// <summary>
    /// The latest plan on <paramref name="entries"/> (the data of the last <see cref="TapeEventNames.Plan"/> event), or
    /// null when the orchestrator never wrote one.
    /// </summary>
    public static JsonElement? LatestPlan(IEnumerable<TapeEntry> entries) =>
        entries.LastOrDefault(e => e.EventName == TapeEventNames.Plan) is { } plan && plan.Payload.TryGetProperty("data", out var data)
            ? data.Clone()
            : null;

    /// <summary>
    /// Replaces the plan: recorded as a <see cref="TapeEventNames.Plan"/> event (the call itself, with the items, is
    /// what the model's view shows), and read back by the UI as the run's plan.
    /// </summary>
    private async Task<ToolOutcome> PlanAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var items = args.GetObjectList("items").Select((item, index) =>
        {
            var status = (item.GetString("status") ?? "pending").Trim().ToLowerInvariant();
            if (!PlanStatuses.Contains(status))
            {
                throw new ArgumentException($"Plan item {index + 1}: status '{status}' is not one of {string.Join(", ", PlanStatuses)}.");
            }

            return new
            {
                id = item.GetString("id") is { Length: > 0 } id ? id.Trim() : (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                title = item.RequireString("title").Trim(),
                status,
                assignee = item.GetString("assignee")?.Trim() is { Length: > 0 } assignee ? assignee : null,
                note = item.GetString("note")?.Trim() is { Length: > 0 } note ? note : null,
            };
        }).ToList();
        if (items.Count == 0)
        {
            throw new ArgumentException("'items' is missing or empty. Pass the whole plan: {\"items\":[{\"id\":\"1\",\"title\":\"...\",\"status\":\"pending\"}]}.");
        }

        var entry = await _session.Current.AppendEventAsync(TapeEventNames.Plan, new { items }, TapeOrigins.Agent, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var done = items.Count(i => i.status == "done");
        return Json(new { ok = true, plan_id = entry.Id, items = items.Count, done, open = items.Count(i => i.status is "pending" or "in_progress" or "blocked") });
    }

    private static AIFunctionDeclaration PlanDeclaration() =>
        Declare(
            PlanUpdate,
            "Record the execution plan for the user's request: every work item with its status, and who does it. Call it " +
            "after planning and again whenever an item's status changes (pass the WHOLE plan each time). The user sees it.",
            """
            {"type":"object","properties":{
              "items":{"type":"array","items":{"type":"object","properties":{
                "id":{"type":"string","description":"Stable id, e.g. \"1\"."},
                "title":{"type":"string","description":"The work item, in a few words."},
                "status":{"type":"string","enum":["pending","in_progress","done","failed","blocked"]},
                "assignee":{"type":"string","description":"Who does it: a sub-agent id (sa1), an external agent's name, or \"me\"."},
                "note":{"type":"string","description":"One short line, e.g. why it failed."}},
               "required":["title","status"]}}},
             "required":["items"]}
            """);

    private async Task<ToolOutcome> HandoffAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var phase = args.RequireString("phase");
        var state = new AnchorState
        {
            Phase = phase,
            Summary = args.RequireString("summary"),
            NextSteps = args.GetStringList("next_steps"),
            SourceIds = args.GetInt64List("source_ids"),
            Owner = TapeOrigins.Agent,
        };

        var anchorName = args.GetString("name") is { Length: > 0 } n ? n : $"handoff/{phase}";
        var anchor = await _session.Current.HandoffAsync(anchorName, state, cancellationToken).ConfigureAwait(false);
        return Json(new
        {
            ok = true,
            anchor_id = anchor.Id,
            anchor = anchorName,
            note = "Context now starts at this anchor; earlier entries remain on the tape (tape_search / tape_read).",
        });
    }

    private static async Task<ToolOutcome> SearchAsync(Tape tape, ToolArguments args, CancellationToken cancellationToken)
    {
        var query = args.RequireString("query");
        var limit = Math.Clamp(args.GetInt("limit") ?? 10, 1, MaxReadEntries);
        var kinds = args.GetStringList("kinds");

        var entries = await tape.ReadAsync(cancellationToken).ConfigureAwait(false);
        var matches = entries
            .Where(e => kinds.Count == 0 || kinds.Contains(e.Kind, StringComparer.OrdinalIgnoreCase))
            .Select(e => (Entry: e, Text: TapeProjection.Describe(e)))
            .Where(x => x.Text.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Reverse() // newest first
            .Take(limit)
            .Select(x => new { id = x.Entry.Id, kind = x.Entry.Kind, date = x.Entry.Date, text = Truncate(x.Text, 600) })
            .ToList();

        return Json(new { tape = tape.Name, query, count = matches.Count, matches });
    }

    private async Task<ToolOutcome> ReadAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var entries = await _session.Current.ReadAsync(cancellationToken).ConfigureAwait(false);
        var ids = args.GetInt64List("ids");
        IEnumerable<TapeEntry> selected;
        if (ids.Count > 0)
        {
            var wanted = ids.ToHashSet();
            selected = entries.Where(e => wanted.Contains(e.Id));
        }
        else
        {
            var from = args.GetInt64("from_id") ?? throw new ArgumentException("Pass either 'ids' or 'from_id' (with optional 'to_id').");
            var to = args.GetInt64("to_id") ?? from + MaxReadEntries - 1;
            selected = entries.Where(e => e.Id >= from && e.Id <= to);
        }

        var transcript = ViewAssembler.ToTranscript(selected.Take(MaxReadEntries));
        return new ToolOutcome(transcript.Length == 0 ? "(no matching entries)" : Truncate(transcript, MaxOutputChars));
    }

    private async Task<ToolOutcome> AnchorsAsync(CancellationToken cancellationToken)
    {
        var entries = await _session.Current.ReadAsync(cancellationToken).ConfigureAwait(false);
        var anchors = entries
            .Where(e => e.Kind == TapeEntryKinds.Anchor)
            .Select(e => new
            {
                id = e.Id,
                name = e.AnchorName,
                phase = e.GetAnchorState()?.Phase,
                summary = e.GetAnchorState() is { } s ? Truncate(s.Summary, 300) : null,
                date = e.Date,
            })
            .ToList();
        return Json(new { tape = _session.Current.Name, anchors });
    }

    private async Task<ToolOutcome> RecallAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var key = args.RequireString("anchor");
        var entries = await _session.Current.ReadAsync(cancellationToken).ConfigureAwait(false);
        var anchor = (long.TryParse(key.TrimStart('#'), out var id)
                         ? entries.FirstOrDefault(e => e.Id == id && e.Kind == TapeEntryKinds.Anchor)
                         : entries.LastOrDefault(e => e.AnchorName == key))
                     ?? throw new ArgumentException($"No anchor '{key}' on this tape (see tape_anchors).");

        var next = entries.FirstOrDefault(e => e.Kind == TapeEntryKinds.Anchor && e.Id > anchor.Id);
        var segment = entries.Where(e => e.Id > anchor.Id && (next is null || e.Id < next.Id) && e.InContext).Take(MaxReadEntries);
        var text = $"#{anchor.Id} {TapeProjection.DescribeAnchor(anchor)}\n--- entries in this phase ---\n{ViewAssembler.ToTranscript(segment)}";
        return new ToolOutcome(Truncate(text, MaxOutputChars));
    }

    private async Task<ToolOutcome> InfoAsync(CancellationToken cancellationToken)
    {
        var tape = _session.Current;
        var entries = await tape.ReadAsync(cancellationToken).ConfigureAwait(false);
        var view = ViewAssembler.Assemble(entries);
        return Json(new
        {
            tape = tape.Name,
            fork_of = await tape.GetForkParentAsync(cancellationToken).ConfigureAwait(false),
            entries = entries.Count,
            anchors = entries.Count(e => e.Kind == TapeEntryKinds.Anchor),
            last_anchor = view.Anchor?.AnchorName,
            phase = view.Phase,
            entries_since_last_anchor = view.Entries.Count,
            estimated_view_tokens = view.EstimatedTokens,
        });
    }

    private async Task<ToolOutcome> CorrectAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var entryId = args.GetInt64("entry_id") ?? throw new ArgumentException("'entry_id' is required.");
        var correction = await _session.Current
            .CorrectAsync(entryId, args.RequireString("correction"), TapeOrigins.Agent, cancellationToken)
            .ConfigureAwait(false);
        return Json(new { ok = true, correction_id = correction.Id, corrects = entryId });
    }

    private async Task<ToolOutcome> SessionQueryAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var session = args.RequireString("session");
        if (!_session.Store.ListTapes().Contains(session, StringComparer.Ordinal))
        {
            return new ToolOutcome($"error: no session tape named '{session}'. Known: {string.Join(", ", _session.Store.ListTapes())}", IsError: true);
        }

        return await SearchAsync(new Tape(_session.Store, session), args, cancellationToken).ConfigureAwait(false);
    }

    private static ToolOutcome Json(object value) => new(JsonSerializer.Serialize(value, TapeJson.Options));

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + $"… [{text.Length - max} more chars]";

    private static List<AITool> BuildDeclarations(bool allowCrossSession)
    {
        var tools = new List<AITool>
        {
            Declare(
                Handoff,
                "Close the current phase and start a new one. Writes an anchor carrying the minimum state the next " +
                "phase needs; the context window then restarts from that anchor (history stays on the tape). Use it " +
                "at a phase boundary (e.g. discovery -> implement -> verify) or when the context grows long.",
                """
                {"type":"object","properties":{
                  "phase":{"type":"string","description":"Name of the phase being entered, e.g. \"implement\"."},
                  "summary":{"type":"string","description":"What the next phase must know. A hint: cite sources in source_ids."},
                  "next_steps":{"type":"array","items":{"type":"string"},"description":"Concrete next steps."},
                  "source_ids":{"type":"array","items":{"type":"integer"},"description":"Tape entry ids the summary is based on."},
                  "name":{"type":"string","description":"Optional anchor name; defaults to handoff/<phase>."}},
                 "required":["phase","summary"]}
                """),
            Declare(
                Search,
                "Search the whole tape (including entries before the current anchor) for a case-insensitive keyword. Newest first.",
                """
                {"type":"object","properties":{
                  "query":{"type":"string"},
                  "limit":{"type":"integer","description":"Max matches (default 10, max 50)."},
                  "kinds":{"type":"array","items":{"type":"string"},"description":"Entry kinds to include: message, tool_call, tool_result, anchor, event, error. Default all."}},
                 "required":["query"]}
                """),
            Declare(
                Read,
                "Read raw tape entries by id -- e.g. the source_ids a summary cites. Pass 'ids', or 'from_id' and optional 'to_id'.",
                """
                {"type":"object","properties":{
                  "ids":{"type":"array","items":{"type":"integer"}},
                  "from_id":{"type":"integer"},
                  "to_id":{"type":"integer"}}}
                """),
            Declare(Anchors, "List the tape's anchors (phase boundaries) in order, with their phase and summary.", """{"type":"object","properties":{}}"""),
            Declare(
                Recall,
                "Recall an earlier phase: an anchor's inherited state plus the entries recorded during that phase.",
                """
                {"type":"object","properties":{
                  "anchor":{"type":"string","description":"Anchor name, or its entry id (e.g. \"12\")."}},
                 "required":["anchor"]}
                """),
            Declare(Info, "Tape statistics: entries, anchors, current phase, entries since the last anchor, estimated context size.", """{"type":"object","properties":{}}"""),
            Declare(
                Correct,
                "Record a correction to an earlier tape entry. The original is kept; the correction is appended and shown alongside it.",
                """
                {"type":"object","properties":{
                  "entry_id":{"type":"integer"},
                  "correction":{"type":"string"}},
                 "required":["entry_id","correction"]}
                """),
        };

        if (allowCrossSession)
        {
            tools.Add(Declare(
                SessionQuery,
                "Search another session's tape (read-only). Sessions are isolated; use this only when the user's request needs another session.",
                """
                {"type":"object","properties":{
                  "session":{"type":"string","description":"The other session's tape name."},
                  "query":{"type":"string"},
                  "limit":{"type":"integer"}},
                 "required":["session","query"]}
                """));
        }

        return tools;
    }

    private static AIFunctionDeclaration Declare(string name, string description, string schema) =>
        AIFunctionFactory.CreateDeclaration(name, description, JsonDocument.Parse(schema).RootElement.Clone());
}