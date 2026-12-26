using System.ComponentModel;

using Spectre.Console.Cli;

namespace RedStar.Agent.Commands;

/// <summary>
/// Base settings shared by every command that lets the caller choose a model provider and its model.
/// <para>All three command-line entry points (<see cref="AgentSettings"/>, <see cref="UiSettings"/>,
/// <see cref="WorkerSettings"/>) take exactly these two flags. When adding a flag that must be available on all
/// three, add it here rather than to each class individually. When a flag is specific to one command, keep it on
/// that command's own <c>Settings</c> class.</para>
/// </summary>
internal abstract class ProviderSettings : CommandSettings
{
    [CommandOption("--agent")]
    [Description("Model provider: ClaudeCode (default: the claude CLI and its login, no API key), GoogleAI, LMStudio, OpenRouter, Kilo, IBMBob.")]
    public string? Agent { get; set; }

    [CommandOption("-m|--model")]
    [Description("Override the provider's default model id (ClaudeCode: sonnet, opus, haiku, fable or a full id).")]
    public string? Model { get; set; }
}
