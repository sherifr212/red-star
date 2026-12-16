using RedStar.Base;
using RedStar.Base.Agents.Kilo;
using RedStar.Base.ModelListing;

namespace RedStar.UnitTest;

public class KiloTests
{
    [Fact]
    public void ApplyOverrides_RoutesEndpointApiKeyAndModel_ToKiloSection_LeavingOthersUntouched()
    {
        var options = new RedStarOptions { Agents = new AgentsOptions { Kilo = new KiloAgentOptions { OrganizationId = "org-1" } } };

        var result = options.ApplyOverrides(
            agent: AgentNames.Kilo, baseUrl: "https://kilo.example/v1", apiKey: "kilo-key", defaultModel: "kilo-auto/balanced");

        Assert.Equal("https://kilo.example/v1", result.Agents.Kilo.BaseUrl);
        Assert.Equal("kilo-key", result.Agents.Kilo.ApiKey);
        Assert.Equal("kilo-auto/balanced", result.Agents.Kilo.DefaultModel);
        Assert.Equal("org-1", result.Agents.Kilo.OrganizationId);
        Assert.Equal(options.Agents.OpenRouter, result.Agents.OpenRouter);
        Assert.Equal(options.Agents.LMStudio, result.Agents.LMStudio);
    }

    [Fact]
    public void ApplyOverrides_ForAnotherAgent_LeavesKiloUntouched()
    {
        var options = new RedStarOptions();

        var result = options.ApplyOverrides(agent: AgentNames.OpenRouter, apiKey: "sk-or", defaultModel: "openai/gpt-4o-mini");

        Assert.Equal(options.Agents.Kilo, result.Agents.Kilo);
    }

    [Fact]
    public void Defaults_PointAtTheGateway_WithTheFreeAutoModel_AndNoKey()
    {
        var kilo = new RedStarOptions().Agents.Kilo;

        Assert.Equal("https://ai-gateway.kilo.ai/api/v1", kilo.BaseUrl);
        Assert.Equal("kilo-auto/free", kilo.DefaultModel);
        Assert.Equal("", kilo.ApiKey);
        Assert.Equal("", kilo.OrganizationId);
    }

    [Fact]
    public void GetHeaders_SendsOrganizationId_OnlyWhenSet()
    {
        Assert.Empty(KiloHeaders.GetHeaders(new KiloAgentOptions()));
        Assert.Empty(KiloHeaders.GetHeaders(new KiloAgentOptions { OrganizationId = "  " }));

        var header = Assert.Single(KiloHeaders.GetHeaders(new KiloAgentOptions { OrganizationId = " org-1 " }));
        Assert.Equal(KiloHeaders.OrganizationIdHeader, header.Key);
        Assert.Equal("org-1", header.Value);
    }

    [Fact]
    public async Task Create_WithoutApiKey_BuildsAgent_AndSendsNoAuthorizationHeader_ThroughConditionalAuthHandler()
    {
        // Free models work anonymously: no key must not throw (unlike OpenRouter), and the placeholder credential
        // the OpenAI SDK requires must be stripped before it reaches the wire.
        var capture = new CapturingHandler();
        using var http = new HttpClient(new ConditionalAuthHandler { InnerHandler = capture });

        var agent = KiloAgentFactory.Create(http, new RedStarOptions(), "kilo-auto/free", "be terse");
        await agent.RunAsync("hi");

        var request = Assert.IsType<HttpRequestMessage>(capture.LastRequest);
        Assert.Equal("https://ai-gateway.kilo.ai/api/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Null(request.Headers.Authorization);
        Assert.False(request.Headers.Contains(KiloHeaders.OrganizationIdHeader));
    }

    [Fact]
    public async Task Create_WithApiKeyAndOrganization_SendsBearerKeyAndOrganizationHeader_OnTheWire()
    {
        var capture = new CapturingHandler();
        using var http = new HttpClient(new ConditionalAuthHandler { InnerHandler = capture });
        var options = new RedStarOptions
        {
            Agents = new AgentsOptions { Kilo = new KiloAgentOptions { ApiKey = "kilo-key", OrganizationId = "org-1" } },
        };

        var agent = KiloAgentFactory.Create(http, options, "anthropic/claude-sonnet-4.5");
        await agent.RunAsync("hi");

        var request = capture.LastRequest!;
        Assert.Equal("Bearer kilo-key", request.Headers.Authorization!.ToString());
        Assert.Equal("org-1", Assert.Single(request.Headers.GetValues(KiloHeaders.OrganizationIdHeader)));
    }

    [Fact]
    public void Create_RejectsBlankModel()
    {
        using var http = new HttpClient();

        Assert.ThrowsAny<ArgumentException>(() => KiloAgentFactory.Create(http, new RedStarOptions(), ""));
    }

    [Fact]
    public async Task ModelsClient_ListsEveryModelAsLoaded_WithContextLength_AndNoAuthWithoutKey()
    {
        var capture = new CapturingHandler("""
            {"data":[{"id":"kilo-auto/free","name":"Auto (free)","context_length":131072},
                     {"id":"anthropic/claude-sonnet-4.5","context_length":null}]}
            """);
        using var http = new HttpClient(capture);

        var models = await new KiloModelsClient(http, new RedStarOptions()).ListAsync();

        Assert.Equal(["kilo-auto/free", "anthropic/claude-sonnet-4.5"], models.Select(m => m.Id));
        Assert.All(models, m => Assert.True(m.Loaded));
        Assert.Equal(131072, models[0].MaxContextLength);
        Assert.Null(models[1].MaxContextLength);
        Assert.Equal("https://ai-gateway.kilo.ai/api/v1/models", capture.LastRequest!.RequestUri!.ToString());
        Assert.Null(capture.LastRequest.Headers.Authorization);
    }

    [Fact]
    public async Task ModelsClient_SendsBearerKey_WhenConfigured()
    {
        var capture = new CapturingHandler("""{"data":[]}""");
        using var http = new HttpClient(capture);
        var options = new RedStarOptions().ApplyOverrides(agent: AgentNames.Kilo, apiKey: "kilo-key");

        Assert.Empty(await new KiloModelsClient(http, options).ListAsync());
        Assert.Equal("Bearer kilo-key", capture.LastRequest!.Headers.Authorization!.ToString());
    }

    [Fact]
    public void ResolveApiKey_PrefersConfiguredKey_ThenTheNamedVariable_AndReadsNoVariableByDefault()
    {
        var environment = new Dictionary<string, string?> { ["MY_KILO_PAT"] = " kilo-env-key " };
        string? Lookup(string name) => environment.GetValueOrDefault(name);

        Assert.Equal("", new KiloAgentOptions().ApiKeyEnvironmentVariable);
        Assert.Null(KiloHeaders.ResolveApiKey(new KiloAgentOptions(), _ => "must-not-be-read"));
        Assert.Equal("kilo-env-key", KiloHeaders.ResolveApiKey(new KiloAgentOptions { ApiKeyEnvironmentVariable = "MY_KILO_PAT" }, Lookup));
        Assert.Equal("kilo-config", KiloHeaders.ResolveApiKey(
            new KiloAgentOptions { ApiKey = "kilo-config", ApiKeyEnvironmentVariable = "MY_KILO_PAT" }, Lookup));
        Assert.Null(KiloHeaders.ResolveApiKey(new KiloAgentOptions { ApiKeyEnvironmentVariable = "UNSET" }, Lookup));
    }

    [Fact]
    public async Task Create_And_ModelsClient_SendTheKeyFromTheNamedVariable_OnTheWire()
    {
        var options = new RedStarOptions
        {
            Agents = new AgentsOptions { Kilo = new KiloAgentOptions { ApiKeyEnvironmentVariable = "MY_KILO_PAT" } },
        };
        Func<string, string?> lookup = name => name == "MY_KILO_PAT" ? "kilo-env-key" : null;

        var chat = new CapturingHandler();
        using (var http = new HttpClient(new ConditionalAuthHandler { InnerHandler = chat }))
        {
            await KiloAgentFactory.Create(http, options, "kilo-auto/free", getEnvironmentVariable: lookup).RunAsync("hi");
        }

        var models = new CapturingHandler("""{"data":[]}""");
        using (var http = new HttpClient(models))
        {
            await new KiloModelsClient(http, options, lookup).ListAsync();
        }

        Assert.Equal("Bearer kilo-env-key", chat.LastRequest!.Headers.Authorization!.ToString());
        Assert.Equal("Bearer kilo-env-key", models.LastRequest!.Headers.Authorization!.ToString());
    }

    [Fact]
    public void AgentsOptions_ListKeyVariables_AndEveryResolvedKey_ForHostsToHide()
    {
        var agents = new AgentsOptions
        {
            OpenRouter = new OpenRouterAgentOptions { ApiKey = "or-key" },
            Kilo = new KiloAgentOptions { ApiKeyEnvironmentVariable = " MY_KILO_PAT " },
            IBMBob = new IBMBobAgentOptions { ApiKeyEnvironmentVariable = "IBM_BOB_API_KEY" },
            GoogleAI = new GoogleAIAgentOptions { ApiKey = "or-key" },
        };
        Func<string, string?> lookup = name => name switch
        {
            "MY_KILO_PAT" => "kilo-env-key",
            _ => null,
        };

        Assert.Equal(["IBM_BOB_API_KEY", "MY_KILO_PAT"], agents.GetApiKeyEnvironmentVariables());
        Assert.Equal(["or-key", "kilo-env-key"], agents.GetResolvedApiKeys(lookup));
        Assert.Empty(new AgentsOptions { IBMBob = new IBMBobAgentOptions { ApiKeyEnvironmentVariable = "" } }.GetResolvedApiKeys(_ => null));
    }

    [Fact]
    public void ResponseExtractor_IsANoOp()
    {
        var extractor = new KiloAgentResponseExtractor();
        var update = new Microsoft.Agents.AI.AgentResponseUpdate();

        Assert.Null(extractor.TryGetToolStatus(update));
        Assert.Null(extractor.TryGetWebSearchResults(update));
    }

    private sealed class CapturingHandler(string? body = null) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            var json = body ?? """
                {"id":"x","object":"chat.completion","created":1,"model":"m",
                 "choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"hello"}}]}
                """;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }
}
