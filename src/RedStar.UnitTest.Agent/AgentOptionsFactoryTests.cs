using Microsoft.Extensions.Configuration;

using RedStar.Agent.Configuration;
using RedStar.Base;

namespace RedStar.UnitTest.Agent;

public sealed class AgentOptionsFactoryTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    [Fact]
    public void DefaultsToGoogleAI_EvenWhenRedStarAgentIsConfiguredForTheCli()
    {
        var (options, _) = AgentOptionsFactory.Build(Config(("RedStar:Agent", "Unsloth")), new AgentOverrides());

        Assert.Equal(AgentNames.GoogleAI, options.Agent);
    }

    [Theory]
    [InlineData("lmstudio", AgentNames.LMStudio)]
    [InlineData("GoogleAI", AgentNames.GoogleAI)]
    [InlineData("openrouter", AgentNames.OpenRouter)]
    public void AgentFlag_IsMatchedCaseInsensitively(string flag, string expected)
    {
        var (options, _) = AgentOptionsFactory.Build(Config(), new AgentOverrides(Agent: flag));

        Assert.Equal(expected, options.Agent);
    }

    [Theory]
    [InlineData("Unsloth")]
    [InlineData("ClaudeCode")]
    public void UnsupportedProviders_AreRejected(string flag)
    {
        var ex = Assert.Throws<ArgumentException>(() => AgentOptionsFactory.Build(Config(), new AgentOverrides(Agent: flag)));
        Assert.Contains("GoogleAI", ex.Message);
    }

    [Fact]
    public void ProviderSettingsComeFromConfig_AndTheModelFlagOverridesOnlyTheActiveProvider()
    {
        var config = Config(
            ("RedStar:Agents:GoogleAI:ApiKey", "from-config"),
            ("RedStar:Agents:GoogleAI:DefaultModel", "gemini-config"),
            ("RedStar:Agents:GoogleAI:ThinkingEffort", "High"),
            ("RedStar:Agents:GoogleAI:IncludeThoughts", "false"),
            ("RedStar:Agents:GoogleAI:HostedTools:googleSearch", "true"),
            ("RedStar:Agents:LMStudio:DefaultModel", "lm-config"));

        var (options, _) = AgentOptionsFactory.Build(config, new AgentOverrides(Model: "gemini-flag"));

        Assert.Equal("from-config", options.Agents.GoogleAI.ApiKey);
        Assert.Equal("gemini-flag", options.Agents.GoogleAI.DefaultModel);
        Assert.Equal("High", options.Agents.GoogleAI.ThinkingEffort);
        Assert.False(options.Agents.GoogleAI.IncludeThoughts);
        Assert.True(options.Agents.GoogleAI.HostedTools["GoogleSearch"]);
        Assert.Equal("lm-config", options.Agents.LMStudio.DefaultModel);
    }

    [Theory]
    [InlineData("LMStudio")]
    [InlineData("OpenRouter")]
    public void ModelFlag_LandsOnTheSelectedProvider_AndConnectionSettingsStayFromConfig(string agent)
    {
        var (options, _) = AgentOptionsFactory.Build(
            Config(
                ("RedStar:Agents:GoogleAI:DefaultModel", "gemini-config"),
                ($"RedStar:Agents:{agent}:BaseUrl", "http://box/v1"),
                ($"RedStar:Agents:{agent}:ApiKey", "key-from-config")),
            new AgentOverrides(Agent: agent, Model: "vendor/model"));

        var (baseUrl, apiKey, model) = agent == "LMStudio"
            ? (options.Agents.LMStudio.BaseUrl, options.Agents.LMStudio.ApiKey, options.Agents.LMStudio.DefaultModel)
            : (options.Agents.OpenRouter.BaseUrl, options.Agents.OpenRouter.ApiKey, options.Agents.OpenRouter.DefaultModel);
        Assert.Equal(("http://box/v1", "key-from-config", "vendor/model"), (baseUrl, apiKey, model));
        Assert.Equal("gemini-config", options.Agents.GoogleAI.DefaultModel);
    }

    [Fact]
    public void TapeSection_ComesFromConfig()
    {
        var (_, tape) = AgentOptionsFactory.Build(
            Config(
                ("TapeAgent:Session", "work"), ("TapeAgent:ContextBudgetTokens", "1000"), ("TapeAgent:MaxStepsPerRun", "5"),
                ("TapeAgent:ShowReasoning", "false"), ("TapeAgent:Ephemeral", "true")),
            new AgentOverrides());

        Assert.Equal("work", tape.Session);
        Assert.Equal(1000, tape.ContextBudgetTokens);
        Assert.Equal(5, tape.MaxStepsPerRun);
        Assert.False(tape.ShowReasoning);
        Assert.True(tape.Ephemeral);
    }

    [Fact]
    public void CheckedInConfigFiles_Parse()
    {
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "RedStar.Agent"));
        var (options, tape) = AgentOptionsFactory.Build(new AgentOverrides(), dir);

        Assert.Equal(AgentNames.GoogleAI, options.Agent);
        Assert.False(string.IsNullOrEmpty(options.Agents.GoogleAI.DefaultModel));
        Assert.Equal("openrouter/auto", options.Agents.OpenRouter.DefaultModel);
        Assert.True(tape.MaxStepsPerRun > 0);
    }
}