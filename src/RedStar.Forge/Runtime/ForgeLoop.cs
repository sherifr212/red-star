using System.Text;
using System.Text.Json;

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

using RedStar.Forge.Journal;
using RedStar.Forge.Policy;
using RedStar.Forge.Tools;

namespace RedStar.Forge.Runtime;

/// <summary>The outcome of one user turn.</summary>
internal sealed record ForgeRunResult(string FinalText, int Steps, bool HitStepLimit);

/// <summary>
/// The harness loop. One run is one user turn:
/// <list type="number">
/// <item>Append the user's message to the conversation.</item>
/// <item>Call the model with the conversation and the toolbox's declarations (never executable functions), so
/// every tool call comes back to this loop.</item>
/// <item>No tool calls: the text is the answer and the run ends. Otherwise, for each call: look the tool up,
/// decide with <see cref="PermissionPolicy"/> (asking the <see cref="IApprovalGate"/> when needed), run it or
/// refuse it, and append its result. Then go back to step 2.</item>
/// </list>
/// </summary>
/// <remarks>
/// <para>Invariant: every <see cref="FunctionCallContent"/> in the conversation is followed by a
/// <see cref="FunctionResultContent"/> with the same call id, even when the turn is cancelled halfway through a
/// batch. Providers reject a history with an unanswered call, so the next turn would otherwise fail.</para>
/// <para>A refused call is not an exception: the model receives a result saying it was refused and why, and
/// can adapt. Every model call runs with <c>session: null</c>; this loop's message list is the only history.</para>
/// </remarks>
internal sealed class ForgeLoop
{
    private readonly AIAgent _agent;
    private readonly ForgeToolbox _toolbox;
    private readonly IApprovalGate _approvalGate;
    private readonly IForgeJournal _journal;
    private readonly int _maxSteps;
    private readonly List<ChatMessage> _conversation = [];
    private readonly HashSet<string> _sessionAllowedTools = new(StringComparer.Ordinal);

    public ForgeLoop(
        AIAgent agent, ForgeToolbox toolbox, PermissionMode mode, IApprovalGate approvalGate, IForgeJournal journal, int maxSteps)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(toolbox);
        ArgumentNullException.ThrowIfNull(approvalGate);
        ArgumentNullException.ThrowIfNull(journal);
        _agent = agent;
        _toolbox = toolbox;
        _approvalGate = approvalGate;
        _journal = journal;
        _maxSteps = Math.Max(1, maxSteps);
        Mode = mode;
    }

    /// <summary>The current permission mode. The REPL can change it between turns.</summary>
    public PermissionMode Mode { get; set; }

    public IReadOnlyList<ChatMessage> Conversation => _conversation;

    /// <summary>Tools the operator allowed for the rest of the session ("always" in the approval prompt).</summary>
    public IReadOnlyCollection<string> SessionAllowedTools => _sessionAllowedTools;

    /// <summary>Forgets the conversation and the session's "always allow" answers.</summary>
    public void Reset()
    {
        _conversation.Clear();
        _sessionAllowedTools.Clear();
    }

    public async Task<ForgeRunResult> RunAsync(string userText, IForgeObserver? observer = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userText);
        observer ??= NullForgeObserver.Instance;

        _conversation.Add(new ChatMessage(ChatRole.User, userText));
        await _journal.AppendAsync(JournalKinds.User, new Dictionary<string, object?> { ["text"] = userText }, cancellationToken)
            .ConfigureAwait(false);

        for (var step = 1; step <= _maxSteps; step++)
        {
            observer.OnStepStarted(step);
            var response = await CallModelAsync(observer, cancellationToken).ConfigureAwait(false);
            observer.OnStepFinished(step);

            var assistantContents = new List<AIContent>();
            if (response.Text.Length > 0)
            {
                assistantContents.Add(new TextContent(response.Text));
            }

            assistantContents.AddRange(response.Calls.Select(c => new FunctionCallContent(c.Id, c.Name, c.Arguments)));
            _conversation.Add(new ChatMessage(ChatRole.Assistant, assistantContents));
            await _journal.AppendAsync(JournalKinds.Assistant, new Dictionary<string, object?>
            {
                ["text"] = response.Text,
                ["reasoning"] = response.Reasoning.Length > 0 ? response.Reasoning : null,
                ["tool_calls"] = response.Calls.Count,
            }, cancellationToken).ConfigureAwait(false);

            if (response.Calls.Count == 0)
            {
                return new ForgeRunResult(response.Text, step, HitStepLimit: false);
            }

            await RunToolBatchAsync(response.Calls, observer, cancellationToken).ConfigureAwait(false);
        }

        await _journal.AppendAsync(JournalKinds.Error, new Dictionary<string, object?> { ["reason"] = "max_steps_reached" }, cancellationToken)
            .ConfigureAwait(false);
        return new ForgeRunResult("", _maxSteps, HitStepLimit: true);
    }

    private async Task RunToolBatchAsync(IReadOnlyList<ForgeToolCall> calls, IForgeObserver observer, CancellationToken cancellationToken)
    {
        var results = new List<AIContent>(calls.Count);
        try
        {
            foreach (var call in calls)
            {
                var outcome = await DispatchAsync(call, observer, cancellationToken).ConfigureAwait(false);
                results.Add(new FunctionResultContent(call.Id, outcome.Output));
            }
        }
        finally
        {
            // Pair every call with a result even when cancelled mid-batch (see the class remarks).
            foreach (var call in calls.Skip(results.Count))
            {
                results.Add(new FunctionResultContent(call.Id, "error: cancelled by the user before this call ran or finished."));
            }

            _conversation.Add(new ChatMessage(ChatRole.Tool, results));
        }
    }

    private async Task<ToolOutcome> DispatchAsync(ForgeToolCall call, IForgeObserver observer, CancellationToken cancellationToken)
    {
        var tool = _toolbox.Find(call.Name);
        var args = new ToolArguments(call.Arguments);
        await _journal.AppendAsync(JournalKinds.ToolCall, new Dictionary<string, object?>
        {
            ["call_id"] = call.Id,
            ["name"] = call.Name,
            ["arguments"] = call.Arguments,
        }, cancellationToken).ConfigureAwait(false);

        if (tool is null)
        {
            var unknown = ToolOutcome.Error($"unknown tool '{call.Name}'. Available: {string.Join(", ", _toolbox.Tools.Select(t => t.Name))}.");
            await RecordResultAsync(call, unknown, cancellationToken).ConfigureAwait(false);
            observer.OnToolResult(call, unknown);
            return unknown;
        }

        var summary = SafeSummarize(tool, args);
        observer.OnToolCall(call, summary, tool.Risk);

        var (allowed, reason) = await DecideAsync(tool, summary, cancellationToken).ConfigureAwait(false);
        await _journal.AppendAsync(JournalKinds.ToolDecision, new Dictionary<string, object?>
        {
            ["call_id"] = call.Id,
            ["mode"] = Mode.ToString(),
            ["risk"] = tool.Risk.ToString(),
            ["allowed"] = allowed,
            ["reason"] = reason,
        }, cancellationToken).ConfigureAwait(false);

        if (!allowed)
        {
            observer.OnToolDenied(call, reason);
            var refused = ToolOutcome.Error($"refused by the permission policy: {reason}");
            await RecordResultAsync(call, refused, cancellationToken).ConfigureAwait(false);
            return refused;
        }

        ToolOutcome outcome;
        try
        {
            outcome = await tool.InvokeAsync(args, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException
                                       or JsonException or FormatException or NotSupportedException)
        {
            outcome = ToolOutcome.Error(ex.Message);
        }

        await RecordResultAsync(call, outcome, cancellationToken).ConfigureAwait(false);
        observer.OnToolResult(call, outcome);
        return outcome;
    }

    private async Task<(bool Allowed, string Reason)> DecideAsync(IForgeTool tool, string summary, CancellationToken cancellationToken)
    {
        switch (PermissionPolicy.Decide(Mode, tool.Risk))
        {
            case PermissionDecision.Allow:
                return (true, $"{Mode} mode allows {tool.Risk} tools");
            case PermissionDecision.Deny:
                return (false, $"{Mode} mode does not allow {tool.Risk} tools such as {tool.Name}");
        }

        if (_sessionAllowedTools.Contains(tool.Name))
        {
            return (true, $"{tool.Name} was allowed for this session");
        }

        var answer = await _approvalGate.RequestAsync(new ApprovalRequest(tool.Name, tool.Risk, summary), cancellationToken).ConfigureAwait(false);
        switch (answer)
        {
            case ApprovalAnswer.AllowToolForSession:
                _sessionAllowedTools.Add(tool.Name);
                return (true, "approved by the user for the rest of the session");
            case ApprovalAnswer.Allow:
                return (true, "approved by the user");
            default:
                return (false, "the user declined this call");
        }
    }

    private Task RecordResultAsync(ForgeToolCall call, ToolOutcome outcome, CancellationToken cancellationToken) =>
        _journal.AppendAsync(JournalKinds.ToolResult, new Dictionary<string, object?>
        {
            ["call_id"] = call.Id,
            ["name"] = call.Name,
            ["is_error"] = outcome.IsError,
            ["output"] = outcome.Output,
        }, cancellationToken);

    private static string SafeSummarize(IForgeTool tool, ToolArguments args)
    {
        try
        {
            return tool.Summarize(args);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException)
        {
            return tool.Name;
        }
    }

    private async Task<ModelResponse> CallModelAsync(IForgeObserver observer, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new List<ForgeToolCall>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var runOptions = new ChatClientAgentRunOptions(new ChatOptions { Tools = [.. _toolbox.Declarations] });

        try
        {
            await foreach (var update in _agent.RunStreamingAsync(_conversation, session: null, runOptions, cancellationToken)
                               .ConfigureAwait(false))
            {
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextReasoningContent { Text: { Length: > 0 } thought }:
                            reasoning.Append(thought);
                            observer.OnReasoningDelta(thought);
                            break;
                        case TextContent { Text: { Length: > 0 } chunk }:
                            text.Append(chunk);
                            observer.OnTextDelta(chunk);
                            break;
                        case FunctionCallContent call:
                            var id = string.IsNullOrEmpty(call.CallId) ? "call_" + Guid.NewGuid().ToString("N")[..12] : call.CallId;
                            if (seen.Add(id))
                            {
                                calls.Add(new ForgeToolCall(id, call.Name,
                                    call.Arguments is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(call.Arguments)));
                            }

                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Keep what the model already said, so the next turn has the context; no calls were recorded yet.
            if (text.Length > 0)
            {
                _conversation.Add(new ChatMessage(ChatRole.Assistant, text.ToString()));
            }

            throw;
        }
        catch (Exception ex)
        {
            await _journal.AppendAsync(JournalKinds.Error, new Dictionary<string, object?>
            {
                ["reason"] = "model_call_failed",
                ["message"] = ex.Message,
            }, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return new ModelResponse(text.ToString(), reasoning.ToString(), calls);
    }

    private sealed record ModelResponse(string Text, string Reasoning, IReadOnlyList<ForgeToolCall> Calls);
}