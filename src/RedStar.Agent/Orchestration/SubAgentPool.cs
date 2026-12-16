using System.Diagnostics;
using System.Globalization;
using System.Text;

using Microsoft.Agents.AI;

using RedStar.Agent.Tapes;
using RedStar.Agent.Tools;

namespace RedStar.Agent.Orchestration;

/// <summary>Sub-agent lifecycle states as the orchestrator sees them.</summary>
internal static class SubAgentStates
{
    /// <summary>Running a task or follow-up.</summary>
    public const string Working = "working";

    /// <summary>Replied; alive and waiting for a follow-up or to be closed.</summary>
    public const string Idle = "idle";

    /// <summary>Crashed, timed out, or broke the protocol; its process is gone.</summary>
    public const string Failed = "failed";

    /// <summary>Shut down, by the orchestrator or to make room for new sub-agents.</summary>
    public const string Closed = "closed";
}

/// <summary>Limits for a <see cref="SubAgentPool"/>.</summary>
/// <param name="MaxLive">Most sub-agents alive (working or idle) at once, external agents included.</param>
/// <param name="ReplyMaxChars">Longest reply handed to the orchestrator model.</param>
/// <param name="IdleTimeout">Longest a working sub-agent may go without a progress note or its reply.</param>
/// <param name="ConnectTimeout">Longest starting or connecting to a sub-agent may take; <see cref="IdleTimeout"/> when null.</param>
/// <param name="Providers">The providers a local sub-agent's task may name; null for every provider the agent supports.</param>
/// <param name="Host">The orchestrator's own provider and model, shown to its model as a point of reference; empty for none.</param>
/// <param name="GrantableTools">The workspace tools the orchestrator may grant a local sub-agent; null for none.</param>
internal sealed record SubAgentPoolOptions(
    int MaxLive, int ReplyMaxChars, TimeSpan IdleTimeout, TimeSpan? ConnectTimeout = null, IReadOnlyList<string>? Providers = null,
    string Host = "", IReadOnlyList<string>? GrantableTools = null)
{
    /// <summary>The grantable tools in effect.</summary>
    public IReadOnlyList<string> EffectiveGrantableTools => GrantableTools ?? [];

    /// <summary>The connect bound in effect.</summary>
    public TimeSpan EffectiveConnectTimeout => ConnectTimeout ?? IdleTimeout;

    /// <summary>The providers in effect.</summary>
    public IReadOnlyList<string> EffectiveProviders => Providers ?? Configuration.AgentOptionsFactory.SupportedAgents;
}

/// <summary>One sub-agent reply as handed to the orchestrator model.</summary>
internal sealed record SubAgentReply(string Id, string Name, string Status, string Output, bool Truncated = false);

/// <summary>The replies of one stage, plus the idle sub-agents closed to make room for it.</summary>
internal sealed record SubAgentStageResult(IReadOnlyList<SubAgentReply> Replies, IReadOnlyList<string> Evicted);

/// <summary>A sub-agent's current state, for <c>subagent_list</c> and <c>,agents</c>.</summary>
/// <param name="Tape">A local sub-agent's tape; empty for an external agent.</param>
/// <param name="Agent">Empty for a local sub-agent, else the external agent's configured name.</param>
/// <param name="Provider">A local sub-agent's provider; empty for an external agent.</param>
/// <param name="Model">The model the task named; empty for an A2A agent, which runs its own.</param>
/// <param name="GrantedTools">The workspace tools a local sub-agent was granted.</param>
internal sealed record SubAgentInfo(
    string Id, string Name, string State, int Turns, string Tape, string Agent = "", string Provider = "", string Model = "",
    IReadOnlyList<string>? GrantedTools = null)
{
    public IReadOnlyList<string> Tools => GrantedTools ?? [];
}

/// <summary>
/// The orchestrator's sub-agents: starts (or connects to) them, runs turns on them over A2A, and shuts them down.
/// <see cref="DelegateAsync"/> and <see cref="FollowUpAsync"/> run all their items concurrently and return when
/// every item has replied (or failed), so one tool call is one parallel stage and successive calls are serial.
/// </summary>
/// <remarks>
/// <para>Every sub-agent is an A2A agent behind MAF's <see cref="AIAgent"/> client, with one
/// <see cref="AgentSession"/> (an A2A <c>contextId</c>) for its whole life: a local <c>worker</c> process started
/// by the <see cref="ISubAgentLauncher"/>, or an external agent from <c>TapeAgent:RemoteAgents</c> when the brief
/// names one. A turn's text is the rendered brief or follow-up; streamed updates are classified by
/// <see cref="SubAgentUpdate.Classify"/> into progress (logged, never returned), reply content, and the final status.</para>
/// <para>A sub-agent stays alive after replying, keeping its own context, so a follow-up continues where it left
/// off; it counts against <see cref="SubAgentPoolOptions.MaxLive"/> until it is closed. When a new stage needs
/// room, the least recently used <em>idle</em> sub-agents are closed automatically and reported in
/// <see cref="SubAgentStageResult.Evicted"/>: models routinely forget <c>subagent_close</c>, and a stage failing
/// on bookkeeping helps nobody. Only working sub-agents can make a stage fail on the limit.</para>
/// <para>A sub-agent that sends no update within <see cref="SubAgentPoolOptions.IdleTimeout"/>, can't be reached, or
/// ends a turn without replying is killed and reported as <see cref="SubAgentStates.Failed"/>, without failing the
/// rest of the stage. A turn the agent itself reports as failed is an <c>error</c> reply, and the sub-agent stays
/// available for a follow-up. Cancelling the orchestrator's turn kills the sub-agents working for it.</para>
/// <para>A local sub-agent's id is <c>sa&lt;n&gt;</c> for its tape <c>&lt;parent&gt;__sub__&lt;n&gt;</c>. Tapes that
/// already exist are skipped, so on a resumed session new ids never collide with ids the orchestrator's tape
/// mentions from earlier runs (those sub-agents are gone). External agents take ids from the same sequence.</para>
/// </remarks>
internal sealed class SubAgentPool : IAsyncDisposable
{
    /// <summary>Separator between the orchestrator's tape name and a sub-agent's suffix (<c>main__sub__3</c>).</summary>
    public const string SubTapeSeparator = "__sub__";

    private readonly ISubAgentLauncher _launcher;
    private readonly IRemoteAgentConnector? _remote;
    private readonly ITapeStore _store;
    private readonly Func<string> _parentTapeName;
    private readonly SubAgentPoolOptions _options;
    private readonly Action<string> _log;
    private readonly ISubAgentObserver? _observer;
    private readonly List<Handle> _handles = [];
    private readonly HashSet<string> _allocatedTapes = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private long _useClock;

    public SubAgentPool(
        ISubAgentLauncher launcher, ITapeStore store, Func<string> parentTapeName, SubAgentPoolOptions options, Action<string>? log = null,
        IRemoteAgentConnector? remote = null, ISubAgentObserver? observer = null)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(parentTapeName);
        ArgumentNullException.ThrowIfNull(options);
        _launcher = launcher;
        _remote = remote;
        _store = store;
        _parentTapeName = parentTapeName;
        _options = options with { MaxLive = Math.Max(1, options.MaxLive), ReplyMaxChars = Math.Max(200, options.ReplyMaxChars) };
        _log = log ?? (_ => { });
        _observer = observer;
    }

    public SubAgentPoolOptions Options => _options;

    /// <summary>The external agents a brief may name.</summary>
    public IReadOnlyList<RemoteAgentInfo> RemoteAgents => _remote?.Agents ?? [];

    public IReadOnlyList<SubAgentInfo> List()
    {
        lock (_lock)
        {
            return [.. _handles.Select(h => new SubAgentInfo(h.Id, h.Name, h.State, h.Turns, h.Tape, h.Remote, h.Provider, h.Model, h.Tools))];
        }
    }

    /// <summary>Starts one sub-agent per brief, all in parallel, and returns each one's first reply.</summary>
    /// <param name="parentCallId">The orchestrator's tool call that delegates, for the observers.</param>
    public async Task<SubAgentStageResult> DelegateAsync(
        IReadOnlyList<SubAgentBrief> briefs, CancellationToken cancellationToken = default, string? parentCallId = null)
    {
        ArgumentNullException.ThrowIfNull(briefs);
        if (briefs.Count == 0)
        {
            throw new ArgumentException("'tasks' must contain at least one task.");
        }

        var checkedBriefs = new List<SubAgentBrief>(briefs.Count);
        foreach (var brief in briefs)
        {
            brief.Validate();
            if (brief.Agent.Trim().Length > 0 && FindRemote(brief.Agent) is null)
            {
                throw new ArgumentException(
                    $"Task '{brief.Name}': no external agent '{brief.Agent}'. " +
                    (RemoteAgents.Count == 0
                        ? "None are configured; leave 'agent' out to use a local sub-agent."
                        : $"Configured: {string.Join(", ", RemoteAgents.Select(a => a.Name))}; or leave 'agent' out for a local sub-agent."));
            }

            checkedBriefs.Add(CheckModel(brief));
        }

        briefs = checkedBriefs;

        var started = new List<(Handle Handle, SubAgentBrief Brief)>(briefs.Count);
        List<Handle> evicted;

        // Snapshot the tape store outside the lock: ListTapes() may do file I/O on JsonlTapeStore, and I/O inside
        // a lock starves every other pool operation (EndTurn, Fail, CloseAsync) that also needs it. The snapshot
        // may be momentarily stale, but AllocateTape also checks _allocatedTapes (registered under the lock), so
        // the worst case is skipping a tape number that another concurrent stage happened to free; that is safe.
        var existingTapes = _store.ListTapes().ToHashSet(StringComparer.Ordinal);

        lock (_lock)
        {
            var working = _handles.Count(h => h.State == SubAgentStates.Working);
            if (working + briefs.Count > _options.MaxLive)
            {
                throw new ArgumentException(
                    $"Cannot start {briefs.Count} sub-agent(s): {working} are still working and the limit is {_options.MaxLive}. " +
                    "Delegate fewer tasks at once.");
            }

            // Every check that can throw runs before the pool changes: a stage refused half-way through would
            // otherwise leave registered sub-agents stuck "working" that never start, and idle ones marked closed
            // that are never shut down.
            var reserved = new List<(string Tape, int Number)>(briefs.Count);
            foreach (var brief in briefs)
            {
                reserved.Add(AllocateTape(reserved, existingTapes, isLocal: FindRemote(brief.Agent) is null));
            }

            var live = _handles.Count(h => h.IsLive);
            evicted = [.. _handles
                .Where(h => h.State == SubAgentStates.Idle)
                .OrderBy(h => h.LastUsed)
                .Take(Math.Max(0, live + briefs.Count - _options.MaxLive))];
            foreach (var handle in evicted)
            {
                handle.State = SubAgentStates.Closed; // reserved now, shut down below
            }

            foreach (var (brief, (tape, number)) in briefs.Zip(reserved))
            {
                _allocatedTapes.Add(tape);
                var id = "sa" + number.ToString(CultureInfo.InvariantCulture);
                var name = string.IsNullOrWhiteSpace(brief.Name) ? id : brief.Name.Trim();
                var remote = FindRemote(brief.Agent)?.Name ?? "";
                var handle = new Handle(id, name, remote.Length == 0 ? tape : "", remote)
                {
                    Provider = brief.Provider,
                    Model = brief.Model,
                    Tools = brief.Tools,
                    LastUsed = ++_useClock,
                };
                _handles.Add(handle);
                started.Add((handle, brief with { Name = name }));
            }
        }

        foreach (var handle in evicted)
        {
            await ShutdownAsync(handle, "to make room").ConfigureAwait(false);
        }

        // Render once per brief here, then pass the same string to both the observer and StartAndRunAsync.
        // Rendering twice (here and inside StartAndRunAsync) would cause the log message and the actual message
        // sent to the sub-agent to differ if Render ever behaves non-deterministically.
        var replies = await Task.WhenAll(started.Select(s =>
            {
                var rendered = s.Brief.Render(_options.ReplyMaxChars);
                return ObservedAsync(s.Handle, rendered, s.Brief.Objective, parentCallId,
                    turn => StartAndRunAsync(s.Handle, rendered, turn, cancellationToken));
            }))
            .ConfigureAwait(false);
        return new SubAgentStageResult(replies, [.. evicted.Select(h => h.Id)]);
    }

    /// <summary>Sends each follow-up to its (idle) sub-agent, all in parallel, and returns the replies.</summary>
    public async Task<IReadOnlyList<SubAgentReply>> FollowUpAsync(
        IReadOnlyList<(string Id, string Message)> requests, CancellationToken cancellationToken = default, string? parentCallId = null)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            throw new ArgumentException("'requests' must contain at least one follow-up.");
        }

        var targets = new List<(Handle Handle, string Message)>(requests.Count);
        lock (_lock)
        {
            foreach (var (id, message) in requests)
            {
                if (string.IsNullOrWhiteSpace(message))
                {
                    throw new ArgumentException($"The follow-up for '{id}' is empty.");
                }

                var handle = Find(id);
                if (handle.State != SubAgentStates.Idle)
                {
                    throw new ArgumentException(
                        $"Sub-agent '{handle.Id}' is {handle.State}; only idle sub-agents take follow-ups. Delegate a new task instead, " +
                        "with everything it needs (including the earlier result) in its context.");
                }

                if (targets.Any(t => t.Handle == handle))
                {
                    throw new ArgumentException($"Sub-agent '{handle.Id}' appears twice; send it one follow-up at a time.");
                }

                targets.Add((handle, message));
            }

            foreach (var (handle, _) in targets)
            {
                handle.State = SubAgentStates.Working;
                handle.LastUsed = ++_useClock;
            }
        }

        var replies = await Task.WhenAll(targets.Select(t =>
            {
                var message = SubAgentBrief.RenderFollowUp(t.Message, _options.ReplyMaxChars);
                return ObservedAsync(t.Handle, message, t.Message, parentCallId, turn => RunTurnAsync(t.Handle, message, turn, cancellationToken));
            }))
            .ConfigureAwait(false);
        return replies;
    }

    /// <summary>Shuts down the given sub-agents (all live ones when <paramref name="ids"/> is empty); returns the ids closed.</summary>
    public async Task<IReadOnlyList<string>> CloseAsync(IReadOnlyList<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        List<Handle> targets;
        lock (_lock)
        {
            targets = ids.Count == 0 ? [.. _handles.Where(h => h.IsLive)] : [.. ids.Distinct(StringComparer.OrdinalIgnoreCase).Select(Find)];
            if (targets.FirstOrDefault(h => h.State == SubAgentStates.Working) is { } busy)
            {
                throw new ArgumentException($"Sub-agent '{busy.Id}' is still working.");
            }

            targets = [.. targets.Where(h => h.IsLive)];
            foreach (var handle in targets)
            {
                handle.State = SubAgentStates.Closed;
            }
        }

        foreach (var handle in targets)
        {
            await ShutdownAsync(handle).ConfigureAwait(false);
        }

        return [.. targets.Select(h => h.Id)];
    }

    public async ValueTask DisposeAsync()
    {
        List<Handle> live;
        List<Handle> failed;
        lock (_lock)
        {
            live = [.. _handles.Where(h => h.IsLive)];
            failed = [.. _handles.Where(h => h.State == SubAgentStates.Failed)];
            foreach (var handle in live)
            {
                handle.State = SubAgentStates.Closed;
            }
        }

        await Task.WhenAll(live.Select(h => ShutdownAsync(h))).ConfigureAwait(false);
        await Task.WhenAll(failed.Select(h => ReleaseAsync(h).AsTask())).ConfigureAwait(false); // killed already; free handles and clients
    }

    /// <remarks>
    /// <para>Connecting (starting a worker, or reading an external agent's card) streams nothing, so the idle clock
    /// can't bound it; <see cref="SubAgentPoolOptions.EffectiveConnectTimeout"/> does. The A2A clients have no overall
    /// timeout, and an endpoint that accepts the connection but never answers would otherwise hold the whole stage.</para>
    /// <para>The connection is stored under the lock, together with a look at the state: a pool disposed while this
    /// sub-agent was still connecting had no connection to shut down, so the one that arrives late is released here
    /// rather than left running.</para>
    /// </remarks>
    /// <summary>Runs one turn between its start and finish notifications to the observer.</summary>
    private async Task<SubAgentReply> ObservedAsync(
        Handle handle, string message, string objective, string? parentCallId, Func<SubAgentTurn, Task<SubAgentReply>> run)
    {
        SubAgentTurn turn;
        lock (_lock)
        {
            turn = new SubAgentTurn(handle.Id, handle.Name, handle.Turns + 1, parentCallId);
        }

        _observer?.OnTurnStarted(new SubAgentTurnStart(turn, handle.Remote, handle.Provider, handle.Model, handle.Tools, objective, message));
        try
        {
            var reply = await run(turn).ConfigureAwait(false);
            _observer?.OnTurnFinished(turn, reply);
            return reply;
        }
        catch (OperationCanceledException)
        {
            _observer?.OnTurnFinished(turn, Reply(handle, SubAgentStatuses.Error, "cancelled"));
            throw;
        }
    }

    private async Task<SubAgentReply> StartAndRunAsync(Handle handle, string renderedBrief, SubAgentTurn turn, CancellationToken cancellationToken)
    {
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connect.CancelAfter(_options.EffectiveConnectTimeout);
        try
        {
            var connection = handle.Remote.Length == 0
                ? await _launcher.LaunchAsync(handle.Tape, handle.Provider, handle.Model, handle.Tools, connect.Token).ConfigureAwait(false)
                : await _remote!.ConnectAsync(handle.Remote, handle.Model, connect.Token).ConfigureAwait(false);
            bool closedMeanwhile;
            lock (_lock)
            {
                handle.Connection = connection;
                closedMeanwhile = handle.State == SubAgentStates.Closed;
            }

            if (closedMeanwhile)
            {
                // Disposal found no connection to shut down, so it is released here, before any turn runs on it.
                await ReleaseAsync(handle).ConfigureAwait(false);
                _log($"{handle.Id} '{handle.Name}' closed before it started");
                return Reply(handle, SubAgentStatuses.Error, "The sub-agent was closed before it started (the orchestrator is shutting down).");
            }

            handle.Session = await connection.Agent.CreateSessionAsync(connect.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Fail(handle, "cancelled");
            throw;
        }
        catch (OperationCanceledException) when (connect.IsCancellationRequested)
        {
            return Fail(handle, $"The sub-agent could not be reached within {_options.EffectiveConnectTimeout.TotalSeconds:0} seconds.");
        }
        catch (Exception ex)
        {
            // Anything can go wrong reaching a process or a remote agent; it fails this item, not the stage.
            return Fail(handle, $"The sub-agent could not be started: {ex.Message}");
        }

        _log(handle.Remote.Length == 0
            ? $"{handle.Id} '{handle.Name}' started{(handle.Connection.ProcessId is { } pid ? $" (pid {pid})" : "")} · {handle.Provider} {handle.Model} · tape {handle.Tape}"
            : $"{handle.Id} '{handle.Name}' connected · external agent {handle.Remote}{(handle.Model.Length > 0 ? " " + handle.Model : "")}");
        return await RunTurnAsync(handle, renderedBrief, turn, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SubAgentReply> RunTurnAsync(Handle handle, string message, SubAgentTurn turn, CancellationToken cancellationToken)
    {
        var connection = handle.Connection!; // the handle is already working: new ones start so, FollowUpAsync sets it
        var clock = Stopwatch.StartNew();
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(_options.IdleTimeout);
        var content = new StringBuilder();
        SubAgentUpdate? final = null;
        // TurnToken links the pool's idle timeout with any connection-specific kill signal (e.g. ClaudeCode's
        // per-turn CancellationTokenSource) so that Kill() can stop an in-flight turn without requiring the
        // pool's outer cancellation token to be fired first.
        var turnToken = connection.TurnToken(idle.Token);
        try
        {
            await foreach (var update in connection.Agent.RunStreamingAsync(message, handle.Session, cancellationToken: turnToken)
                .WithCancellation(turnToken).ConfigureAwait(false))
            {
                idle.CancelAfter(_options.IdleTimeout); // every update restarts the inactivity clock
                var classified = connection.Classify(update);
                switch (classified.Kind)
                {
                    case SubAgentUpdateKind.Progress:
                        if (classified.Text.Trim().Length > 0)
                        {
                            _log($"{handle.Id} '{handle.Name}' {classified.Text.Trim()}");
                        }

                        if (classified.Activity is { } activity)
                        {
                            _observer?.OnActivity(turn, activity);
                        }
                        else if (classified.Text.Trim().Length > 0)
                        {
                            _observer?.OnActivity(turn, new SubAgentActivity(SubAgentActivityTypes.Note, classified.Text.Trim()));
                        }

                        break;
                    case SubAgentUpdateKind.Content:
                        content.Append(classified.Text);
                        if (classified.Text.Length > 0)
                        {
                            _observer?.OnActivity(turn, new SubAgentActivity(SubAgentActivityTypes.Reply, classified.Text));
                        }

                        break;
                    case SubAgentUpdateKind.Final:
                        final = classified;
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Fail(handle, "cancelled");
            throw;
        }
        catch (OperationCanceledException)
        {
            return Fail(
                handle,
                $"The sub-agent sent nothing for {_options.IdleTimeout.TotalSeconds:0} seconds and was terminated after {Elapsed(clock)}.");
        }
        catch (Exception ex) when (connection.TurnFailure(ex) is { } reason)
        {
            // Only the turn failed (a Claude Code run that ended in an error, say): the sub-agent takes follow-ups.
            EndTurn(handle);
            _log($"{handle.Id} '{handle.Name}' turn failed in {Elapsed(clock)} · {reason}");
            return Reply(handle, SubAgentStatuses.Error, reason);
        }
        catch (Exception ex)
        {
            // Transport, protocol and remote errors all fail this one sub-agent, not the orchestrator's turn.
            return Fail(handle, $"Lost the connection to the sub-agent: {ex.Message} ({connection.Diagnostics}).");
        }

        if (final is null)
        {
            return EndedUnfinished(handle, content.ToString().Trim(), connection.Diagnostics);
        }

        var status = final.Value.Status;
        var output = ReplyText(content.ToString().Trim(), final);
        var truncated = final.Value.Truncated;
        if (output.Length > _options.ReplyMaxChars)
        {
            output = SubAgentBrief.Truncate(output, _options.ReplyMaxChars); // backstop: a RedStar worker enforces this too, external agents don't
            truncated = true;
        }

        EndTurn(handle);
        _log($"{handle.Id} '{handle.Name}' replied in {Elapsed(clock)} · {status} · {output.Length} chars{(truncated ? " (truncated)" : "")}");
        return Reply(handle, status, output, truncated);
    }

    /// <summary>Counts a finished turn and makes the sub-agent idle, unless the pool closed it meanwhile.</summary>
    private void EndTurn(Handle handle)
    {
        lock (_lock)
        {
            handle.Turns++;
            if (handle.State == SubAgentStates.Working)
            {
                handle.State = SubAgentStates.Idle;
            }
        }
    }

    /// <summary>The reply text of a turn: its streamed content, its final status text, or both.</summary>
    /// <remarks>
    /// Content is the reply, and an <c>ok</c> final's text adds nothing to it. But an agent can stream part of a reply
    /// and then fail or ask for input (a RedStar worker never does; external agents may). Then the final's text is the
    /// reason or the question, which the orchestrator needs most, so it comes first: the backstop cut at
    /// <see cref="SubAgentPoolOptions.ReplyMaxChars"/> can only shorten the partial content after it.
    /// </remarks>
    private static string ReplyText(string content, SubAgentUpdate? final)
    {
        var finalText = final?.Text.Trim() ?? "";
        if (content.Length == 0)
        {
            return finalText;
        }

        return final is { Status: SubAgentStatuses.Error or SubAgentStatuses.InputRequired } f && finalText.Length > 0
            ? $"{finalText}\n\n{(f.Status == SubAgentStatuses.Error ? "Partial reply before the failure:" : "Partial reply so far:")}\n{content}"
            : content;
    }

    /// <summary>A turn whose stream ended with no final status: the sub-agent broke off, whatever it sent before.</summary>
    /// <remarks>
    /// Every turn ends with a final event (a completed, failed or input-required task, or a plain message reply).
    /// A stream that just stops means the agent crashed or dropped the turn, so reply content that came before it is
    /// a fragment of unknown size, never a whole reply: reporting it <c>ok</c> would have the orchestrator act on a
    /// cut-off answer. It fails the sub-agent like any other protocol break, with the fragment kept under a label
    /// after the reason (as <see cref="ReplyText"/> does for a reported failure), so the cap only shortens the fragment.
    /// </remarks>
    private SubAgentReply EndedUnfinished(Handle handle, string partial, string diagnostics)
    {
        if (partial.Length == 0)
        {
            return Fail(handle, $"The sub-agent ended its turn without replying ({diagnostics}).");
        }

        var output = $"The sub-agent's turn ended before it finished, without a final status ({diagnostics}).\n\n" +
            $"Partial reply before it broke off:\n{partial}";
        return output.Length > _options.ReplyMaxChars
            ? Fail(handle, SubAgentBrief.Truncate(output, _options.ReplyMaxChars), truncated: true)
            : Fail(handle, output);
    }

    /// <remarks>
    /// A sub-agent the pool closed while its turn ran (disposal, or an eviction) stays closed: its turn then ends
    /// with an error, and reporting it failed would make the pool's disposal look like a crash.
    /// </remarks>
    private SubAgentReply Fail(Handle handle, string reason, bool truncated = false)
    {
        lock (_lock)
        {
            if (handle.State != SubAgentStates.Closed)
            {
                handle.State = SubAgentStates.Failed;
            }
        }

        handle.Connection?.Kill();
        _log($"{handle.Id} '{handle.Name}' failed · {FirstLine(reason)}");
        return Reply(handle, SubAgentStatuses.Error, reason, truncated);
    }

    /// <summary>Releases a handle every caller has already marked <see cref="SubAgentStates.Closed"/> under the lock.</summary>
    private async Task ShutdownAsync(Handle handle, string? why = null)
    {
        if (handle.Connection is null)
        {
            return;
        }

        await ReleaseAsync(handle).ConfigureAwait(false);
        _log($"{handle.Id} '{handle.Name}' closed{(why is null ? "" : " " + why)}");
        _observer?.OnClosed(handle.Id, why ?? "closed");
    }

    /// <summary>Disposes the handle's connection once; never throws.</summary>
    /// <remarks>
    /// Callers release after the pool has already changed: an eviction runs after the stage's new sub-agents are
    /// registered as working, and closing or disposal after the handles are marked closed. A connection whose
    /// disposal throws (a process that can't be signalled, a CLI driver that fails to stop) would otherwise end that
    /// call half-way: new sub-agents that never start yet count as working against the limit for the rest of the
    /// session, and the other handles in the batch are never released. The connection is gone either way, so the
    /// error is logged and the release counts as done.
    /// </remarks>
    private async ValueTask ReleaseAsync(Handle handle)
    {
        if (handle.Connection is not { } connection || Interlocked.Exchange(ref handle.Released, 1) != 0)
        {
            return;
        }

        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log($"{handle.Id} '{handle.Name}' did not shut down cleanly · {ex.Message}");
        }
    }

    /// <summary>
    /// The brief with its provider and model checked against where it goes, and the provider made canonical. The
    /// orchestrator always chooses: a local sub-agent needs both (it never inherits the orchestrator's), an agent with
    /// a <see cref="RemoteAgentInfo.ModelHint"/> (Claude Code) needs a model and is its own provider, and an A2A agent
    /// runs its own model, so naming one there is a mistake worth reporting rather than ignoring.
    /// </summary>
    private SubAgentBrief CheckModel(SubAgentBrief brief)
    {
        var provider = brief.Provider.Trim();
        var model = brief.Model.Trim();
        var providers = _options.EffectiveProviders;
        var remote = FindRemote(brief.Agent);
        if (remote is not null && brief.Tools.Count > 0)
        {
            throw new ArgumentException(
                $"Task '{brief.Name}': '{remote.Name}' is an external agent with its own tools; leave 'tools' out (it is only for local sub-agents).");
        }

        if (remote is null)
        {
            if (provider.Length == 0 || model.Length == 0)
            {
                throw new ArgumentException(
                    $"Task '{brief.Name}': a local sub-agent needs both 'provider' ({string.Join(", ", providers)}) and 'model'. " +
                    "Choose them for the work item; it does not inherit yours.");
            }

            var canonical = providers.FirstOrDefault(p => string.Equals(p, provider, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Task '{brief.Name}': unknown provider '{provider}'. Use one of: {string.Join(", ", providers)}.");
            IReadOnlyList<string> tools;
            try
            {
                tools = WorkspaceTools.Normalize(brief.Tools, [.. _options.EffectiveGrantableTools]);
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"Task '{brief.Name}': {ex.Message}");
            }

            return brief with { Provider = canonical, Model = model, Tools = tools };
        }

        if (remote.ModelHint is { } hint)
        {
            if (provider.Length > 0 && !string.Equals(provider, remote.Name, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Task '{brief.Name}': '{remote.Name}' is its own provider; leave 'provider' out and name only the 'model' ({hint}).");
            }

            return model.Length > 0
                ? brief with { Provider = "", Model = model }
                : throw new ArgumentException($"Task '{brief.Name}': '{remote.Name}' needs a 'model': {hint}.");
        }

        return provider.Length == 0 && model.Length == 0
            ? brief
            : throw new ArgumentException(
                $"Task '{brief.Name}': '{remote.Name}' is an external A2A agent that runs its own model; leave 'provider' and 'model' out.");
    }

    private RemoteAgentInfo? FindRemote(string name) =>
        name.Trim().Length == 0 ? null : RemoteAgents.FirstOrDefault(a => string.Equals(a.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string Elapsed(Stopwatch clock) =>
        clock.Elapsed.TotalSeconds < 60
            ? clock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s"
            : clock.Elapsed.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    /// <summary>A failure's first line, for the log: a reason may carry a partial reply after it.</summary>
    private static string FirstLine(string text) => text.Split('\n', 2)[0].TrimEnd();

    private static SubAgentReply Reply(Handle handle, string status, string output, bool truncated = false) =>
        new(handle.Id, handle.Name, status, output, truncated);

    private Handle Find(string id) =>
        _handles.FirstOrDefault(h => string.Equals(h.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException(
            $"No sub-agent '{id}' in this run (sub-agents do not survive a restart). " +
            $"Known: {(_handles.Count == 0 ? "none" : string.Join(", ", _handles.Select(h => $"{h.Id} ({h.State})")))}.");

    /// <summary>
    /// The first free <c>&lt;parent&gt;__sub__&lt;n&gt;</c>: never one in the store, never one already handed out, and
    /// never an <c>n</c> whose id <c>sa&lt;n&gt;</c> this run already uses (after <c>,fork</c> the parent name changes).
    /// Nothing is recorded: the caller adds the tape to <see cref="_allocatedTapes"/> once the whole stage is accepted.
    /// </summary>
    /// <param name="reserved">Tapes already picked for earlier items of the same stage.</param>
    /// <param name="existingTapes">Pre-snapshotted tape names from the store (taken outside the lock to avoid I/O under it).</param>
    /// <param name="isLocal">Whether a worker will record to the tape. Only then must the name be a valid tape name;
    /// an external agent takes just the id, so a long parent name never blocks it.</param>
    private (string Tape, int Number) AllocateTape(
        IReadOnlyCollection<(string Tape, int Number)> reserved, HashSet<string> existingTapes, bool isLocal)
    {
        var parent = _parentTapeName();
        var usedIds = _handles.Select(h => h.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var n = 1; ; n++)
        {
            var name = parent + SubTapeSeparator + n.ToString(CultureInfo.InvariantCulture);
            if (!existingTapes.Contains(name)
                && !usedIds.Contains("sa" + n.ToString(CultureInfo.InvariantCulture))
                && !_allocatedTapes.Contains(name)
                && !reserved.Any(r => r.Number == n))
            {
                if (isLocal)
                {
                    TapeNames.Validate(name);
                }

                return (name, n);
            }
        }
    }

    private sealed class Handle(string id, string name, string tape, string remote)
    {
        public string Id { get; } = id;

        public string Name { get; } = name;

        /// <summary>A local sub-agent's tape; empty for an external agent.</summary>
        public string Tape { get; } = tape;

        /// <summary>The external agent's configured name; empty for a local sub-agent.</summary>
        public string Remote { get; } = remote;

        /// <summary>A local sub-agent's provider (canonical name); empty for an external agent.</summary>
        public string Provider { get; init; } = "";

        /// <summary>The model the task named; empty for an A2A agent.</summary>
        public string Model { get; init; } = "";

        /// <summary>The workspace tools a local sub-agent was granted at spawn.</summary>
        public IReadOnlyList<string> Tools { get; init; } = [];

        public ISubAgentConnection? Connection { get; set; }

        /// <summary>1 once <see cref="Connection"/> has been disposed (closing and pool disposal can both reach it).</summary>
        public int Released;

        public AgentSession? Session { get; set; }

        /// <summary>Read and written only under the pool's lock: parallel turns, closing and disposal all change it.</summary>
        public string State { get; set; } = SubAgentStates.Working;

        /// <summary>Under the pool's lock, like <see cref="State"/>.</summary>
        public int Turns { get; set; }

        /// <summary>A logical clock: higher = used more recently. Picks which idle sub-agents to close first.</summary>
        public long LastUsed { get; set; }

        public bool IsLive => State is SubAgentStates.Working or SubAgentStates.Idle;
    }
}