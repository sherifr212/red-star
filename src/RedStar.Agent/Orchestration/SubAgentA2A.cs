using System.Text.Json;

using A2A;

using Microsoft.Agents.AI;

namespace RedStar.Agent.Orchestration;

/// <summary>The outcome of one sub-agent turn, as reported to the orchestrator model.</summary>
internal static class SubAgentStatuses
{
    /// <summary>The turn produced the contracted reply.</summary>
    public const string Ok = "ok";

    /// <summary>The turn ran out of steps; the reply is a best-effort partial one.</summary>
    public const string StepLimit = "step_limit";

    /// <summary>The turn failed; the reply says why.</summary>
    public const string Error = "error";

    /// <summary>An external agent asked for more input (A2A <c>input-required</c>); the reply is its question.</summary>
    public const string InputRequired = "input_required";

    /// <summary>
    /// The known status <paramref name="status"/> names (case-insensitively), or <paramref name="fallback"/>.
    /// </summary>
    /// <remarks>
    /// A status from an agent's metadata is the agent's own text. Only the four known values ever reach the
    /// orchestrator model: an unknown one could carry markup into the reply's tag (forging another sub-agent's
    /// result) or slip past the checks that compare against these constants.
    /// </remarks>
    public static string Normalize(string? status, string fallback = Ok) =>
        status?.Trim().ToLowerInvariant() switch
        {
            Ok => Ok,
            StepLimit => StepLimit,
            Error => Error,
            InputRequired => InputRequired,
            _ => fallback,
        };
}

/// <summary>
/// How RedStar uses the <see href="https://a2a-protocol.org/">A2A (Agent2Agent) protocol</see> between an
/// orchestrator and its sub-agents. Every sub-agent -- a local <c>worker</c> process or an external agent -- is an A2A
/// server, and the orchestrator talks to all of them through Microsoft Agent Framework's <c>A2AAgent</c> client.
/// </summary>
/// <remarks>
/// <para>A turn is one streamed <c>message/stream</c> request carrying the rendered brief or follow-up as text. A
/// RedStar worker answers it with an A2A <em>task</em>: <c>working</c> status updates whose message is a one-line
/// progress note, then the reply as an artifact, then <c>completed</c> (or <c>failed</c>, with the reason as the
/// status message). The RedStar-specific extras ride in the final status update's metadata under
/// <see cref="StatusKey"/> and <see cref="TruncatedKey"/>; an agent that doesn't send them is simply <c>ok</c>.</para>
/// <para>Follow-ups reuse the A2A <c>contextId</c> (MAF's <see cref="AgentSession"/>), which is how a sub-agent
/// keeps its own working context between turns.</para>
/// </remarks>
internal static class SubAgentA2A
{
    /// <summary>Final-status metadata key for <see cref="SubAgentStatuses"/>.</summary>
    public const string StatusKey = "redstar.status";

    /// <summary>Final-status metadata key: <c>true</c> when the worker cut its reply to the size limit.</summary>
    public const string TruncatedKey = "redstar.truncated";

    /// <summary>
    /// Working-status metadata key carrying one <see cref="SubAgentActivity"/>: what the worker is doing right now
    /// (its streamed text, a tool call, a tool result, ...), for the orchestrator's observers, never its model.
    /// </summary>
    public const string EventKey = "redstar.event";

    /// <summary>
    /// The one line a worker writes to its stdout once its A2A endpoint is listening, followed by the endpoint's
    /// base URL. The worker binds an OS-chosen loopback port, so this is how the orchestrator learns it.
    /// </summary>
    public const string EndpointAnnouncement = "redstar-a2a-endpoint ";

    /// <summary>
    /// Environment variable carrying the bearer token a worker requires on every request. The orchestrator generates
    /// one per worker, so other local processes can't drive a sub-agent through its loopback port.
    /// </summary>
    public const string TokenEnvironmentVariable = "REDSTAR_SUBAGENT_TOKEN";

    /// <summary>
    /// Environment variable carrying the workspace tools the orchestrator granted a worker when it spawned it, comma
    /// separated (empty: tape tools only). Set once at spawn, so a sub-agent's tools are fixed for its life.
    /// </summary>
    public const string ToolsEnvironmentVariable = "REDSTAR_SUBAGENT_TOOLS";

    /// <summary>An agent-role A2A message with one text part.</summary>
    public static Message AgentMessage(string text, string? contextId = null, string? taskId = null) => new()
    {
        Role = Role.Agent,
        MessageId = Guid.NewGuid().ToString("N"),
        ContextId = contextId,
        TaskId = taskId,
        Parts = [Part.FromText(text)],
    };

    /// <summary>The final status metadata a worker attaches to a turn.</summary>
    public static Dictionary<string, JsonElement> FinalMetadata(string status, bool truncated) => new()
    {
        [StatusKey] = JsonSerializer.SerializeToElement(status),
        [TruncatedKey] = JsonSerializer.SerializeToElement(truncated),
    };
}

/// <summary>What one streamed update from a sub-agent means to the pool.</summary>
internal enum SubAgentUpdateKind
{
    /// <summary>Liveness, possibly with a progress note in <see cref="SubAgentUpdate.Text"/>. Never shown to the model.</summary>
    Progress,

    /// <summary>A piece of the reply (an artifact chunk).</summary>
    Content,

    /// <summary>The turn is over; <see cref="SubAgentUpdate.Text"/> is the reply only if no content came before.</summary>
    Final,
}

/// <summary>A classified streamed update.</summary>
internal readonly record struct SubAgentUpdate(
    SubAgentUpdateKind Kind, string Text, string Status = SubAgentStatuses.Ok, bool Truncated = false, SubAgentActivity? Activity = null)
{
    /// <summary>
    /// Classifies an update from MAF's <c>A2AAgent</c> by the A2A event behind it (its
    /// <see cref="AgentResponseUpdate.RawRepresentation"/>). Task-based agents (RedStar workers) stream status and
    /// artifact events; message-based agents, such as agents hosted with MAF's default A2A bridge, answer with one
    /// <see cref="Message"/>, which is the whole reply.
    /// </summary>
    /// <remarks>
    /// A status event's text is read from the raw event: MAF leaves the status message out of the update's contents
    /// for submitted, working and completed tasks, which is exactly where progress notes travel.
    /// </remarks>
    public static SubAgentUpdate Classify(AgentResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        var text = update.Text ?? "";
        return update.RawRepresentation switch
        {
            // All three keys (status, truncated, event) are read from the raw event's Metadata dictionary so that
            // an MAF change to AdditionalProperties mapping breaks all three in the same way and the fix is in
            // one place. Previously ReadActivity used e.Metadata while ReadString/ReadBool used
            // update.AdditionalProperties -- an asymmetry that made upgrade-time debugging harder.
            TaskStatusUpdateEvent e => FromState(e.Status.State, StatusText(e.Status) ?? text, e.Metadata) with { Activity = ReadActivity(e.Metadata) },
            TaskArtifactUpdateEvent => new(SubAgentUpdateKind.Content, text),
            Message => new(SubAgentUpdateKind.Final, text),
            AgentTask t => FromState(t.Status.State, t.Status.State == TaskState.Completed ? text : StatusText(t.Status) ?? text, t.Metadata),
            _ => new(SubAgentUpdateKind.Content, text),
        };
    }

    private static SubAgentUpdate FromState(TaskState state, string text, Dictionary<string, JsonElement>? metadata) => state switch
    {
        TaskState.Submitted or TaskState.Working or TaskState.Unspecified => new(SubAgentUpdateKind.Progress, text),
        TaskState.Completed => new(
            SubAgentUpdateKind.Final, text, SubAgentStatuses.Normalize(ReadString(metadata, SubAgentA2A.StatusKey)), ReadBool(metadata, SubAgentA2A.TruncatedKey)),
        TaskState.InputRequired or TaskState.AuthRequired => new(
            SubAgentUpdateKind.Final, text.Length > 0 ? text : $"The agent needs more input ({state}).", SubAgentStatuses.InputRequired),
        _ => new(SubAgentUpdateKind.Final, text.Length > 0 ? text : $"The agent ended its task as {state}.", SubAgentStatuses.Error),
    };

    /// <summary>The activity a RedStar worker attached to a status update (<see cref="SubAgentA2A.EventKey"/>), if any.</summary>
    private static SubAgentActivity? ReadActivity(Dictionary<string, JsonElement>? metadata) =>
        metadata?.TryGetValue(SubAgentA2A.EventKey, out var value) == true ? SubAgentActivity.FromElement(value) : null;

    private static string? StatusText(A2A.TaskStatus status) =>
        status.Message?.Parts is { Count: > 0 } parts ? string.Concat(parts.Select(p => p.Text)) : null;

    private static string? ReadString(Dictionary<string, JsonElement>? metadata, string key) =>
        metadata?.TryGetValue(key, out var value) == true
            ? value switch
            {
                JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
                _ => null,
            }
            : null;

    private static bool ReadBool(Dictionary<string, JsonElement>? metadata, string key) =>
        metadata?.TryGetValue(key, out var value) == true
        && value switch
        {
            JsonElement { ValueKind: JsonValueKind.True } => true,
            _ => false,
        };
}