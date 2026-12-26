using Microsoft.Extensions.Configuration;

using RedStar.Base;

namespace RedStar.Agent.Configuration;

/// <summary>
/// The only configuration the command line may set: which provider, and which of its models (each null/blank
/// means "not passed"). Everything else -- endpoints, keys, thinking/sampling settings, tape settings -- comes
/// from configuration only.
/// </summary>
internal sealed record AgentOverrides(string? Agent = null, string? Model = null);

/// <summary>
/// Builds the run's <see cref="RedStarOptions"/> and <see cref="TapeAgentOptions"/>: <c>appsettings.json</c> →
/// <c>appsettings.local.json</c> → environment variables, using the same <c>RedStar:Agents:*</c> provider
/// sections as <c>redstar</c>. The command line contributes only the provider (<c>--agent</c>) and its model
/// (<c>--model</c>); only the <see cref="SupportedAgents"/> provider sections are consumed.
/// </summary>
/// <remarks>
/// Provider precedence: <c>--agent</c>, then <see cref="TapeAgentOptions.DefaultProvider"/>
/// (<c>TapeAgent:DefaultProvider</c>, when set), then <see cref="DefaultAgent"/>. <c>RedStar:Agent</c> is never
/// consulted, so a <c>RedStar__Agent</c> variable set for <c>redstar</c> can't silently switch this app.
/// </remarks>
internal static class AgentOptionsFactory
{
    /// <summary>The provider used when neither <c>--agent</c> nor <c>TapeAgent:DefaultProvider</c> is set.</summary>
    /// <remarks>
    /// Claude Code, because it is the only provider that needs no configuration at all: the <c>claude</c> CLI is found
    /// on its own and brings its login and default model. Every other one needs a key, a server or a model id, so a
    /// first run without any <c>appsettings</c> file would fail. A configured key never changes this: the provider is
    /// always chosen by name.
    /// </remarks>
    public const string DefaultAgent = AgentNames.ClaudeCode;

    /// <summary>
    /// Providers this agent can run on. A new provider is a new entry here plus a branch in
    /// <c>ProviderAgentBuilder</c>.
    /// </summary>
    public static IReadOnlyList<string> SupportedAgents { get; } =
        [AgentNames.GoogleAI, AgentNames.LMStudio, AgentNames.OpenRouter, AgentNames.Kilo, AgentNames.IBMBob, AgentNames.ClaudeCode];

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

    /// <param name="getEnvironmentVariable">
    /// Lookup for the provider key variables, used to work out which values <c>shell_run</c> must hide; for tests.
    /// Defaults to the process environment.
    /// </param>
    public static (RedStarOptions Options, TapeAgentOptions Tape) Build(
        IConfiguration configuration, AgentOverrides overrides, Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(overrides);

        var tape = new TapeAgentOptions();
        configuration.GetSection(TapeAgentOptions.SectionName).Bind(tape);

        var agent = ResolveAgent(overrides.Agent, tape.DefaultProvider);

        var options = new RedStarOptions();
        configuration.GetSection(RedStarOptions.SectionName).Bind(options);
        options.Agent = agent;

        options = options.ApplyOverrides(agent: agent, defaultModel: overrides.Model);

        // Whatever provider runs, no provider key may reach shell_run: neither a variable a provider reads its key
        // from, nor any other variable that happens to hold one of the configured keys (e.g. the variable a user
        // copied into RedStar__Agents__Kilo__ApiKey).
        tape.Tools.HiddenEnvironmentVariables.AddRange(options.Agents.GetApiKeyEnvironmentVariables());
        tape.Tools.HiddenEnvironmentValues.AddRange(options.Agents.GetResolvedApiKeys(getEnvironmentVariable));

        return (options, tape);
    }

    /// <summary>
    /// Canonical provider name (matched case-insensitively): <paramref name="agent"/> (<c>--agent</c>) if set, else
    /// <paramref name="configuredDefault"/> (<c>TapeAgent:DefaultProvider</c>) if set, else <see cref="DefaultAgent"/>.
    /// An unsupported value from either source is an error naming that source, never a silent fallback.
    /// </summary>
    public static string ResolveAgent(string? agent, string? configuredDefault = null)
    {
        if (!string.IsNullOrWhiteSpace(agent))
        {
            return Match(agent) ?? throw new ArgumentException(
                $"Unsupported --agent '{agent}'. redstar-agent supports: {string.Join(", ", SupportedAgents)}.");
        }

        if (!string.IsNullOrWhiteSpace(configuredDefault))
        {
            return Match(configuredDefault) ?? throw new ArgumentException(
                $"Unsupported {TapeAgentOptions.SectionName}:{nameof(TapeAgentOptions.DefaultProvider)} '{configuredDefault}' in configuration. " +
                $"redstar-agent supports: {string.Join(", ", SupportedAgents)}.");
        }

        return DefaultAgent;

        static string? Match(string value) =>
            SupportedAgents.FirstOrDefault(a => string.Equals(a, value.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}