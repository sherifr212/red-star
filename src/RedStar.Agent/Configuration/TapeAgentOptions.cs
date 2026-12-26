namespace RedStar.Agent.Configuration;

/// <summary>
/// Tape-agent runtime settings, bound from the top-level <c>TapeAgent</c> config section
/// (<c>TapeAgent__*</c> env vars). Provider connection settings are <em>not</em> here: they reuse
/// the <c>RedStar:Agents:{GoogleAI,LMStudio,OpenRouter,Kilo,IBMBob,ClaudeCode}</c> sections exactly as <c>redstar</c> (RedStar.Cli) reads them.
/// </summary>
internal sealed class TapeAgentOptions
{
    public const string SectionName = "TapeAgent";

    /// <summary>
    /// The provider to use when <c>--agent</c> isn't passed: one of <c>GoogleAI</c>, <c>LMStudio</c>,
    /// <c>OpenRouter</c>, <c>Kilo</c>, <c>IBMBob</c>, <c>ClaudeCode</c> (case-insensitive). Empty means ClaudeCode. <c>--agent</c> still wins over it.
    /// </summary>
    public string DefaultProvider { get; set; } = "";

    /// <summary>
    /// Folder holding one <c>&lt;session&gt;.jsonl</c> tape per session. Empty means
    /// <c>%LOCALAPPDATA%/RedStar/tapes</c> (<c>~/.local/share/RedStar/tapes</c> elsewhere).
    /// </summary>
    public string TapeDirectory { get; set; } = "";

    /// <summary>Session (= tape) name. Each session is its own isolated tape.</summary>
    public string Session { get; set; } = "default";

    /// <summary>Most model calls (steps) one user turn may take before the run is stopped.</summary>
    public int MaxStepsPerRun { get; set; } = 24;

    /// <summary>
    /// Estimated-token size of the assembled view above which the runtime compacts automatically
    /// (see <see cref="AutoHandoff"/>). Estimated as ~4 characters per token.
    /// </summary>
    public int ContextBudgetTokens { get; set; } = 32_000;

    /// <summary>
    /// When the view exceeds <see cref="ContextBudgetTokens"/>, summarize it and write an
    /// <c>auto_handoff/context_budget</c> anchor (the "compact" strategy: shrink the default read set, never
    /// delete history). Off means the view is sent as-is and the model must hand off on its own.
    /// </summary>
    public bool AutoHandoff { get; set; } = true;

    /// <summary>
    /// Sessions are isolated by default. True adds the <c>session_query</c> tool, letting the model explicitly
    /// search another session's tape (read-only).
    /// </summary>
    public bool AllowCrossSessionQuery { get; set; }

    /// <summary>Extra instructions appended to the built-in tape-agent system prompt.</summary>
    public string SystemPrompt { get; set; } = "";

    /// <summary>Print the model's reasoning trace while it streams (it is recorded on the tape either way).</summary>
    public bool ShowReasoning { get; set; } = true;

    /// <summary>Keep the tape in memory only: nothing is written to <see cref="TapeDirectory"/>.</summary>
    public bool Ephemeral { get; set; }

    /// <summary>
    /// Orchestrator mode (the default): the agent plans the user's request and delegates the work to sub-agents,
    /// each a <c>redstar-agent worker</c> child process with its own tape, instead of doing it itself. False runs the
    /// single, solo agent.
    /// </summary>
    public bool Orchestrate { get; set; } = true;

    /// <summary>
    /// Most sub-agents alive (working, or idle awaiting a follow-up) at once. When a new stage needs room, idle ones are
    /// closed least recently used first; only working ones can make a delegation fail on this limit.
    /// </summary>
    /// <remarks>
    /// External agents (<see cref="RemoteAgents"/>) count too, although they start no local process: each holds an
    /// open A2A conversation, and while working it is a stream the orchestrator waits on and work billed somewhere.
    /// The limit bounds how much the orchestrator has in flight, not just how many children it runs.
    /// </remarks>
    public int MaxSubAgents { get; set; } = 4;

    /// <summary>
    /// Longest reply a sub-agent may hand back, in characters. The sub-agent is told the limit, asked once to
    /// condense a longer reply, and then cut to it, so delegation can't flood the orchestrator's context.
    /// </summary>
    public int SubAgentReplyMaxChars { get; set; } = 6000;

    /// <summary>
    /// Longest a working sub-agent may go without sending a progress note (one per step and tool call) or its reply
    /// before it is terminated and reported failed. An inactivity limit, not a total: a slow sub-agent that keeps
    /// making progress is never cut off, a stuck one is. The connect timeout (starting a worker or reading a remote
    /// agent's card) is derived from this value at startup by <c>AgentCommand.SubAgentOptions</c> and always includes
    /// at least the launcher's 90-second startup window plus 30 seconds, so a worker that lists models before
    /// it starts listening is never prematurely timed out.
    /// </summary>
    public int SubAgentIdleTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// External A2A agents the orchestrator may delegate to, by name, besides its own local sub-agents. Sub-agents talk
    /// A2A whether local or external, so any A2A-compliant agent can take a work item.
    /// </summary>
    public List<RemoteAgentOptions> RemoteAgents { get; set; } = [];

    /// <summary>The built-in Claude Code sub-agent, offered when the <c>claude</c> CLI is found.</summary>
    public ClaudeCodeSubAgentOptions ClaudeCode { get; set; } = new();

    /// <summary>The workspace tools (files and shell in the run's working directory).</summary>
    public WorkspaceToolOptions Tools { get; set; } = new();

    /// <summary>The per-run web UI of <c>redstar-agent ui</c>.</summary>
    public AgentUiOptions Ui { get; set; } = new();

    /// <summary>Attending a meeting (<c>redstar-agent meeting</c>).</summary>
    public MeetingOptions Meetings { get; set; } = new();

    public string ResolveTapeDirectory() =>
        !string.IsNullOrWhiteSpace(TapeDirectory)
            ? Environment.ExpandEnvironmentVariables(TapeDirectory)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
                "RedStar", "tapes");
}