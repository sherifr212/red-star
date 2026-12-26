using Microsoft.Extensions.Configuration;

using RedStar.Agent.Configuration;
using RedStar.Base;
using RedStar.Base.Agents.ClaudeCode;

namespace RedStar.UnitTest.Agent;

[Trait(TestCategories.Name, TestCategories.Configuration)]
public sealed class AgentOptionsFactoryTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    [Fact]
    public void DefaultsToClaudeCode_EvenWhenRedStarAgentIsConfiguredForTheCli()
    {
        var (options, _) = AgentOptionsFactory.Build(Config(("RedStar:Agent", "Unsloth")), new AgentOverrides());

        Assert.Equal(AgentNames.ClaudeCode, options.Agent);
    }

    [Fact]
    public void NoConfigurationFilesAtAll_StillGivesACompleteClaudeCodeSetup()
    {
        var empty = Directory.CreateTempSubdirectory("redstar-noconfig-");
        try
        {
            // The flag only keeps a TapeAgent__DefaultProvider on the developer's machine out of this test.
            var (options, tape) = AgentOptionsFactory.Build(new AgentOverrides(Agent: AgentOptionsFactory.DefaultAgent), empty.FullName);

            Assert.Equal(AgentNames.ClaudeCode, options.Agent);
            Assert.NotEmpty(tape.ResolveTapeDirectory());
        }
        finally
        {
            empty.Delete();
        }

        var claudeCode = AgentOptionsFactory.Build(Config(), new AgentOverrides()).Options.Agents.ClaudeCode;
        Assert.Equal(("claude", "", ClaudeCodeAuthModes.CliLogin), (claudeCode.CliPath, claudeCode.DefaultModel, claudeCode.AuthMode));
    }

    [Fact]
    public void AConfiguredKeyForAnotherProvider_DoesNotChangeTheDefault()
    {
        var (options, _) = AgentOptionsFactory.Build(Config(("RedStar:Agents:GoogleAI:ApiKey", "a-key")), new AgentOverrides());

        Assert.Equal(AgentNames.ClaudeCode, options.Agent);
    }

    [Theory]
    [InlineData("lmstudio", AgentNames.LMStudio)]
    [InlineData("GoogleAI", AgentNames.GoogleAI)]
    [InlineData("openrouter", AgentNames.OpenRouter)]
    [InlineData("KILO", AgentNames.Kilo)]
    [InlineData("ibmbob", AgentNames.IBMBob)]
    [InlineData("claudecode", AgentNames.ClaudeCode)]
    public void AgentFlag_IsMatchedCaseInsensitively(string flag, string expected)
    {
        var (options, _) = AgentOptionsFactory.Build(Config(), new AgentOverrides(Agent: flag));

        Assert.Equal(expected, options.Agent);
    }

    [Theory]
    [InlineData("Unsloth")]
    [InlineData("claude-code")] // the sub-agent's name, not the provider's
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

        var (options, _) = AgentOptionsFactory.Build(config, new AgentOverrides(Agent: "GoogleAI", Model: "gemini-flag"));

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
    [InlineData("Kilo")]
    [InlineData("IBMBob")]
    public void ModelFlag_LandsOnTheSelectedProvider_AndConnectionSettingsStayFromConfig(string agent)
    {
        var (options, _) = AgentOptionsFactory.Build(
            Config(
                ("RedStar:Agents:GoogleAI:DefaultModel", "gemini-config"),
                ($"RedStar:Agents:{agent}:BaseUrl", "http://box/v1"),
                ($"RedStar:Agents:{agent}:ApiKey", "key-from-config")),
            new AgentOverrides(Agent: agent, Model: "vendor/model"));

        var (baseUrl, apiKey, model) = agent switch
        {
            "LMStudio" => (options.Agents.LMStudio.BaseUrl, options.Agents.LMStudio.ApiKey, options.Agents.LMStudio.DefaultModel),
            "Kilo" => (options.Agents.Kilo.BaseUrl, options.Agents.Kilo.ApiKey, options.Agents.Kilo.DefaultModel),
            "IBMBob" => (options.Agents.IBMBob.BaseUrl, options.Agents.IBMBob.ApiKey, options.Agents.IBMBob.DefaultModel),
            _ => (options.Agents.OpenRouter.BaseUrl, options.Agents.OpenRouter.ApiKey, options.Agents.OpenRouter.DefaultModel),
        };
        Assert.Equal(("http://box/v1", "key-from-config", "vendor/model"), (baseUrl, apiKey, model));
        Assert.Equal("gemini-config", options.Agents.GoogleAI.DefaultModel);
    }

    [Theory]
    [InlineData(null, "IBM_BOB_API_KEY")]
    [InlineData("MY_BOB_KEY", "MY_BOB_KEY")]
    public void IBMBobsKeyVariable_IsHiddenFromTheShell_WhateverTheProvider(string? configured, string expected)
    {
        var config = configured is null ? Config() : Config(("RedStar:Agents:IBMBob:ApiKeyEnvironmentVariable", configured));

        var (_, tape) = AgentOptionsFactory.Build(config, new AgentOverrides(Agent: "Kilo"));

        Assert.Equal([expected], tape.Tools.HiddenEnvironmentVariables);
    }

    [Fact]
    public void KilosKeyVariable_AndEveryResolvedKey_AreHiddenFromTheShell_WhateverTheProvider()
    {
        var config = Config(
            ("RedStar:Agents:Kilo:ApiKeyEnvironmentVariable", "MY_KILO_PAT"),
            ("RedStar:Agents:OpenRouter:ApiKey", "openrouter-config-key"));
        Func<string, string?> lookup = name => name switch
        {
            "MY_KILO_PAT" => "kilo-pat-value",
            "IBM_BOB_API_KEY" => "bob-env-value",
            _ => null,
        };

        var (_, tape) = AgentOptionsFactory.Build(config, new AgentOverrides(Agent: "GoogleAI"), lookup);

        Assert.Equal(["IBM_BOB_API_KEY", "MY_KILO_PAT"], tape.Tools.HiddenEnvironmentVariables);
        Assert.Equal(["openrouter-config-key", "kilo-pat-value", "bob-env-value"], tape.Tools.HiddenEnvironmentValues);
    }

    [Fact]
    public void KiloOrganizationId_ComesFromConfig()
    {
        var (options, _) = AgentOptionsFactory.Build(
            Config(("RedStar:Agents:Kilo:OrganizationId", "org-1")), new AgentOverrides(Agent: "Kilo"));

        Assert.Equal("org-1", options.Agents.Kilo.OrganizationId);
        Assert.Equal("kilo-auto/free", options.Agents.Kilo.DefaultModel);
    }

    [Theory]
    [InlineData("Kilo", AgentNames.Kilo)]
    [InlineData("IBMBob", AgentNames.IBMBob)]
    [InlineData("lmstudio", AgentNames.LMStudio)]
    [InlineData(" OpenRouter ", AgentNames.OpenRouter)]
    public void DefaultProviderKey_PicksTheProvider_WhenNoFlagIsPassed(string configured, string expected)
    {
        var (options, tape) = AgentOptionsFactory.Build(
            Config(("TapeAgent:DefaultProvider", configured)), new AgentOverrides());

        Assert.Equal(expected, options.Agent);
        Assert.Equal(configured, tape.DefaultProvider);
    }

    [Fact]
    public void AgentFlag_WinsOverTheDefaultProviderKey()
    {
        var (options, _) = AgentOptionsFactory.Build(
            Config(("TapeAgent:DefaultProvider", "Kilo")), new AgentOverrides(Agent: "LMStudio"));

        Assert.Equal(AgentNames.LMStudio, options.Agent);
    }

    [Fact]
    public void ModelFlag_FollowsTheProviderChosenByTheDefaultProviderKey()
    {
        var (options, _) = AgentOptionsFactory.Build(
            Config(("TapeAgent:DefaultProvider", "Kilo"), ("RedStar:Agents:GoogleAI:DefaultModel", "gemini-config")),
            new AgentOverrides(Model: "kilo-auto/balanced"));

        Assert.Equal("kilo-auto/balanced", options.Agents.Kilo.DefaultModel);
        Assert.Equal("gemini-config", options.Agents.GoogleAI.DefaultModel);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankDefaultProviderKey_FallsBackToClaudeCode(string configured)
    {
        var (options, _) = AgentOptionsFactory.Build(Config(("TapeAgent:DefaultProvider", configured)), new AgentOverrides());

        Assert.Equal(AgentNames.ClaudeCode, options.Agent);
    }

    [Theory]
    [InlineData("Unsloth")]
    [InlineData("Nope")]
    public void UnsupportedDefaultProviderKey_IsAnError_NamingTheConfigKey(string configured)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            AgentOptionsFactory.Build(Config(("TapeAgent:DefaultProvider", configured)), new AgentOverrides()));

        Assert.Contains("TapeAgent:DefaultProvider", ex.Message);
        Assert.Contains(configured, ex.Message);
        Assert.Contains("Kilo", ex.Message);
    }

    [Fact]
    public void ValidAgentFlag_IsUsed_EvenWhenTheDefaultProviderKeyIsInvalid()
    {
        var (options, _) = AgentOptionsFactory.Build(
            Config(("TapeAgent:DefaultProvider", "Nope")), new AgentOverrides(Agent: "Kilo"));

        Assert.Equal(AgentNames.Kilo, options.Agent);
    }

    [Fact]
    public void TapeSection_ComesFromConfig()
    {
        var (_, tape) = AgentOptionsFactory.Build(
            Config(
                ("TapeAgent:Session", "work"), ("TapeAgent:ContextBudgetTokens", "1000"), ("TapeAgent:MaxStepsPerRun", "5"),
                ("TapeAgent:ShowReasoning", "false"), ("TapeAgent:Ephemeral", "true"), ("TapeAgent:Orchestrate", "false"),
                ("TapeAgent:MaxSubAgents", "2"), ("TapeAgent:SubAgentReplyMaxChars", "1500"), ("TapeAgent:SubAgentIdleTimeoutSeconds", "60"),
                ("TapeAgent:RemoteAgents:0:Name", "reviewer"), ("TapeAgent:RemoteAgents:0:Url", "https://agents.example.com/reviewer"),
                ("TapeAgent:RemoteAgents:0:AllowedHosts:0", "api.example.com"),
                ("TapeAgent:ClaudeCode:Enabled", "false"), ("TapeAgent:ClaudeCode:Name", "coder"),
                ("TapeAgent:ClaudeCode:AllowedTools:0", "Read"), ("TapeAgent:ClaudeCode:AllowedTools:1", "Edit"),
                ("TapeAgent:ClaudeCode:WorkingDirectory", "C:/work"), ("TapeAgent:ClaudeCode:MaxBudgetUsd", "0.5"),
                ("TapeAgent:Tools:Available:0", "fs_read"), ("TapeAgent:Tools:Shell", "bash"), ("TapeAgent:Tools:ShellTimeoutSeconds", "9"),
                ("TapeAgent:Ui:Port", "5799"), ("TapeAgent:Ui:OpenBrowser", "false")),
            new AgentOverrides());

        Assert.Equal("work", tape.Session);
        Assert.Equal(1000, tape.ContextBudgetTokens);
        Assert.Equal(5, tape.MaxStepsPerRun);
        Assert.False(tape.ShowReasoning);
        Assert.True(tape.Ephemeral);
        Assert.False(tape.Orchestrate);
        Assert.Equal(2, tape.MaxSubAgents);
        Assert.Equal(1500, tape.SubAgentReplyMaxChars);
        Assert.Equal(60, tape.SubAgentIdleTimeoutSeconds);
        var remote = Assert.Single(tape.RemoteAgents);
        Assert.Equal(("reviewer", "https://agents.example.com/reviewer", "api.example.com"), (remote.Name, remote.Url, Assert.Single(remote.AllowedHosts)));
        Assert.False(tape.ClaudeCode.Enabled);
        Assert.Equal(("coder", "C:/work", 0.5), (tape.ClaudeCode.Name, tape.ClaudeCode.WorkingDirectory, tape.ClaudeCode.MaxBudgetUsd));
        Assert.Equal(["Read", "Edit"], tape.ClaudeCode.AllowedTools);
        Assert.Equal(["fs_read"], tape.Tools.Available);
        Assert.Equal(("bash", 9), (tape.Tools.Shell, tape.Tools.ShellTimeoutSeconds));
        Assert.Equal((5799, false), (tape.Ui.Port, tape.Ui.OpenBrowser));
    }

    [Fact]
    public void OrchestratorMode_IsOnByDefault()
    {
        var (_, tape) = AgentOptionsFactory.Build(Config(), new AgentOverrides());

        Assert.True(tape.Orchestrate);
        Assert.Equal(4, tape.MaxSubAgents);
        Assert.True(tape.ClaudeCode.Enabled); // offered out of the box when the claude CLI is found
        Assert.Equal("claude-code", tape.ClaudeCode.Name);
        Assert.Empty(tape.ClaudeCode.AllowedTools); // meaning the read-only default
    }

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.local.sample.json")]
    public void CheckedInConfigFiles_Parse_AndListEveryProvider(string file)
    {
        // Tracked files only (the developer's own appsettings.local.json may set anything, e.g. DefaultProvider).
        var path = Path.Combine(AgentProjectDirectory, file);
        var configuration = new ConfigurationBuilder().AddJsonFile(path, optional: false).Build();

        var (options, tape) = AgentOptionsFactory.Build(configuration, new AgentOverrides());

        Assert.Equal(AgentNames.ClaudeCode, options.Agent);
        Assert.Equal("", tape.DefaultProvider);
        Assert.False(string.IsNullOrEmpty(options.Agents.GoogleAI.DefaultModel));
        Assert.Equal("openrouter/auto", options.Agents.OpenRouter.DefaultModel);
        Assert.Equal("kilo-auto/free", options.Agents.Kilo.DefaultModel);
        Assert.True(tape.MaxStepsPerRun > 0);
        foreach (var provider in AgentOptionsFactory.SupportedAgents)
        {
            Assert.True(configuration.GetSection($"RedStar:Agents:{provider}").Exists(), $"{file} has no {provider} section");
        }

        Assert.True(configuration.GetSection("TapeAgent:DefaultProvider").Exists(), $"{file} has no TapeAgent:DefaultProvider key");
        Assert.True(tape.Orchestrate);
        foreach (var key in new[] { "Orchestrate", "MaxSubAgents", "SubAgentReplyMaxChars", "SubAgentIdleTimeoutSeconds" })
        {
            Assert.True(configuration.GetSection($"TapeAgent:{key}").Exists(), $"{file} has no TapeAgent:{key} key");
        }

        // An empty array makes no configuration keys, so look for this one in the JSON itself.
        using var json = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(path), new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
        Assert.Equal(System.Text.Json.JsonValueKind.Array, json.RootElement.GetProperty("TapeAgent").GetProperty("RemoteAgents").ValueKind);
        Assert.Empty(tape.RemoteAgents); // examples stay commented out
        Assert.True(configuration.GetSection("TapeAgent:ClaudeCode:Enabled").Exists(), $"{file} has no TapeAgent:ClaudeCode section");
        Assert.True(configuration.GetSection("RedStar:Agents:ClaudeCode:CliPath").Exists(), $"{file} has no RedStar:Agents:ClaudeCode section");
        Assert.True(tape.ClaudeCode.Enabled);
        Assert.Empty(tape.ClaudeCode.AllowedTools); // a list in the template would merge by index with the user's
        Assert.True(configuration.GetSection("TapeAgent:Tools:ShellTimeoutSeconds").Exists(), $"{file} has no TapeAgent:Tools section");
        Assert.True(configuration.GetSection("TapeAgent:Ui:Port").Exists(), $"{file} has no TapeAgent:Ui section");
        Assert.True(configuration.GetSection("TapeAgent:Meetings:OwnerName").Exists(), $"{file} has no TapeAgent:Meetings section");
        Assert.Empty(tape.Tools.Available); // empty = every tool; a list here would merge by index with the user's
    }

    private static string AgentProjectDirectory =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "RedStar.Agent"));
}