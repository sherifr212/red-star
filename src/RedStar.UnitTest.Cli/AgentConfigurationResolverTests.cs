using RedStar.Base;
using RedStar.Base.Agents.GoogleAI;
using RedStar.Base.Agents.IBMBob;
using RedStar.Cli.Infrastructure;

namespace RedStar.UnitTest.Cli;

public class AgentConfigurationResolverTests
{
    [Fact]
    public void Resolve_SurfacesEnabledHostedTools_ForGoogleAI()
    {
        var options = new RedStarOptions
        {
            Agent = AgentNames.GoogleAI,
            Agents = new AgentsOptions
            {
                GoogleAI = new GoogleAIAgentOptions
                {
                    HostedTools = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                    {
                        [GoogleAIHostedTools.GoogleSearch] = true,
                        [GoogleAIHostedTools.CodeExecution] = false,
                        [GoogleAIHostedTools.UrlContext] = true,
                    },
                },
            },
        };

        var active = AgentConfigurationResolver.Resolve(options);

        Assert.Equal(AgentNames.GoogleAI, active.AgentName);
        Assert.NotNull(active.Tools);
        Assert.Contains(GoogleAIHostedTools.GoogleSearch, active.Tools!);
        Assert.Contains(GoogleAIHostedTools.UrlContext, active.Tools!);
        Assert.DoesNotContain(GoogleAIHostedTools.CodeExecution, active.Tools!);
        Assert.Equal(GoogleAIHostedTools.Known, active.KnownToolNames);
    }

    [Fact]
    public void Resolve_IBMBob_UsesTheConfiguredKey()
    {
        var options = new RedStarOptions
        {
            Agent = AgentNames.IBMBob,
            Agents = new AgentsOptions { IBMBob = new IBMBobAgentOptions { ApiKey = "bob-config-key", ApiKeyEnvironmentVariable = "" } },
        };

        var active = AgentConfigurationResolver.Resolve(options);

        Assert.Equal(AgentNames.IBMBob, active.AgentName);
        Assert.Equal("https://api.us-east.bob.ibm.com/inference/v1", active.BaseUrl);
        Assert.Equal("bob-config-key", active.ApiKey);
        Assert.Null(active.Tools);
    }

    [Fact]
    public void Resolve_Kilo_FallsBackToTheKeyEnvironmentVariable_SoTheStartupBoxReportsItConfigured()
    {
        // A variable name unique to this test, so it never reads or disturbs a real key variable.
        const string variable = "REDSTAR_TEST_RESOLVER_KILO_KEY";
        Environment.SetEnvironmentVariable(variable, "kilo-env-key");
        try
        {
            var options = new RedStarOptions
            {
                Agent = AgentNames.Kilo,
                Agents = new AgentsOptions { Kilo = new KiloAgentOptions { ApiKeyEnvironmentVariable = variable } },
            };

            Assert.Equal("kilo-env-key", AgentConfigurationResolver.Resolve(options).ApiKey);

            Environment.SetEnvironmentVariable(variable, null);
            Assert.Equal(string.Empty, AgentConfigurationResolver.Resolve(options).ApiKey);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void Resolve_IBMBob_FallsBackToTheKeyEnvironmentVariable_SoTheStartupBoxReportsItConfigured()
    {
        // A variable name unique to this test, so it never reads or disturbs the machine's real IBM_BOB_API_KEY.
        const string variable = "REDSTAR_TEST_RESOLVER_BOB_KEY";
        Environment.SetEnvironmentVariable(variable, "bob-env-key");
        try
        {
            var options = new RedStarOptions
            {
                Agent = AgentNames.IBMBob,
                Agents = new AgentsOptions { IBMBob = new IBMBobAgentOptions { ApiKeyEnvironmentVariable = variable } },
            };

            Assert.Equal("bob-env-key", AgentConfigurationResolver.Resolve(options).ApiKey);

            Environment.SetEnvironmentVariable(variable, null);
            Assert.Equal(string.Empty, AgentConfigurationResolver.Resolve(options).ApiKey);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }
}