using System.Text.Json;
using System.Threading.Channels;

using AGUI.Abstractions;

using RedStar.Agent.Context;
using RedStar.Agent.Orchestration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;
using RedStar.Agent.Tools;

namespace RedStar.Agent.Ui;

/// <summary>Names of the RedStar-specific <see cref="CustomEvent"/>s the run UI understands.</summary>
internal static class AgUiCustomEvents
{
    /// <summary>Output a running tool produced so far: <c>{toolCallId, text}</c>.</summary>
    public const string ToolOutput = "redstar.tool_output";

    /// <summary>A tool result's error flag: <c>{toolCallId}</c> (AG-UI's result event has none).</summary>
    public const string ToolError = "redstar.tool_error";

    /// <summary>The agent compacted its context: <c>{text}</c>.</summary>
    public const string Compacted = "redstar.compacted";

    /// <summary>A sub-agent's free-text progress note: <c>{text}</c>.</summary>
    public const string Note = "redstar.note";

    /// <summary>A sub-agent was shut down: <c>{id, why}</c>.</summary>
    public const string SubAgentClosed = "redstar.subagent_closed";
}

/// <summary>
/// Turns one parent run, and everything its sub-agents do while it runs, into AG-UI events for the run's UI.
/// </summary>
/// <remarks>
/// <para><b>Nesting.</b> The parent's events carry no <c>subagentRunId</c>. Each sub-agent turn opens with
/// <c>SUBAGENT_STARTED</c> (its <see cref="SubAgentTurn.RunId"/>, the task's name and objective, and the
/// orchestrator's delegating tool call as <c>parentToolCallId</c>), then the brief exactly as sent, then everything
/// the sub-agent streams -- steps, text, reasoning, tool calls and results -- tagged with that run id, and closes with
/// <c>SUBAGENT_FINISHED</c> or <c>SUBAGENT_ERROR</c>. Sub-agents' tool call ids are prefixed with their run id,
/// since two sub-agents' models may pick the same ids.</para>
/// <para><b>Concurrency.</b> Sub-agent callbacks arrive from the pool's tasks, in parallel with each other and with
/// the parent's runner. One lock orders every event and guards the per-stream state (which text, reasoning and step
/// is open), so each stream's START/CONTENT/END sequence stays well formed while streams interleave.</para>
/// <para><b>Nothing leaks.</b> Events go only to the sink of the run that is in progress (<see cref="Begin"/>); a
/// sub-agent event outside a run (none is expected) is dropped. None of this reaches any model.</para>
/// </remarks>
internal sealed class AgUiEventBridge : IRunObserver, ISubAgentObserver
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Stream> _streams = new(StringComparer.Ordinal);
    private ChannelWriter<BaseEvent>? _sink;

    /// <summary>Raised (outside the lock) when the run's state (plan, sub-agents) may have changed.</summary>
    public event Action? StateChanged;

    /// <summary>Starts sending events to <paramref name="sink"/>, the current run's stream.</summary>
    public void Begin(ChannelWriter<BaseEvent> sink)
    {
        lock (_lock)
        {
            _sink = sink;
            _streams.Clear();
        }
    }

    /// <summary>Closes whatever is still open and stops sending events.</summary>
    public void End()
    {
        lock (_lock)
        {
            foreach (var stream in _streams.Values)
            {
                CloseAll(stream);
            }

            _streams.Clear();
            _sink = null;
        }
    }

    /// <summary>Sends one event to the current run, if any.</summary>
    public void Emit(BaseEvent e)
    {
        lock (_lock)
        {
            _sink?.TryWrite(e);
        }
    }

    // ---- the parent run (IRunObserver) ----

    public void OnStepStarted(int step, TapeView view) => WithStream(null, s => StartStep(s, step));

    public void OnReasoningDelta(string text) => WithStream(null, s => Reasoning(s, text));

    public void OnTextDelta(string text) => WithStream(null, s => Text(s, text));

    public void OnToolCall(RecordedToolCall call) =>
        WithStream(null, s => ToolCall(s, call.Id, call.Name, call.Arguments.ValueKind == JsonValueKind.Undefined ? "{}" : call.Arguments.GetRawText()));

    public void OnToolProgress(RecordedToolCall call, string text) => WithStream(null, s => ToolOutput(s, call.Id, text));

    public void OnToolResult(RecordedToolCall call, ToolOutcome outcome)
    {
        WithStream(null, s => ToolResult(s, call.Id, outcome.Output, outcome.IsError));
        if (call.Name is TapeTools.PlanUpdate || SubAgentTools.Handles(call.Name))
        {
            StateChanged?.Invoke();
        }
    }

    public void OnCompacted(TapeEntry anchor, int tokensBefore) =>
        WithStream(null, s => Custom(s, AgUiCustomEvents.Compacted, new { text = $"compacted ~{tokensBefore} tokens into anchor #{anchor.Id}" }));

    public void OnStepFinished(int step) => WithStream(null, s =>
    {
        CloseText(s);
        CloseReasoning(s);
        CloseStep(s);
    });

    // ---- the sub-agents (ISubAgentObserver) ----

    public void OnTurnStarted(SubAgentTurnStart start)
    {
        var turn = start.Turn;
        WithStream(turn.RunId, s =>
        {
            var where = start.Agent.Length > 0 ? start.Agent : $"{start.Provider} {start.Model}".Trim();
            Write(new SubagentStartedEvent
            {
                SubagentRunId = s.RunId,
                Name = $"{turn.Id} {turn.Name}",
                Description = start.Objective,
                ParentToolCallId = turn.ParentCallId,
                Metadata = JsonSerializer.SerializeToElement(new
                {
                    id = turn.Id,
                    name = turn.Name,
                    turn = turn.Turn,
                    agent = start.Agent.Length > 0 ? start.Agent : null,
                    provider = start.Provider.Length > 0 ? start.Provider : null,
                    model = start.Model.Length > 0 ? start.Model : null,
                    runsOn = where,
                    tools = start.Tools,
                }),
            });

            // The brief (or follow-up) exactly as the orchestrator sent it: the sub-agent's whole starting context.
            var messageId = NewId("brief");
            Write(new TextMessageStartEvent { SubagentRunId = s.RunId, MessageId = messageId, Role = AGUIRoles.User, Name = "orchestrator" });
            Write(new TextMessageContentEvent { SubagentRunId = s.RunId, MessageId = messageId, Delta = start.Message });
            Write(new TextMessageEndEvent { SubagentRunId = s.RunId, MessageId = messageId });
        });
        StateChanged?.Invoke();
    }

    public void OnActivity(SubAgentTurn turn, SubAgentActivity activity) => WithStream(turn.RunId, s =>
    {
        var callId = activity.ToolCallId is { Length: > 0 } id ? $"{s.RunId}:{id}" : null;
        switch (activity.Type)
        {
            case SubAgentActivityTypes.Step:
                StartStep(s, activity.Step ?? s.Step + 1);
                break;
            case SubAgentActivityTypes.Text:
                Text(s, activity.Text);
                break;
            case SubAgentActivityTypes.Reasoning:
                Reasoning(s, activity.Text);
                break;
            case SubAgentActivityTypes.ToolCall:
                // Claude Code reports tool names only: give each its own id, and it stays without a result.
                ToolCall(s, callId ?? NewId($"{s.RunId}:tool"), activity.ToolName ?? "tool", activity.Text.Length > 0 ? activity.Text : "{}");
                break;
            case SubAgentActivityTypes.ToolOutput when callId is not null:
                ToolOutput(s, callId, activity.Text);
                break;
            case SubAgentActivityTypes.ToolResult when callId is not null:
                ToolResult(s, callId, activity.Text, activity.IsError);
                break;
            case SubAgentActivityTypes.Compacted:
                Custom(s, AgUiCustomEvents.Compacted, new { text = activity.Text });
                break;
            case SubAgentActivityTypes.Note:
                Custom(s, AgUiCustomEvents.Note, new { text = activity.Text });
                break;

            // The reply's own chunks (an external agent's artifact) are the same text SUBAGENT_FINISHED carries.
            default:
                break;
        }
    });

    public void OnTurnFinished(SubAgentTurn turn, SubAgentReply reply)
    {
        lock (_lock)
        {
            if (_streams.Remove(turn.RunId, out var s))
            {
                CloseAll(s);
                var result = JsonSerializer.SerializeToElement(new { status = reply.Status, output = reply.Output, truncated = reply.Truncated });
                if (reply.Status == SubAgentStatuses.Error)
                {
                    Write(new SubagentErrorEvent { SubagentRunId = s.RunId, Message = reply.Output, Code = reply.Status, Metadata = result });
                }
                else
                {
                    Write(new SubagentFinishedEvent { SubagentRunId = s.RunId, Result = result, Outcome = new SubagentFinishedSuccessOutcome() });
                }
            }
        }

        StateChanged?.Invoke();
    }

    public void OnClosed(string id, string why)
    {
        Emit(new CustomEvent { Name = AgUiCustomEvents.SubAgentClosed, Value = JsonSerializer.SerializeToElement(new { id, why }) });
        StateChanged?.Invoke();
    }

    // ---- streams ----

    private void WithStream(string? runId, Action<Stream> action)
    {
        lock (_lock)
        {
            if (_sink is null)
            {
                return;
            }

            var key = runId ?? "";
            if (!_streams.TryGetValue(key, out var stream))
            {
                _streams[key] = stream = new Stream(runId);
            }

            action(stream);
        }
    }

    private void StartStep(Stream s, int step)
    {
        CloseText(s);
        CloseReasoning(s);
        CloseStep(s);
        s.Step = step;
        s.StepOpen = true;
        Write(new StepStartedEvent { SubagentRunId = s.RunId, StepName = $"step {step}" });
    }

    private void CloseStep(Stream s)
    {
        if (s.StepOpen)
        {
            s.StepOpen = false;
            Write(new StepFinishedEvent { SubagentRunId = s.RunId, StepName = $"step {s.Step}" });
        }
    }

    private void Text(Stream s, string delta)
    {
        if (delta.Length == 0)
        {
            return;
        }

        CloseReasoning(s);
        if (s.TextId is null)
        {
            s.TextId = NewId("msg");
            Write(new TextMessageStartEvent { SubagentRunId = s.RunId, MessageId = s.TextId, Role = AGUIRoles.Assistant });
        }

        Write(new TextMessageContentEvent { SubagentRunId = s.RunId, MessageId = s.TextId, Delta = delta });
    }

    private void CloseText(Stream s)
    {
        if (s.TextId is { } id)
        {
            s.TextId = null;
            s.LastMessageId = id;
            Write(new TextMessageEndEvent { SubagentRunId = s.RunId, MessageId = id });
        }
    }

    private void Reasoning(Stream s, string delta)
    {
        if (delta.Length == 0)
        {
            return;
        }

        CloseText(s);
        if (s.ReasoningId is null)
        {
            s.ReasoningId = NewId("reasoning");
            Write(new ReasoningStartEvent { SubagentRunId = s.RunId, MessageId = s.ReasoningId });
            Write(new ReasoningMessageStartEvent { SubagentRunId = s.RunId, MessageId = s.ReasoningId, Role = AGUIRoles.Reasoning });
        }

        Write(new ReasoningMessageContentEvent { SubagentRunId = s.RunId, MessageId = s.ReasoningId, Delta = delta });
    }

    private void CloseReasoning(Stream s)
    {
        if (s.ReasoningId is { } id)
        {
            s.ReasoningId = null;
            Write(new ReasoningMessageEndEvent { SubagentRunId = s.RunId, MessageId = id });
            Write(new ReasoningEndEvent { SubagentRunId = s.RunId, MessageId = id });
        }
    }

    private void ToolCall(Stream s, string callId, string name, string arguments)
    {
        CloseText(s);
        CloseReasoning(s);
        Write(new ToolCallStartEvent { SubagentRunId = s.RunId, ToolCallId = callId, ToolCallName = name, ParentMessageId = s.LastMessageId });
        Write(new ToolCallArgsEvent { SubagentRunId = s.RunId, ToolCallId = callId, Delta = arguments });
        Write(new ToolCallEndEvent { SubagentRunId = s.RunId, ToolCallId = callId });
    }

    private void ToolOutput(Stream s, string callId, string text) =>
        Custom(s, AgUiCustomEvents.ToolOutput, new { toolCallId = callId, text });

    private void ToolResult(Stream s, string callId, string output, bool isError)
    {
        Write(new ToolCallResultEvent
        {
            SubagentRunId = s.RunId,
            MessageId = NewId("result"),
            ToolCallId = callId,
            Content = new AGUIContent(output),
            Role = AGUIRoles.Tool,
        });
        if (isError)
        {
            Custom(s, AgUiCustomEvents.ToolError, new { toolCallId = callId });
        }
    }

    private void Custom(Stream s, string name, object value) =>
        Write(new CustomEvent { SubagentRunId = s.RunId, Name = name, Value = JsonSerializer.SerializeToElement(value) });

    private void CloseAll(Stream s)
    {
        CloseText(s);
        CloseReasoning(s);
        CloseStep(s);
    }

    /// <summary>Writes under the lock (every caller holds it).</summary>
    private void Write(BaseEvent e) => _sink?.TryWrite(e);

    private static string NewId(string prefix) => $"{prefix}_{Guid.NewGuid():N}";

    /// <summary>What one stream (the parent, or one sub-agent turn) has open.</summary>
    private sealed class Stream(string? runId)
    {
        public string? RunId { get; } = runId;

        public int Step { get; set; }

        public bool StepOpen { get; set; }

        public string? TextId { get; set; }

        public string? ReasoningId { get; set; }

        public string? LastMessageId { get; set; }
    }
}
