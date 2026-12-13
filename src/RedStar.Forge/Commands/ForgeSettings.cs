using System.ComponentModel;

using Spectre.Console.Cli;

namespace RedStar.Forge.Commands;

/// <summary>
/// Command-line options: the provider and model, plus the two per-invocation safety decisions (permission mode and
/// workspace). Endpoints, keys and limits come from configuration only. <c>--prompt</c> is input, not configuration.
/// </summary>
internal sealed class ForgeSettings : CommandSettings
{
    [CommandOption("--agent")]
    [Description("Model provider: \"GoogleAI\", \"LMStudio\", \"OpenRouter\" or \"Kilo\". Default: Forge:DefaultProvider, else GoogleAI.")]
    public string? Agent { get; set; }

    [CommandOption("-m|--model")]
    [Description("The provider's model id. Overrides RedStar:Agents:<Agent>:DefaultModel.")]
    public string? Model { get; set; }

    [CommandOption("--mode")]
    [Description("Permission mode: ReadOnly, Ask (default), AcceptEdits or Auto. Default: Forge:PermissionMode.")]
    public string? Mode { get; set; }

    [CommandOption("-C|--workspace")]
    [Description("Workspace root the agent works in. Default: Forge:Workspace, else the current directory.")]
    public string? Workspace { get; set; }

    [CommandOption("-p|--prompt")]
    [Description("Run one task with this prompt, print the report, and exit. Omit for an interactive session.")]
    public string? Prompt { get; set; }
}