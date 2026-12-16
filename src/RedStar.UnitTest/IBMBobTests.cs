using System.Net;
using System.Text;

using RedStar.Base;
using RedStar.Base.Agents.IBMBob;

namespace RedStar.UnitTest;

public class IBMBobTests
{
    private const string FakeKey = "bob-test-key";

    // Every test passes its own lookup, so none reads the real IBM_BOB_API_KEY of the machine running the tests.
    private static readonly Func<string, string?> NoEnvironment = _ => null;

    private static RedStarOptions WithBob(IBMBobAgentOptions bob) => new() { Agents = new AgentsOptions { IBMBob = bob } };

    [Fact]
    public void Defaults_PointAtTheUsEastInferenceApi_ReadTheKeyFromIbmBobApiKey_AndHoldNoKey()
    {
        var bob = new RedStarOptions().Agents.IBMBob;

        Assert.Equal("https://api.us-east.bob.ibm.com/inference/v1", bob.BaseUrl);
        Assert.Equal("", bob.ApiKey);
        Assert.Equal("IBM_BOB_API_KEY", bob.ApiKeyEnvironmentVariable);
        Assert.Equal("premium", bob.DefaultModel);
        Assert.Equal("", bob.TeamId);
        Assert.Equal("", bob.InstanceId);
    }

    [Fact]
    public void ApplyOverrides_RoutesEndpointApiKeyAndModel_ToIBMBobSection_LeavingOthersUntouched()
    {
        var options = WithBob(new IBMBobAgentOptions { TeamId = "team-1" });

        var result = options.ApplyOverrides(
            agent: "ibmbob", baseUrl: "https://bob.example/inference/v1", apiKey: FakeKey, defaultModel: "openai/gpt-oss-20b");

        Assert.Equal("https://bob.example/inference/v1", result.Agents.IBMBob.BaseUrl);
        Assert.Equal(FakeKey, result.Agents.IBMBob.ApiKey);
        Assert.Equal("openai/gpt-oss-20b", result.Agents.IBMBob.DefaultModel);
        Assert.Equal("team-1", result.Agents.IBMBob.TeamId);
        Assert.Equal(options.Agents.Kilo, result.Agents.Kilo);
        Assert.Equal(options.Agents.Unsloth, result.Agents.Unsloth);
    }

    [Fact]
    public void ApplyOverrides_ForAnotherAgent_LeavesIBMBobUntouched()
    {
        var options = new RedStarOptions();

        var result = options.ApplyOverrides(agent: AgentNames.Kilo, apiKey: "kilo-key");

        Assert.Equal(options.Agents.IBMBob, result.Agents.IBMBob);
    }

    [Fact]
    public void ResolveApiKey_PrefersConfiguredKey_ThenTheNamedEnvironmentVariable()
    {
        var lookups = new List<string>();
        string? Lookup(string name)
        {
            lookups.Add(name);
            return name == "MY_BOB_KEY" ? "  from-env  " : null;
        }

        Assert.Equal(FakeKey, IBMBobHeaders.ResolveApiKey(new IBMBobAgentOptions { ApiKey = FakeKey }, Lookup));
        Assert.Empty(lookups);

        Assert.Equal("from-env", IBMBobHeaders.ResolveApiKey(new IBMBobAgentOptions { ApiKeyEnvironmentVariable = "MY_BOB_KEY" }, Lookup));
        Assert.Null(IBMBobHeaders.ResolveApiKey(new IBMBobAgentOptions(), Lookup));
        Assert.Equal(["MY_BOB_KEY", "IBM_BOB_API_KEY"], lookups);

        Assert.Null(IBMBobHeaders.ResolveApiKey(new IBMBobAgentOptions { ApiKeyEnvironmentVariable = "" }, _ => "ignored"));
    }

    [Fact]
    public void GetRoutingHeaders_SendsTeamAndInstance_OnlyWhenSet()
    {
        Assert.Empty(IBMBobHeaders.GetRoutingHeaders(new IBMBobAgentOptions { TeamId = " " }));

        var headers = IBMBobHeaders.GetRoutingHeaders(new IBMBobAgentOptions { TeamId = " team-1 ", InstanceId = "inst-1" });

        Assert.Equal(
            [new(IBMBobHeaders.TeamIdHeader, "team-1"), new(IBMBobHeaders.InstanceIdHeader, "inst-1")],
            headers);
    }

    [Fact]
    public void Create_WithoutAnyKey_Throws_AndNamesTheVariable_WithoutEchoingAnything()
    {
        using var http = new HttpClient();

        var ex = Assert.Throws<InvalidOperationException>(
            () => IBMBobAgentFactory.Create(http, new RedStarOptions(), "premium", getEnvironmentVariable: NoEnvironment));

        Assert.Contains("IBM_BOB_API_KEY", ex.Message);
    }

    [Fact]
    public void Create_RejectsBlankModel()
    {
        using var http = new HttpClient();

        Assert.ThrowsAny<ArgumentException>(
            () => IBMBobAgentFactory.Create(http, WithBob(new IBMBobAgentOptions { ApiKey = FakeKey }), ""));
    }

    [Fact]
    public async Task Create_SendsApikeyScheme_NotBearer_AndRoutingHeaders_ToChatCompletions()
    {
        var capture = new CapturingHandler();
        using var http = new HttpClient(capture);
        var options = WithBob(new IBMBobAgentOptions { ApiKey = FakeKey, TeamId = "team-1", InstanceId = "inst-1" });

        var agent = IBMBobAgentFactory.Create(http, options, "premium", "be terse");
        await agent.RunAsync("hi");

        var request = capture.LastRequest!;
        Assert.Equal("https://api.us-east.bob.ibm.com/inference/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Equal($"Apikey {FakeKey}", Assert.Single(request.Headers.GetValues("Authorization")));
        Assert.Equal("team-1", Assert.Single(request.Headers.GetValues(IBMBobHeaders.TeamIdHeader)));
        Assert.Equal("inst-1", Assert.Single(request.Headers.GetValues(IBMBobHeaders.InstanceIdHeader)));
        Assert.Contains("\"include_usage\":true", capture.LastBody);
    }

    [Fact]
    public async Task Create_ReadsTheKeyFromTheEnvironmentVariable_WhenNoneIsConfigured()
    {
        var capture = new CapturingHandler();
        using var http = new HttpClient(capture);

        var agent = IBMBobAgentFactory.Create(http, new RedStarOptions(), "premium",
            getEnvironmentVariable: name => name == "IBM_BOB_API_KEY" ? "env-key" : null);
        await agent.RunAsync("hi");

        Assert.Equal("Apikey env-key", Assert.Single(capture.LastRequest!.Headers.GetValues("Authorization")));
        Assert.False(capture.LastRequest.Headers.Contains(IBMBobHeaders.TeamIdHeader));
    }

    [Fact]
    public async Task ModelsClient_ListsChatAliases_FromModelInfo_DroppingHiddenAndCompletionOnlyRoutes()
    {
        var capture = new CapturingHandler("""
            {"data":[
              {"model_name":"premium","model_info":{"mode":"chat","max_input_tokens":200000}},
              {"model_name":"openai/gpt-oss-20b","model_info":{"max_input_tokens":131072,"exposed":true}},
              {"model_name":"premium","model_info":{"mode":"chat"}},
              {"model_name":"hidden","model_info":{"exposed":false}},
              {"model_name":"legacy","model_info":{"completion_only":true}},
              {"model_name":"embed","model_info":{"mode":"embedding"}},
              {"model_name":"no-info"},
              {"model_info":{"mode":"chat"}}
            ]}
            """);
        using var http = new HttpClient(capture);
        var options = WithBob(new IBMBobAgentOptions { ApiKey = FakeKey, TeamId = "team-1" });

        var models = await new IBMBobModelsClient(http, options).ListAsync();

        Assert.Equal(["premium", "openai/gpt-oss-20b", "embed"], models.Select(m => m.Id));
        Assert.All(models, m => Assert.True(m.Loaded));
        Assert.Equal(200000, models[0].MaxContextLength);
        Assert.Null(models[0].Type);
        Assert.Equal("embeddings", models[2].Type);

        var request = capture.LastRequest!;
        Assert.Equal("https://api.us-east.bob.ibm.com/inference/v1/model/info", request.RequestUri!.ToString());
        Assert.Equal($"Apikey {FakeKey}", Assert.Single(request.Headers.GetValues("Authorization")));
        Assert.Equal("team-1", Assert.Single(request.Headers.GetValues(IBMBobHeaders.TeamIdHeader)));
    }

    /// <summary>
    /// HttpClient sends no User-Agent by default, and Bob's Cloudflare edge blocks requests without one, so the typed
    /// client adds an honest RedStar product token -- but never overrides a User-Agent the host already set.
    /// </summary>
    [Fact]
    public async Task HttpClient_SendsRedStarUserAgent_OnModelListing_UnlessOneIsAlreadySet()
    {
        var capture = new CapturingHandler("""{"data":[]}""");
        var options = WithBob(new IBMBobAgentOptions { ApiKey = FakeKey });

        var bob = new IBMBobHttpClient(new HttpClient(capture));
        await new IBMBobModelsClient(bob.HttpClient, options).ListAsync();

        Assert.StartsWith("RedStar/", IBMBobHeaders.UserAgent);
        Assert.Equal(IBMBobHeaders.UserAgent, capture.LastRequest!.Headers.UserAgent.ToString());

        using var preset = new HttpClient();
        preset.DefaultRequestHeaders.UserAgent.ParseAdd("Host/2.0");
        Assert.Equal("Host/2.0", new IBMBobHttpClient(preset).HttpClient.DefaultRequestHeaders.UserAgent.ToString());
    }

    [Fact]
    public void ModelsClient_WithoutAnyKey_Throws()
    {
        using var http = new HttpClient();

        Assert.Throws<InvalidOperationException>(() => new IBMBobModelsClient(http, new RedStarOptions(), NoEnvironment));
    }

    [Fact]
    public async Task ModelsClient_ReportsACloudflareBlock_AsANetworkProblem_NotAnAuthFailure()
    {
        var capture = new CapturingHandler("<html>Sorry, you have been blocked</html>", HttpStatusCode.Forbidden, "text/html");
        using var http = new HttpClient(capture);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => new IBMBobModelsClient(http, WithBob(new IBMBobAgentOptions { ApiKey = FakeKey })).ListAsync());

        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.Contains("Cloudflare", ex.Message);
        Assert.DoesNotContain(FakeKey, ex.Message);
    }

    [Fact]
    public async Task ModelsClient_PlainForbidden_SurfacesAsTheUsualHttpError()
    {
        var capture = new CapturingHandler("""{"error":"invalid key"}""", HttpStatusCode.Forbidden);
        using var http = new HttpClient(capture);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => new IBMBobModelsClient(http, WithBob(new IBMBobAgentOptions { ApiKey = FakeKey })).ListAsync());

        Assert.DoesNotContain("Cloudflare", ex.Message);
    }

    [Fact]
    public void ResponseExtractor_IsANoOp()
    {
        var extractor = new IBMBobAgentResponseExtractor();
        var update = new Microsoft.Agents.AI.AgentResponseUpdate();

        Assert.Null(extractor.TryGetToolStatus(update));
        Assert.Null(extractor.TryGetWebSearchResults(update));
    }

    private sealed class CapturingHandler(
        string? body = null, HttpStatusCode status = HttpStatusCode.OK, string mediaType = "application/json") : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string LastBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var payload = body ?? """
                {"id":"x","object":"chat.completion","created":1,"model":"m",
                 "choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"hello"}}]}
                """;
            return new HttpResponseMessage(status) { Content = new StringContent(payload, Encoding.UTF8, mediaType) };
        }
    }
}