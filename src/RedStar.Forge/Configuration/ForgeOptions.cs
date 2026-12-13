namespace RedStar.Forge.Configuration;

/// <summary>The <c>Forge</c> configuration section (env vars <c>Forge__*</c>).</summary>
internal sealed class ForgeOptions
{
    public const string SectionName = "Forge";

    /// <summary>
    /// Provider used when <c>--agent</c> isn't passed: GoogleAI, LMStudio, OpenRouter or Kilo. Empty means GoogleAI.
    /// </summary>
    public string DefaultProvider { get; set; } = "";

    /// <summary>Workspace root used when <c>--workspace</c> isn't passed. Empty means the current directory.</summary>
    public string Workspace { get; set; } = "";

    /// <summary>
    /// Permission mode used when <c>--mode</c> isn't passed: ReadOnly, Ask (default), AcceptEdits or Auto.
    /// </summary>
    public string PermissionMode { get; set; } = "Ask";

    /// <summary>Model calls per user turn before the run stops without an answer.</summary>
    public int MaxStepsPerRun { get; set; } = 40;

    /// <summary>Default <c>run_command</c> timeout. The model may ask for a different one per call (1..3600).</summary>
    public int CommandTimeoutSeconds { get; set; } = 120;

    /// <summary>Cap on any single tool result, in characters (head and tail are kept).</summary>
    public int MaxToolOutputChars { get; set; } = 16_000;

    /// <summary>Default <c>read_file</c> window, in lines.</summary>
    public int MaxReadLines { get; set; } = 400;

    /// <summary>Shell executable for <c>run_command</c>. Empty: cmd.exe on Windows, else /bin/bash (or /bin/sh).</summary>
    public string Shell { get; set; } = "";

    /// <summary>Write the JSONL session journal.</summary>
    public bool Journal { get; set; } = true;

    /// <summary>Where journals go. Empty means <c>%LOCALAPPDATA%/RedStar/forge/journal</c>.</summary>
    public string JournalDirectory { get; set; } = "";

    /// <summary>Extra instructions appended to the harness's own.</summary>
    public string SystemPrompt { get; set; } = "";

    public bool ShowReasoning { get; set; } = true;

    public string ResolveJournalDirectory() => string.IsNullOrWhiteSpace(JournalDirectory)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RedStar", "forge", "journal")
        : Path.GetFullPath(JournalDirectory);
}