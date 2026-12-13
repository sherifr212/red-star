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
/// as a reply. The reasoning, tool calls and tool results the turn produced stay on the sub-agent's tape; while the
/// turn runs, only one-line progress notes (step numbers, tool names) are sent, which the orchestrator shows to the
/// user and uses as a liveness signal.</para>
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
    private readonly TapeAgentRunner _runner;
    private readonly int _replyMaxChars;
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly Lock _lock = new();
    private string? _contextId;

    public SubAgentWorker(TapeAgentRunner runner, int replyMaxChars)
    {
        ArgumentNullException.ThrowIfNull(runner);
        _runner = runner;
        _replyMaxChars = Math.Max(200, replyMaxChars);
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
            var progress = new ProgressObserver(updater, context.ContextId, context.TaskId);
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

            return text.Length <= _replyMaxChars ? new(status, text) : new(status, text[.._replyMaxChars], Truncated: true);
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
    /// Turns run events into <c>working</c> status updates carrying a one-line note: the step number and the tools
    /// being called -- never their arguments or results, which are the sub-agent's private working context.
    /// </summary>
    /// <remarks>
    /// <see cref="IRunObserver"/> is synchronous, so notes go through an unbounded channel that one pump task writes
    /// to the A2A event queue in order; the runner never blocks on the network. A failed write (the orchestrator went
    /// away) ends the pump quietly: the turn's final write reports a dead connection anyway.
    /// </remarks>
    internal sealed class ProgressObserver : IRunObserver
    {
        private readonly Channel<string> _notes = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Task _pump;

        public ProgressObserver(TaskUpdater updater, string contextId, string taskId)
        {
            _pump = Task.Run(async () =>
            {
                try
                {
                    await foreach (var note in _notes.Reader.ReadAllAsync().ConfigureAwait(false))
                    {
                        await updater.StartWorkAsync(SubAgentA2A.AgentMessage(note, contextId, taskId)).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ChannelClosedException or OperationCanceledException)
                {
                }
            });
        }

        public void OnStepStarted(int step, TapeView view)
        {
            if (step > 1)
            {
                _notes.Writer.TryWrite($"step {step}");
            }
        }

        public void OnToolCall(RecordedToolCall call) => _notes.Writer.TryWrite($"→ {call.Name}");

        public void OnCompacted(TapeEntry anchor, int tokensBefore) => _notes.Writer.TryWrite($"compacted ~{tokensBefore} tokens");

        public Task DrainAsync()
        {
            _notes.Writer.TryComplete();
            return _pump;
        }
    }
}