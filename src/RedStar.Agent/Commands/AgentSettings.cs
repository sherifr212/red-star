using System.ComponentModel;

using Spectre.Console.Cli;

namespace RedStar.Agent.Commands;

/// <summary>
/// Command-line options for the default <c>redstar-agent</c> command. Only the provider (<c>--agent</c>) and its
/// model (<c>--model</c>) are configurable here (via <see cref="ProviderSettings"/>); every other setting --
/// endpoints, API keys, thinking/sampling, tape settings -- comes from configuration (<c>appsettings*.json</c> /
/// environment variables). <c>--prompt</c> is the turn's input, not configuration.
/// </summary>
internal sealed class AgentSettings : ProviderSettings
{
    [CommandOption("-p|--prompt")]
    [Description("Run one turn with this prompt, print the answer, and exit. Omit for an interactive session.")]
    public string? Prompt { get; set; }
}
