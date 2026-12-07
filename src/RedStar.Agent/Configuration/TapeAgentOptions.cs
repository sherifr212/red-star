namespace RedStar.Agent.Configuration;

/// <summary>
/// Tape-agent runtime settings, bound from the top-level <c>TapeAgent</c> config section
/// (<c>TapeAgent__*</c> env vars). Provider connection settings are <em>not</em> here: they reuse
/// the <c>RedStar:Agents:{GoogleAI,LMStudio,OpenRouter,Kilo}</c> sections exactly as <c>redstar</c> (RedStar.Cli) reads them.
/// </summary>
internal sealed class TapeAgentOptions
{
    public const string SectionName = "TapeAgent";

    /// <summary>
    /// The provider to use when <c>--agent</c> isn't passed: one of <c>GoogleAI</c>, <c>LMStudio</c>,
    /// <c>OpenRouter</c>, <c>Kilo</c> (case-insensitive). Empty means GoogleAI. <c>--agent</c> still wins over it.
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

    public string ResolveTapeDirectory() =>
        !string.IsNullOrWhiteSpace(TapeDirectory)
            ? Environment.ExpandEnvironmentVariables(TapeDirectory)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
                "RedStar", "tapes");
}