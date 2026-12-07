using Microsoft.Extensions.Configuration;

using RedStar.Base;

namespace RedStar.Agent.Configuration;

/// <summary>The command-line values that feed configuration (each null/blank means "not passed").</summary>
internal sealed record AgentOverrides(
    string? Agent = null,
    string? Endpoint = null,
    string? ApiKey = null,
    string? Model = null,
    string? ThinkingEffort = null,
    bool? IncludeThoughts = null,
    string? Session = null,
    string? TapeDirectory = null,
    int? MaxSteps = null);

/// <summary>
/// Builds the run's <see cref="RedStarOptions"/> and <see cref="TapeAgentOptions"/> with the same layering as
/// <c>redstar</c>: <c>appsettings.json</c> → <c>appsettings.local.json</c> → environment variables → command line.
/// Only the GoogleAI and LMStudio provider sections are consumed.
/// </summary>
internal static class AgentOptionsFactory
{
    /// <summary>The provider used when <c>--agent</c> isn't passed.</summary>
    public const string DefaultAgent = AgentNames.GoogleAI;

    /// <summary>
    /// Providers this agent can run on. The provider is chosen on the command line only (<c>--agent</c>), never
    /// from <c>RedStar:Agent</c>, so a <c>RedStar__Agent</c> variable set for <c>redstar</c> can't silently switch
    /// it. A new provider is a new entry here plus a branch in <c>ProviderAgentBuilder</c>.
    /// </summary>
    public static IReadOnlyList<string> SupportedAgents { get; } = [AgentNames.GoogleAI, AgentNames.LMStudio];

    public static (RedStarOptions Options, TapeAgentOptions Tape) Build(AgentOverrides overrides, string? basePath = null)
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

    public static (RedStarOptions Options, TapeAgentOptions Tape) Build(IConfiguration configuration, AgentOverrides overrides)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(overrides);

        var agent = ResolveAgent(overrides.Agent);

        var options = new RedStarOptions();
        configuration.GetSection(RedStarOptions.SectionName).Bind(options);
        options.Agent = agent;

        var googleAI = new GoogleAIOverrides(overrides.ThinkingEffort, overrides.IncludeThoughts);
        options = options.ApplyOverrides(
            agent: agent, baseUrl: overrides.Endpoint, apiKey: overrides.ApiKey, defaultModel: overrides.Model,
            googleAI: googleAI.HasAny ? googleAI : null);

        var tape = new TapeAgentOptions();
        configuration.GetSection(TapeAgentOptions.SectionName).Bind(tape);
        if (!string.IsNullOrWhiteSpace(overrides.Session))
        {
            tape.Session = overrides.Session;
        }

        if (!string.IsNullOrWhiteSpace(overrides.TapeDirectory))
        {
            tape.TapeDirectory = overrides.TapeDirectory;
        }

        if (overrides.MaxSteps is > 0)
        {
            tape.MaxStepsPerRun = overrides.MaxSteps.Value;
        }

        return (options, tape);
    }

    /// <summary>Canonical provider name for <paramref name="agent"/> (case-insensitive); blank means the default.</summary>
    public static string ResolveAgent(string? agent)
    {
        if (string.IsNullOrWhiteSpace(agent))
        {
            return DefaultAgent;
        }

        return SupportedAgents.FirstOrDefault(a => string.Equals(a, agent.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(
                $"Unsupported --agent '{agent}'. redstar-agent supports: {string.Join(", ", SupportedAgents)}.");
    }
}