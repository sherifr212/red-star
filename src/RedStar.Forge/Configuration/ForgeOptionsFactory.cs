using Microsoft.Extensions.Configuration;

using RedStar.Base;
using RedStar.Forge.Policy;

namespace RedStar.Forge.Configuration;

/// <summary>What the command line may set (each null/blank means "not passed").</summary>
internal sealed record ForgeOverrides(string? Agent = null, string? Model = null, string? Mode = null, string? Workspace = null);

/// <summary>A run's resolved settings.</summary>
internal sealed record ForgeSetup(RedStarOptions Options, ForgeOptions Forge, PermissionMode Mode, string Workspace);

/// <summary>
/// Builds the run's settings: <c>appsettings.json</c> → <c>appsettings.local.json</c> → environment variables, using
/// the same <c>RedStar:Agents:*</c> provider sections as the other RedStar hosts, then the command line on top.
/// </summary>
/// <remarks>
/// The command line carries only per-invocation decisions: the provider and model, the permission mode, and the
/// workspace. Endpoints, keys and limits are configuration-only. <c>RedStar:Agent</c> is never consulted, so a
/// <c>RedStar__Agent</c> set for <c>redstar</c> can't switch this app. Unsupported values are errors that name
/// their source; there is no silent fallback.
/// </remarks>
internal static class ForgeOptionsFactory
{
    public const string DefaultAgent = AgentNames.GoogleAI;

    /// <summary>Providers Forge can run on: those whose chat path supports function calling.</summary>
    public static IReadOnlyList<string> SupportedAgents { get; } =
        [AgentNames.GoogleAI, AgentNames.LMStudio, AgentNames.OpenRouter, AgentNames.Kilo];

    public static ForgeSetup Build(ForgeOverrides overrides, string? basePath = null)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        var configuration = new ConfigurationBuilder()
            .SetBasePath(basePath ?? AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();
        return Build(configuration, overrides);
    }

    public static ForgeSetup Build(IConfiguration configuration, ForgeOverrides overrides)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(overrides);

        var forge = new ForgeOptions();
        configuration.GetSection(ForgeOptions.SectionName).Bind(forge);

        var agent = ResolveAgent(overrides.Agent, forge.DefaultProvider);
        var options = new RedStarOptions();
        configuration.GetSection(RedStarOptions.SectionName).Bind(options);
        options.Agent = agent;
        options = options.ApplyOverrides(agent: agent, defaultModel: overrides.Model);

        var mode = ResolveMode(overrides.Mode, forge.PermissionMode);
        var workspace = !string.IsNullOrWhiteSpace(overrides.Workspace) ? overrides.Workspace
            : !string.IsNullOrWhiteSpace(forge.Workspace) ? forge.Workspace
            : Directory.GetCurrentDirectory();

        return new ForgeSetup(options, forge, mode, Path.GetFullPath(workspace));
    }

    public static string ResolveAgent(string? agent, string? configuredDefault = null)
    {
        if (!string.IsNullOrWhiteSpace(agent))
        {
            return Match(agent) ?? throw new ArgumentException(
                $"Unsupported --agent '{agent}'. redstar-forge supports: {string.Join(", ", SupportedAgents)}.");
        }

        if (!string.IsNullOrWhiteSpace(configuredDefault))
        {
            return Match(configuredDefault) ?? throw new ArgumentException(
                $"Unsupported {ForgeOptions.SectionName}:{nameof(ForgeOptions.DefaultProvider)} '{configuredDefault}' in configuration. " +
                $"redstar-forge supports: {string.Join(", ", SupportedAgents)}.");
        }

        return DefaultAgent;

        static string? Match(string value) =>
            SupportedAgents.FirstOrDefault(a => string.Equals(a, value.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static PermissionMode ResolveMode(string? flag, string? configured)
    {
        const string Valid = "ReadOnly, Ask, AcceptEdits, Auto";
        if (!string.IsNullOrWhiteSpace(flag))
        {
            return PermissionPolicy.TryParseMode(flag, out var fromFlag)
                ? fromFlag
                : throw new ArgumentException($"Unsupported --mode '{flag}'. Use one of: {Valid}.");
        }

        if (!string.IsNullOrWhiteSpace(configured))
        {
            return PermissionPolicy.TryParseMode(configured, out var fromConfig)
                ? fromConfig
                : throw new ArgumentException(
                    $"Unsupported {ForgeOptions.SectionName}:{nameof(ForgeOptions.PermissionMode)} '{configured}' in configuration. Use one of: {Valid}.");
        }

        return PermissionMode.Ask;
    }
}