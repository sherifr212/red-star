namespace RedStar.Agent.Configuration;

/// <summary>
/// The workspace tools (<c>TapeAgent:Tools</c>): what the orchestrator may use and grant, and how commands run. The
/// workspace itself is not configurable: it is the directory <c>redstar-agent</c> runs in.
/// </summary>
internal sealed class WorkspaceToolOptions
{
    /// <summary>
    /// The workspace tools this run offers (<c>fs_list</c>, <c>fs_read</c>, <c>fs_search</c>, <c>fs_write</c>,
    /// <c>fs_edit</c>, <c>shell_run</c>); empty for all of them. The orchestrator (or a solo agent) may use every one,
    /// and grant any of them to a local sub-agent it spawns.
    /// </summary>
    /// <remarks>Configuration merges arrays by index, so the template leaves this empty.</remarks>
    public List<string> Available { get; set; } = [];

    /// <summary>The shell <c>shell_run</c> uses: <c>pwsh</c>, <c>powershell</c>, <c>cmd</c>, <c>bash</c> or <c>sh</c>; empty for pwsh (else Windows PowerShell) on Windows and bash elsewhere.</summary>
    public string Shell { get; set; } = "";

    /// <summary>The longest a <c>shell_run</c> command may run before it is killed; a call may ask for less, never more.</summary>
    public int ShellTimeoutSeconds { get; set; } = 120;

    /// <summary>The most characters of tool output recorded on the tape (and shown to the model) per call.</summary>
    public int MaxOutputChars { get; set; } = 12_000;

    /// <summary>
    /// Environment variables that hold provider keys outside the <c>RedStar__*</c> namespace (the providers'
    /// <c>ApiKeyEnvironmentVariable</c> settings, see <see cref="RedStar.Base.AgentsOptions.GetApiKeyEnvironmentVariables"/>),
    /// removed from <c>shell_run</c>'s environment. Filled by <see cref="AgentOptionsFactory"/>'s <c>Build</c> from
    /// the provider settings; <c>internal</c>, so configuration never binds it.
    /// </summary>
    internal List<string> HiddenEnvironmentVariables { get; set; } = [];

    /// <summary>
    /// The provider keys this run resolved (<see cref="RedStar.Base.AgentsOptions.GetResolvedApiKeys"/>): any
    /// variable whose value is one of them is removed from <c>shell_run</c>'s environment, whatever its name (a
    /// key copied from <c>KILO_PAT_KEY</c> into <c>RedStar__Agents__Kilo__ApiKey</c>, say). Secrets: only compared,
    /// never logged, printed or serialized; <c>internal</c>, so configuration never binds it.
    /// </summary>
    internal List<string> HiddenEnvironmentValues { get; set; } = [];
}

/// <summary>The per-run web UI (<c>TapeAgent:Ui</c>), served by <c>redstar-agent ui</c>.</summary>
internal sealed class AgentUiOptions
{
    /// <summary>The loopback port the run's UI listens on; 0 for a free one chosen at start.</summary>
    public int Port { get; set; }

    /// <summary>Open the UI in the default browser when the run starts.</summary>
    public bool OpenBrowser { get; set; } = true;
}
