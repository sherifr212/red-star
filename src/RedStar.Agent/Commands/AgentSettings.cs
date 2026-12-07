using System.ComponentModel;

using Spectre.Console.Cli;

namespace RedStar.Agent.Commands;

/// <summary>
/// Command-line options. Only the provider (<c>--agent</c>) and its model (<c>--model</c>) are configurable here;
/// every other setting -- endpoints, API keys, thinking/sampling, tape settings -- comes from configuration
/// (<c>appsettings*.json</c> / environment variables). <c>--prompt</c> is the turn's input, not configuration.
/// </summary>
internal sealed class AgentSettings : CommandSettings
{
    [CommandOption("--agent")]
    [Description("Model provider: \"GoogleAI\", \"LMStudio\", \"OpenRouter\" or \"Kilo\". Default: TapeAgent:DefaultProvider from configuration, else GoogleAI.")]
    public string? Agent { get; set; }

    [CommandOption("-m|--model")]
    [Description("The provider's model id. Overrides RedStar:Agents:<Agent>:DefaultModel.")]
    public string? Model { get; set; }

    [CommandOption("-p|--prompt")]
    [Description("Run one turn with this prompt, print the answer, and exit. Omit for an interactive session.")]
    public string? Prompt { get; set; }
}
