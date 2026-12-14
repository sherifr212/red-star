namespace RedStar.Agent.Configuration;

/// <summary>
/// The built-in Claude Code sub-agent (<c>TapeAgent:ClaudeCode</c>): when the <c>claude</c> CLI is found, the
/// orchestrator may delegate a work item to it by naming <see cref="Name"/> in the task's <c>agent</c> field. Claude
/// Code then does the work with its own tools in <see cref="WorkingDirectory"/> and replies like any sub-agent.
/// </summary>
/// <remarks>
/// <para>The CLI itself -- its path (<c>RedStar:Agents:ClaudeCode:CliPath</c>, default <c>claude</c> on PATH), how it
/// authenticates (<c>AuthMode</c>, <c>ApiKey</c>) and <c>Bare</c> -- comes from the same <c>RedStar:Agents:ClaudeCode</c>
/// section the <c>redstar</c> CLI uses. This section holds only what differs for a sub-agent.</para>
/// <para>There is no model setting: the orchestrator names the model in every task it gives Claude Code, as it
/// names provider and model for every local sub-agent.</para>
/// <para>Its tools default to read-only (<see cref="ReadOnlyTools"/>), because a sub-agent runs unattended: nobody
/// is there to approve an edit or a command. Widen <see cref="AllowedTools"/> (for example with <c>Edit</c>,
/// <c>Write</c>, <c>Bash</c>) only for a working directory where that is acceptable. MCP servers load only when
/// <see cref="AllowedTools"/> names an MCP tool (<c>mcp__...</c>); see <c>ClaudeCodeAgentConnector.IsMcpTool</c>.</para>
/// </remarks>
internal sealed class ClaudeCodeSubAgentOptions
{
    public const string DefaultName = "claude-code";

    /// <summary>The tools a Claude Code sub-agent may use when <see cref="AllowedTools"/> is empty.</summary>
    public static readonly IReadOnlyList<string> ReadOnlyTools = ["Read", "Grep", "Glob"];

    /// <summary>Offer the Claude Code sub-agent when the CLI is found. On by default; off never looks for the CLI.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The name a task's <c>agent</c> field uses. Must not clash with a <c>RemoteAgents</c> name.</summary>
    public string Name { get; set; } = DefaultName;

    /// <summary>What the orchestrator model is told it is good for; empty for a description built from the settings.</summary>
    public string Description { get; set; } = "";

    /// <summary>
    /// Claude Code tools the sub-agent may use without asking; empty for <see cref="ReadOnlyTools"/>. A list here
    /// replaces that default (configuration merges arrays by index, so the template leaves it empty).
    /// </summary>
    public List<string> AllowedTools { get; set; } = [];

    /// <summary>Claude Code's <c>--permission-mode</c>; empty for <c>RedStar:Agents:ClaudeCode:PermissionMode</c>.</summary>
    public string PermissionMode { get; set; } = "";

    /// <summary>Where Claude Code works; empty for the orchestrator's current directory.</summary>
    public string WorkingDirectory { get; set; } = "";

    /// <summary>Spending cap per turn (<c>--max-budget-usd</c>); null for <c>RedStar:Agents:ClaudeCode:MaxBudgetUsd</c>.</summary>
    public double? MaxBudgetUsd { get; set; }
}
