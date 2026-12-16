using System.Text.Json;
using System.Text.Json.Serialization;

using RedStar.Agent.Tapes;

namespace RedStar.Agent.Orchestration;

/// <summary>The kinds of <see cref="SubAgentActivity"/>.</summary>
internal static class SubAgentActivityTypes
{
    /// <summary>A model step started (<see cref="SubAgentActivity.Step"/>).</summary>
    public const string Step = "step";

    /// <summary>A piece of the sub-agent's streamed text (narration or its reply as it is written).</summary>
    public const string Text = "text";

    /// <summary>A piece of the sub-agent's reasoning.</summary>
    public const string Reasoning = "reasoning";

    /// <summary>The sub-agent called a tool (name and an argument preview).</summary>
    public const string ToolCall = "tool_call";

    /// <summary>Output a running tool produced so far (shell lines).</summary>
    public const string ToolOutput = "tool_output";

    /// <summary>A tool returned (a result preview).</summary>
    public const string ToolResult = "tool_result";

    /// <summary>The sub-agent compacted its context into an anchor.</summary>
    public const string Compacted = "compacted";

    /// <summary>A free-text progress note (an external agent's status message).</summary>
    public const string Note = "note";

    /// <summary>A piece of the reply itself (an A2A artifact chunk).</summary>
    public const string Reply = "reply";
}

/// <summary>
/// One thing a sub-agent did while working, streamed to its orchestrator so the user can watch it. It goes to the
/// orchestrator's observers (the console, the run's UI) and <em>never</em> into the orchestrator model's context:
/// the model gets only the contracted reply.
/// </summary>
/// <remarks>
/// A RedStar worker sends each one as the <see cref="SubAgentA2A.EventKey"/> metadata of a <c>working</c> status
/// update. Tool arguments and results are previews (<see cref="PreviewChars"/>), not the whole thing: the full
/// values stay on the sub-agent's own tape.
/// </remarks>
internal sealed record SubAgentActivity(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("text")] string Text = "",
    [property: JsonPropertyName("tool_call_id")] string? ToolCallId = null,
    [property: JsonPropertyName("tool_name")] string? ToolName = null,
    [property: JsonPropertyName("is_error")] bool IsError = false,
    [property: JsonPropertyName("step")] int? Step = null)
{
    /// <summary>The most characters of a tool's arguments or result an activity carries.</summary>
    public const int PreviewChars = 2000;

    public JsonElement ToElement() => JsonSerializer.SerializeToElement(this, TapeJson.Options);

    /// <summary>The activity in <paramref name="element"/>, or null when it isn't one.</summary>
    public static SubAgentActivity? FromElement(JsonElement element)
    {
        try
        {
            return element.ValueKind == JsonValueKind.Object && element.Deserialize<SubAgentActivity>(TapeJson.Options) is { Type.Length: > 0 } activity
                ? activity
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary><paramref name="text"/> cut to <see cref="PreviewChars"/>.</summary>
    public static string Preview(string text) =>
        text.Length <= PreviewChars ? text : SubAgentBrief.Truncate(text, PreviewChars) + $"… [{text.Length - PreviewChars} more chars]";
}

/// <summary>One turn of one sub-agent, as the observers see it.</summary>
/// <param name="Id">The sub-agent's id (<c>sa1</c>).</param>
/// <param name="Name">The task's name.</param>
/// <param name="Turn">1 for the delegated task, then one more per follow-up.</param>
/// <param name="ParentCallId">The orchestrator's <c>subagent_delegate</c> or <c>subagent_follow_up</c> call that started this turn.</param>
internal sealed record SubAgentTurn(string Id, string Name, int Turn, string? ParentCallId)
{
    /// <summary>A stable id for this turn (<c>sa1.t2</c>).</summary>
    public string RunId => $"{Id}.t{Turn}";
}

/// <summary>What a sub-agent turn starts with: where it runs and the message the orchestrator sent.</summary>
/// <param name="Agent">An external agent's name; empty for a local sub-agent.</param>
/// <param name="Message">The rendered brief or follow-up, exactly as sent.</param>
internal sealed record SubAgentTurnStart(
    SubAgentTurn Turn, string Agent, string Provider, string Model, IReadOnlyList<string> Tools, string Objective, string Message);

/// <summary>
/// Watches the orchestrator's sub-agents: every turn's start, everything it streams, and its end. Called from the
/// sub-agents' own tasks, so concurrently when sub-agents work in parallel; implementations must be thread-safe.
/// Every method has a no-op default.
/// </summary>
internal interface ISubAgentObserver
{
    void OnTurnStarted(SubAgentTurnStart start)
    {
    }

    void OnActivity(SubAgentTurn turn, SubAgentActivity activity)
    {
    }

    void OnTurnFinished(SubAgentTurn turn, SubAgentReply reply)
    {
    }

    /// <summary>A sub-agent was shut down (closed, evicted, or the pool disposed).</summary>
    void OnClosed(string id, string why)
    {
    }
}

/// <summary>Several observers as one (the console and the UI, say).</summary>
internal sealed class CompositeSubAgentObserver(params ISubAgentObserver?[] observers) : ISubAgentObserver
{
    private readonly ISubAgentObserver[] _observers = [.. observers.OfType<ISubAgentObserver>()];

    public void OnTurnStarted(SubAgentTurnStart start)
    {
        foreach (var observer in _observers)
        {
            observer.OnTurnStarted(start);
        }
    }

    public void OnActivity(SubAgentTurn turn, SubAgentActivity activity)
    {
        foreach (var observer in _observers)
        {
            observer.OnActivity(turn, activity);
        }
    }

    public void OnTurnFinished(SubAgentTurn turn, SubAgentReply reply)
    {
        foreach (var observer in _observers)
        {
            observer.OnTurnFinished(turn, reply);
        }
    }

    public void OnClosed(string id, string why)
    {
        foreach (var observer in _observers)
        {
            observer.OnClosed(id, why);
        }
    }
}
