using System.Text;
using System.Text.Json;

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

using RedStar.Agent.Configuration;
using RedStar.Agent.Context;
using RedStar.Agent.Tapes;
using RedStar.Agent.Tools;

namespace RedStar.Agent.Runtime;

/// <summary>The outcome of one user turn.</summary>
internal sealed record RunResult(string FinalText, int Steps, bool HitStepLimit);

/// <summary>
/// The agent loop. The tape is the only state: the runner keeps no message list of its own, and rebuilds the
/// context view from the tape before every model call. One run (one user turn):
/// <list type="number">
/// <item>Repair any tool call a previous run left without a result, then append the user's message.</item>
/// <item>Assemble the view from the latest anchor (<see cref="ViewAssembler"/>); if it exceeds the budget,
/// compact (summarize → <c>auto_handoff/context_budget</c> anchor) and reassemble.</item>
/// <item>Call the model with the view and the tape tools as declarations. Append what it produced: an assistant
/// message, or a tool_call entry.</item>
/// <item>For tool calls: run each tool (a handoff appends its anchor here), append one tool_result entry, and go
/// back to step 2. Without tool calls the run is finished.</item>
/// </list>
/// </summary>
internal sealed class TapeAgentRunner
{
    public const string AutoHandoffAnchor = "auto_handoff/context_budget";

    private readonly AIAgent _agent;
    private readonly TapeSession _session;
    private readonly TapeTools _tools;
    private readonly TapeAgentOptions _options;

    public TapeAgentRunner(AIAgent agent, TapeSession session, TapeTools tools, TapeAgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(options);
        _agent = agent;
        _session = session;
        _tools = tools;
        _options = options;
    }

    public async Task<RunResult> RunAsync(string userText, IRunObserver? observer = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userText);
        observer ??= NullRunObserver.Instance;

        var tape = _session.Current;
        var runMeta = new Dictionary<string, object?> { ["run_id"] = Guid.NewGuid().ToString("N") };

        await tape.EnsureSessionStartAsync(cancellationToken).ConfigureAwait(false);
        await tape.RepairInterruptedToolCallsAsync(cancellationToken).ConfigureAwait(false);
        await tape.AppendMessageAsync("user", userText, TapeOrigins.User, meta: runMeta, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var maxSteps = Math.Max(1, _options.MaxStepsPerRun);
        for (var step = 1; step <= maxSteps; step++)
        {
            var view = await AssembleWithBudgetAsync(tape, observer, cancellationToken).ConfigureAwait(false);
            observer.OnStepStarted(step, view);

            var response = await CallModelAsync(tape, view, runMeta, observer, cancellationToken).ConfigureAwait(false);
            observer.OnStepFinished(step);

            if (response.Calls.Count == 0)
            {
                await tape.AppendMessageAsync(
                    "assistant", response.Text, TapeOrigins.Agent, response.Reasoning, runMeta, cancellationToken).ConfigureAwait(false);
                return new RunResult(response.Text, step, HitStepLimit: false);
            }

            await tape.AppendToolCallAsync(response.Calls, response.Text, response.Reasoning, runMeta, cancellationToken)
                .ConfigureAwait(false);

            var results = new List<RecordedToolResult>(response.Calls.Count);
            foreach (var call in response.Calls)
            {
                observer.OnToolCall(call);
                var current = call;
                var outcome = await _tools.InvokeAsync(
                        call.Name, ToDictionary(call.Arguments), cancellationToken,
                        new ToolInvocation(call.Id, text => observer.OnToolProgress(current, text)))
                    .ConfigureAwait(false);
                observer.OnToolResult(call, outcome);
                results.Add(new RecordedToolResult(call.Id, call.Name, outcome.Output, outcome.IsError));
            }

            await tape.AppendToolResultAsync(results, runMeta, cancellationToken).ConfigureAwait(false);
        }

        await tape.AppendErrorAsync($"Run stopped after {maxSteps} steps without a final answer.", "max_steps_reached", cancellationToken)
            .ConfigureAwait(false);
        return new RunResult("", maxSteps, HitStepLimit: true);
    }

    /// <summary>
    /// The "compact" strategy: when the default view outgrows <see cref="TapeAgentOptions.ContextBudgetTokens"/>,
    /// summarize it into an anchor's state (citing the summarized entries as <c>source_ids</c>) so the default read
    /// set shrinks. Nothing is deleted -- the summarized entries stay on the tape for tape_search/tape_read.
    /// </summary>
    public async Task<TapeEntry> CompactAsync(Tape tape, TapeView view, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tape);
        ArgumentNullException.ThrowIfNull(view);

        var prompt = new StringBuilder()
            .AppendLine("Compact the working context below into a handoff for the next stretch of this same task.")
            .AppendLine("Reply with ONLY a JSON object: {\"summary\": string, \"next_steps\": [string]}.")
            .AppendLine("The summary must keep the user's current request, decisions made, facts established and work in progress,")
            .AppendLine("citing tape entry ids like #12 where details live. Do not invent anything.")
            .AppendLine();

        if (view.Anchor?.GetAnchorState() is { } inherited)
        {
            prompt.Append("Previously inherited state (phase ").Append(inherited.Phase).Append("): ").AppendLine(inherited.Summary).AppendLine();
        }

        prompt.AppendLine("--- tape entries ---").Append(ViewAssembler.ToTranscript(view.Entries));

        var text = new StringBuilder();
        await foreach (var update in _agent.RunStreamingAsync(
                           [new ChatMessage(ChatRole.User, prompt.ToString())], session: null, options: null, cancellationToken)
                           .ConfigureAwait(false))
        {
            foreach (var content in update.Contents)
            {
                if (content is TextContent { Text: { Length: > 0 } chunk } && content is not TextReasoningContent)
                {
                    text.Append(chunk);
                }
            }
        }

        var (summary, nextSteps) = ParseCompaction(text.ToString());
        var state = new AnchorState
        {
            Phase = view.Phase,
            Summary = summary,
            NextSteps = nextSteps,
            SourceIds = [.. view.Entries.Select(e => e.Id)],
            Owner = TapeOrigins.Runtime,
        };

        return await tape.HandoffAsync(AutoHandoffAnchor, state, cancellationToken).ConfigureAwait(false);
    }

    internal static (string Summary, IReadOnlyList<string> NextSteps) ParseCompaction(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                using var doc = JsonDocument.Parse(text[start..(end + 1)]);
                var root = doc.RootElement;
                var summary = TapeJson.GetString(root, "summary");
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    IReadOnlyList<string> steps = root.TryGetProperty("next_steps", out var s) && s.ValueKind == JsonValueKind.Array
                        ? [.. s.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)]
                        : [];
                    return (summary, steps);
                }
            }
            catch (JsonException)
            {
                // Fall through: keep the model's raw text as the summary rather than losing it.
            }
        }

        return (string.IsNullOrWhiteSpace(text) ? "(compaction produced no summary)" : text.Trim(), []);
    }

    private async Task<TapeView> AssembleWithBudgetAsync(Tape tape, IRunObserver observer, CancellationToken cancellationToken)
    {
        var view = ViewAssembler.Assemble(await tape.ReadAsync(cancellationToken).ConfigureAwait(false));
        if (!_options.AutoHandoff || _options.ContextBudgetTokens <= 0 || view.EstimatedTokens <= _options.ContextBudgetTokens
            || view.Entries.Count < 4)
        {
            return view;
        }

        var anchor = await CompactAsync(tape, view, cancellationToken).ConfigureAwait(false);
        observer.OnCompacted(anchor, view.EstimatedTokens);
        return ViewAssembler.Assemble(await tape.ReadAsync(cancellationToken).ConfigureAwait(false));
    }

    private async Task<ModelResponse> CallModelAsync(
        Tape tape, TapeView view, IReadOnlyDictionary<string, object?> runMeta, IRunObserver observer,
        CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new List<RecordedToolCall>();
        var seenCallIds = new HashSet<string>(StringComparer.Ordinal);

        var runOptions = new ChatClientAgentRunOptions(new ChatOptions { Tools = [.. _tools.Declarations] });

        try
        {
            await foreach (var update in _agent.RunStreamingAsync(view.Messages, session: null, runOptions, cancellationToken)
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
                            if (seenCallIds.Add(id))
                            {
                                calls.Add(new RecordedToolCall(id, call.Name, TapeJson.ToElement(call.Arguments ?? new Dictionary<string, object?>())));
                            }

                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Keep what was already said as a fact, flagged as interrupted; tool calls weren't recorded yet, so
            // nothing is left dangling.
            if (text.Length > 0)
            {
                var meta = new Dictionary<string, object?>(runMeta) { ["interrupted"] = true };
                await tape.AppendMessageAsync("assistant", text.ToString(), TapeOrigins.Agent, reasoning.ToString(), meta, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception ex)
        {
            await tape.AppendErrorAsync(ex.Message, "model_call_failed", CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return new ModelResponse(text.ToString(), reasoning.ToString(), calls);
    }

    private static Dictionary<string, object?> ToDictionary(JsonElement arguments)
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

    private sealed record ModelResponse(string Text, string Reasoning, IReadOnlyList<RecordedToolCall> Calls);
}