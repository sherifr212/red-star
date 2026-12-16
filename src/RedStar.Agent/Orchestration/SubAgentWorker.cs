using System.Threading.Channels;

using A2A;

using RedStar.Agent.Context;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;

namespace RedStar.Agent.Orchestration;

/// <summary>The outcome of one sub-agent turn.</summary>
internal sealed record SubAgentTurnResult(string Status, string Text, bool Truncated = false);

/// <summary>
/// The sub-agent side, as an A2A agent handler: <c>redstar-agent worker</c> hosts it with <see cref="SubAgentHost"/>.
/// Each incoming A2A message is one turn, run as a normal tape-agent turn on the sub-agent's own tape, and answered
/// as an A2A task (see <see cref="SubAgentA2A"/>): <c>working</c> progress notes, the reply as an artifact, then
/// <c>completed</c> or <c>failed</c>.
/// </summary>
/// <remarks>
/// <para>Only <see cref="RunResult.FinalText"/> -- the model's last answer of the turn -- ever leaves this process
/// as a reply. While the turn runs, everything it does is streamed as activity (<see cref="ProgressObserver"/>):
/// the orchestrator shows it to the user and uses it as a liveness signal, but never hands it to its model. The full
/// tool arguments and results stay on the sub-agent's tape; the activity carries previews.</para>
/// <para>The reply-size limit is enforced here as well as asked for in the prompt: an over-long reply gets one
/// request to condense, and is then cut to the limit and flagged truncated, so the orchestrator's context can't be
/// flooded by a sub-agent that ignores its contract. A turn that runs out of steps gets one request for a
/// best-effort partial reply, so the orchestrator has something to act on.</para>
/// <para>One worker is one sub-agent with one tape, so it serves exactly one A2A conversation: the first
/// <c>contextId</c> it sees. Messages in another context, and a second message while a turn is running, are
/// rejected rather than mixed into the tape.</para>
/// </remarks>
internal sealed class SubAgentWorker : IAgentHandler
{
    /// <summary>The longest gap between heartbeats, whatever the idle timeout.</summary>
    public static readonly TimeSpan MaxHeartbeatInterval = TimeSpan.FromSeconds(30);

    private readonly TapeAgentRunner _runner;
    private readonly int _replyMaxChars;
    private readonly TimeSpan _heartbeat;
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly Lock _lock = new();
    private string? _contextId;

    /// <param name="runner">Runs the turns on this sub-agent's tape.</param>
    /// <param name="replyMaxChars">The reply-size limit.</param>
    /// <param name="heartbeatInterval">How often a running turn tells the orchestrator it is alive; see
    /// <see cref="HeartbeatFor"/>. Defaults to <see cref="MaxHeartbeatInterval"/>.</param>
    public SubAgentWorker(TapeAgentRunner runner, int replyMaxChars, TimeSpan? heartbeatInterval = null)
    {
        ArgumentNullException.ThrowIfNull(runner);
        _runner = runner;
        _replyMaxChars = Math.Max(200, replyMaxChars);
        _heartbeat = heartbeatInterval is { } interval && interval > TimeSpan.Zero ? interval : MaxHeartbeatInterval;
    }

    /// <summary>
    /// The heartbeat interval for an orchestrator idle timeout: a third of it, so two beats can be lost before the
    /// orchestrator gives up, and never more than <see cref="MaxHeartbeatInterval"/>.
    /// </summary>
    /// <remarks>
    /// Progress notes only go out when a step starts or a tool is called, so without a heartbeat one long model call
    /// (a reasoning model thinking for minutes) is indistinguishable from a hung worker and gets killed while working.
    /// The worker reads the same <c>TapeAgent:SubAgentIdleTimeoutSeconds</c> as its orchestrator.
    /// </remarks>
    public static TimeSpan HeartbeatFor(TimeSpan idleTimeout)
    {
        var third = idleTimeout / 3;
        return third < MaxHeartbeatInterval ? third : MaxHeartbeatInterval;
    }

    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(eventQueue);
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        await updater.SubmitAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

        var prompt = string.Join("\n", context.IncomingMessage?.Parts.Select(p => p.Text).OfType<string>() ?? []).Trim();
        if (prompt.Length == 0)
        {
            await RejectAsync(updater, "The message has no text.", cancellationToken).ConfigureAwait(false);
            return;
        }

        lock (_lock)
        {
            _contextId ??= context.ContextId;
        }

        if (!string.Equals(_contextId, context.ContextId, StringComparison.Ordinal))
        {
            await RejectAsync(updater, "This sub-agent serves one conversation; start a new sub-agent for another.", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (!await _turnGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            await RejectAsync(updater, "This sub-agent is still working on its previous turn.", cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await updater.StartWorkAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var progress = new ProgressObserver(updater, context.ContextId, context.TaskId, _heartbeat);
            SubAgentTurnResult result;
            try
            {
                result = await RunTurnAsync(prompt, progress, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await progress.DrainAsync().ConfigureAwait(false); // notes go out before the reply, never after it
            }

            if (result.Status == SubAgentStatuses.Error)
            {
                await updater.FailAsync(
                    SubAgentA2A.AgentMessage(result.Text, context.ContextId, context.TaskId),
                    SubAgentA2A.FinalMetadata(result.Status, truncated: false),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            await updater.AddArtifactAsync([Part.FromText(result.Text)], name: "reply", cancellationToken: cancellationToken).ConfigureAwait(false);
            await updater.CompleteAsync(metadata: SubAgentA2A.FinalMetadata(result.Status, result.Truncated), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _turnGate.Release();
        }
    }

    public Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken) =>
        new TaskUpdater(eventQueue, context.TaskId, context.ContextId).CancelAsync(cancellationToken: cancellationToken).AsTask();

    internal async Task<SubAgentTurnResult> RunTurnAsync(string prompt, IRunObserver observer, CancellationToken cancellationToken)
    {
        try
        {
            var status = SubAgentStatuses.Ok;
            var result = await _runner.RunAsync(prompt, observer, cancellationToken).ConfigureAwait(false);
            if (result.HitStepLimit)
            {
                status = SubAgentStatuses.StepLimit;
                result = await _runner.RunAsync(SubAgentBrief.RenderStepLimit(), observer, cancellationToken).ConfigureAwait(false);
                if (result.HitStepLimit || string.IsNullOrWhiteSpace(result.FinalText))
                {
                    return new(status, "The sub-agent ran out of steps without a reply. Send a narrower follow-up to continue, or re-plan.");
                }
            }

            var text = result.FinalText.Trim();
            if (text.Length <= _replyMaxChars)
            {
                return new(status, text);
            }

            var retry = await _runner.RunAsync(SubAgentBrief.RenderCondense(text.Length, _replyMaxChars), observer, cancellationToken)
                .ConfigureAwait(false);
            if (!retry.HitStepLimit && retry.FinalText.Trim() is { Length: > 0 } condensed && condensed.Length < text.Length)
            {
                text = condensed;
            }

            return text.Length <= _replyMaxChars ? new(status, text) : new(status, SubAgentBrief.Truncate(text, _replyMaxChars), Truncated: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(SubAgentStatuses.Error, $"The sub-agent's turn failed: {ex.Message}");
        }
    }

    private static async Task RejectAsync(TaskUpdater updater, string reason, CancellationToken cancellationToken) =>
        await updater.RejectAsync(SubAgentA2A.AgentMessage(reason, updater.ContextId, updater.TaskId), cancellationToken: cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Streams the turn to the orchestrator as <c>working</c> status updates: each carries one
    /// <see cref="SubAgentActivity"/> in its <see cref="SubAgentA2A.EventKey"/> metadata (text and reasoning as they
    /// stream, steps, tool calls with an argument preview, shell output, tool results with a preview), and a one-line
    /// note in its message for step and tool markers.
    /// </summary>
    /// <remarks>
    /// <para>The orchestrator shows these to the user (console, run UI) and uses them as a liveness signal; its model
    /// never sees them. Only the contracted reply reaches the model.</para>
    /// <para><see cref="IRunObserver"/> is synchronous, so updates go through an unbounded channel that one pump task
    /// writes to the A2A event queue in order; the runner never blocks on the network. The pump merges consecutive
    /// text, reasoning and tool-output pieces that are already waiting into one update, so a fast model doesn't turn
    /// into one HTTP event per token. A failed write (the orchestrator went away) ends the pump quietly: the turn's
    /// final write reports a dead connection anyway. While the turn runs, a heartbeat adds an empty update every
    /// interval, which restarts the orchestrator's idle clock but isn't shown.</para>
    /// </remarks>
    internal sealed class ProgressObserver : IRunObserver
    {
        private const int MaxMergedChars = 4000;

        private readonly Channel<(string Note, SubAgentActivity? Activity)> _updates =
            Channel.CreateUnbounded<(string Note, SubAgentActivity? Activity)>(new UnboundedChannelOptions { SingleReader = true });

        private readonly CancellationTokenSource _stopHeartbeat = new();
        private readonly Task _pump;
        private readonly Task _heartbeat;
        /// <summary>
        /// Any exception the pump encountered that is not a normal shutdown: captured so <see cref="DrainAsync"/>
        /// can expose it to the caller, distinguishing a cancelled orchestrator connection from a clean finish.
        /// </summary>
        private Exception? _pumpFault;

        public ProgressObserver(TaskUpdater updater, string contextId, string taskId, TimeSpan heartbeatInterval)
        {
            _pump = Task.Run(async () =>
            {
                try
                {
                    var reader = _updates.Reader;
                    while (await reader.WaitToReadAsync().ConfigureAwait(false))
                    {
                        while (reader.TryRead(out var update))
                        {
                            update = Merge(update, reader);
                            var metadata = update.Activity is { } activity
                                ? new Dictionary<string, System.Text.Json.JsonElement> { [SubAgentA2A.EventKey] = activity.ToElement() }
                                : null;
                            await updater.StartWorkAsync(SubAgentA2A.AgentMessage(update.Note, contextId, taskId), metadata).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException ex)
                {
                    // The orchestrator disconnected mid-turn. Record so DrainAsync can surface it.
                    Volatile.Write(ref _pumpFault, ex);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ChannelClosedException)
                {
                    // Channel closed or updater rejected — normal shutdown; not an error.
                }
            });
            _heartbeat = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(heartbeatInterval);
                try
                {
                    while (await timer.WaitForNextTickAsync(_stopHeartbeat.Token).ConfigureAwait(false))
                    {
                        _updates.Writer.TryWrite(("", null));
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        public void OnStepStarted(int step, TapeView view) =>
            Send(step > 1 ? $"step {step}" : "", new SubAgentActivity(SubAgentActivityTypes.Step, Step: step));

        public void OnReasoningDelta(string text) => Send("", new SubAgentActivity(SubAgentActivityTypes.Reasoning, text));

        public void OnTextDelta(string text) => Send("", new SubAgentActivity(SubAgentActivityTypes.Text, text));

        public void OnToolCall(RecordedToolCall call) =>
            Send(
                $"→ {call.Name}",
                new SubAgentActivity(SubAgentActivityTypes.ToolCall, SubAgentActivity.Preview(call.Arguments.GetRawText()), call.Id, call.Name));

        public void OnToolProgress(RecordedToolCall call, string text) =>
            Send("", new SubAgentActivity(SubAgentActivityTypes.ToolOutput, text, call.Id, call.Name));

        public void OnToolResult(RecordedToolCall call, Tools.ToolOutcome outcome) =>
            Send(
                "",
                new SubAgentActivity(SubAgentActivityTypes.ToolResult, SubAgentActivity.Preview(outcome.Output), call.Id, call.Name, outcome.IsError));

        public void OnCompacted(TapeEntry anchor, int tokensBefore) =>
            Send($"compacted ~{tokensBefore} tokens", new SubAgentActivity(SubAgentActivityTypes.Compacted, $"compacted ~{tokensBefore} tokens"));

        /// <summary>
        /// Waits for all pending progress updates to be sent, then stops. If the pump faulted with an
        /// <see cref="OperationCanceledException"/> (the orchestrator disconnected), that exception is
        /// re-thrown here so the caller's turn ends with the right exception type rather than silently
        /// succeeding while the connection is gone.
        /// </summary>
        public async Task DrainAsync()
        {
            await _stopHeartbeat.CancelAsync().ConfigureAwait(false);
            await _heartbeat.ConfigureAwait(false);
            _stopHeartbeat.Dispose();
            _updates.Writer.TryComplete();
            await _pump.ConfigureAwait(false);
            // Re-throw after the pump finishes, so notes go out before the exception propagates.
            if (Volatile.Read(ref _pumpFault) is { } fault)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fault).Throw();
            }
        }

        private void Send(string note, SubAgentActivity activity) => _updates.Writer.TryWrite((note, activity));

        /// <summary>
        /// <paramref name="first"/> with the streamed pieces of the same kind (and tool call) that are already queued
        /// behind it appended, up to <see cref="MaxMergedChars"/>. Nothing waits: only what is already there merges.
        /// </summary>
        private static (string Note, SubAgentActivity? Activity) Merge(
            (string Note, SubAgentActivity? Activity) first, ChannelReader<(string Note, SubAgentActivity? Activity)> reader)
        {
            if (first.Activity is not { Type: SubAgentActivityTypes.Text or SubAgentActivityTypes.Reasoning or SubAgentActivityTypes.ToolOutput } activity)
            {
                return first;
            }

            var text = new System.Text.StringBuilder(activity.Text);
            while (text.Length < MaxMergedChars
                   && reader.TryPeek(out var next)
                   && next.Note.Length == 0
                   && next.Activity is { } following
                   && following.Type == activity.Type
                   && following.ToolCallId == activity.ToolCallId
                   && reader.TryRead(out _))
            {
                text.Append(following.Text);
            }

            return (first.Note, activity with { Text = text.ToString() });
        }
    }
}
