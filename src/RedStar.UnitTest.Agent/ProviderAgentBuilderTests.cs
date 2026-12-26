using System.Net;
using System.Text;

using Microsoft.Extensions.Configuration;

using RedStar.Agent.Configuration;
using RedStar.Agent.Runtime;
using RedStar.Base;
using RedStar.Base.Agents.ClaudeCode;
using RedStar.Base.Agents.GoogleAI;
using RedStar.Base.Agents.IBMBob;
using RedStar.Base.Agents.Kilo;
using RedStar.Base.Agents.LMStudio;
using RedStar.Base.Agents.OpenRouter;
using RedStar.Base.ModelListing;
using RedStar.UnitTest.Agent.Fakes;

namespace RedStar.UnitTest.Agent;

[Trait(TestCategories.Name, TestCategories.Configuration)]
public sealed class ProviderAgentBuilderTests
{
    private const string KiloModels = """
        {"data":[{"id":"kilo-auto/free","context_length":131072},{"id":"anthropic/claude-sonnet-4.5","context_length":200000}]}
        """;

    private const string BobModels = """
        {"data":[{"model_name":"premium","model_info":{"mode":"chat","max_input_tokens":200000}},
                 {"model_name":"embed","model_info":{"mode":"embedding"}}]}
        """;

    /// <summary>A fake key the tests set in config, so they never fall back to the machine's IBM_BOB_API_KEY.</summary>
    private const string BobTestKey = "bob-test-key";

    [Fact]
    public async Task IBMBob_ListsModelInfo_AndTalksToBob_WithTheApikeyScheme()
    {
        var gateway = new FakeGateway(BobModels);
        var options = Options(new AgentOverrides(Agent: "IBMBob"), ("RedStar:Agents:IBMBob:ApiKey", BobTestKey));

        var built = await Builder(gateway).BuildAsync(options, "be terse", CancellationToken.None);

        Assert.Equal(AgentNames.IBMBob, built.Provider);
        Assert.Equal("premium", built.Model);
        Assert.Equal("https://api.us-east.bob.ibm.com/inference/v1", built.Endpoint);
        var listing = Assert.Single(gateway.Requests);
        Assert.Equal("https://api.us-east.bob.ibm.com/inference/v1/model/info", listing.RequestUri!.ToString());
        Assert.Equal($"Apikey {BobTestKey}", Assert.Single(listing.Headers.GetValues("Authorization")));

        var response = await built.Agent.RunAsync("hi");

        Assert.Equal("hello", response.Text);
        var chat = gateway.Requests.Last();
        Assert.Equal("https://api.us-east.bob.ibm.com/inference/v1/chat/completions", chat.RequestUri!.ToString());
        Assert.Equal($"Apikey {BobTestKey}", Assert.Single(chat.Headers.GetValues("Authorization")));
        Assert.Contains("\"premium\"", gateway.Bodies.Last());
    }

    [Fact]
    public async Task IBMBob_WithNoKey_FailsBeforeSendingAnything()
    {
        var gateway = new FakeGateway(BobModels);
        var options = Options(
            new AgentOverrides(Agent: "IBMBob"),
            ("RedStar:Agents:IBMBob:ApiKeyEnvironmentVariable", "REDSTAR_TEST_UNSET_BOB_KEY_VARIABLE"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Builder(gateway).BuildAsync(options, "be terse", CancellationToken.None));

        Assert.Contains("REDSTAR_TEST_UNSET_BOB_KEY_VARIABLE", ex.Message);
        Assert.Empty(gateway.Requests);
    }

    [Fact]
    public async Task IBMBob_ModelFlag_MustBeAListedChatModel()
    {
        var options = Options(
            new AgentOverrides(Agent: "IBMBob", Model: "embed"), ("RedStar:Agents:IBMBob:ApiKey", BobTestKey));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Builder(new FakeGateway(BobModels)).BuildAsync(options, "be terse", CancellationToken.None));

        Assert.Contains("embed", ex.Message);
    }

    [Fact]
    public async Task Kilo_ListsModels_AndBuildsAnAgentOnTheConfiguredModel()
    {
        var gateway = new FakeGateway(KiloModels);
        var builder = Builder(gateway);
        var options = Options(new AgentOverrides(Agent: "Kilo"));

        var built = await builder.BuildAsync(options, "be terse", CancellationToken.None);

        Assert.Equal(AgentNames.Kilo, built.Provider);
        Assert.Equal("kilo-auto/free", built.Model);
        Assert.Equal("https://ai-gateway.kilo.ai/api/v1", built.Endpoint);
        Assert.Contains("free models", built.ModelNote);
        Assert.Equal("https://ai-gateway.kilo.ai/api/v1/models", Assert.Single(gateway.Requests).RequestUri!.ToString());
    }

    [Fact]
    public async Task Kilo_BuiltAgent_TalksToTheGateway_WithoutAuthorization_WhenNoKeyIsConfigured()
    {
        var gateway = new FakeGateway(KiloModels);
        var built = await Builder(gateway).BuildAsync(Options(new AgentOverrides(Agent: "Kilo")), "be terse", CancellationToken.None);

        var response = await built.Agent.RunAsync("hi");

        Assert.Equal("hello", response.Text);
        var chat = gateway.Requests.Last();
        Assert.Equal("https://ai-gateway.kilo.ai/api/v1/chat/completions", chat.RequestUri!.ToString());
        Assert.Null(chat.Headers.Authorization);
        Assert.Contains("\"kilo-auto/free\"", gateway.Bodies.Last());
    }

    [Fact]
    public async Task Kilo_ModelFlag_MustBeAListedModel()
    {
        var builder = Builder(new FakeGateway(KiloModels));
        var options = Options(new AgentOverrides(Agent: "Kilo", Model: "no/such-model"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => builder.BuildAsync(options, "be terse", CancellationToken.None));

        Assert.Contains("no/such-model", ex.Message);
    }

    [Fact]
    public async Task Kilo_WithAKey_ReportsNoFreeModelNote()
    {
        var builder = Builder(new FakeGateway(KiloModels));
        var options = Options(new AgentOverrides(Agent: "Kilo", Model: "anthropic/claude-sonnet-4.5"), ("RedStar:Agents:Kilo:ApiKey", "kilo-key"));

        var built = await builder.BuildAsync(options, "be terse", CancellationToken.None);

        Assert.Equal("anthropic/claude-sonnet-4.5", built.Model);
        Assert.DoesNotContain("free models", built.ModelNote ?? "");
    }

    [Fact]
    public async Task DefaultProviderKey_RoutesTheBuilderToKilo()
    {
        var builder = Builder(new FakeGateway(KiloModels));
        var options = Options(new AgentOverrides(), ("TapeAgent:DefaultProvider", "Kilo"));

        var built = await builder.BuildAsync(options, "be terse", CancellationToken.None);

        Assert.Equal(AgentNames.Kilo, built.Provider);
    }

    [Theory]
    [InlineData("haiku", "haiku")]
    [InlineData(null, "(CLI default model)")]
    public async Task ClaudeCode_UsesTheCli_AndMakesNoRequest(string? model, string expectedModel)
    {
        var gateway = new FakeGateway(KiloModels);
        var cli = new FakeClaudeCli(("", "hello"));
        var options = Options(new AgentOverrides(Agent: "ClaudeCode", Model: model), ("RedStar:Agents:ClaudeCode:CliPath", cli.Path));

        var built = await Builder(gateway).BuildAsync(options, "be terse", CancellationToken.None);
        var response = await built.Agent.RunAsync("hi");

        Assert.Equal((AgentNames.ClaudeCode, expectedModel, cli.Path), (built.Provider, built.Model, built.Endpoint));
        Assert.Equal("hello", response.Text);
        Assert.Contains("be terse", Assert.Single(cli.Requests).Request);
        Assert.Empty(gateway.Requests);
    }

    [Theory]
    [InlineData(ClaudeCodeAuthModes.CliLogin, false, null, null)]
    [InlineData(ClaudeCodeAuthModes.CliLogin, false, "some-key", "ANTHROPIC_API_KEY is set")]
    [InlineData(ClaudeCodeAuthModes.CliLogin, true, null, "Bare is on")]
    [InlineData(ClaudeCodeAuthModes.ApiKey, false, null, "billed as API usage")]
    public void ClaudeCode_NotesWhenTheLoginWouldNotBeUsed(string authMode, bool bare, string? ambientKey, string? expected)
    {
        var note = ProviderAgentBuilder.ClaudeAuthNote(new ClaudeCodeAgentOptions { AuthMode = authMode, Bare = bare }, _ => ambientKey);

        if (expected is null)
        {
            Assert.Null(note);
            return;
        }

        Assert.Contains(expected, note);
        Assert.DoesNotContain("some-key", note);
    }

    private static RedStarOptions Options(AgentOverrides overrides, params (string Key, string Value)[] config)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(config.Select(c => new KeyValuePair<string, string?>(c.Key, c.Value)))
            .Build();
        return AgentOptionsFactory.Build(configuration, overrides).Options;
    }

    /// <summary>Only the Kilo and IBM Bob clients are wired to the fake gateway; the others would fail loudly if used.</summary>
    private static ProviderAgentBuilder Builder(FakeGateway gateway) => new(
        new GoogleAIHttpClient(new HttpClient()),
        new LMStudioHttpClient(new HttpClient()),
        new OpenRouterHttpClient(new HttpClient()),
        new KiloHttpClient(new HttpClient(new ConditionalAuthHandler { InnerHandler = gateway })),
        new IBMBobHttpClient(new HttpClient(gateway)));

    private sealed class FakeGateway(string modelsJson) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));

            var path = request.RequestUri!.AbsolutePath;
            var json = path.EndsWith("/models", StringComparison.Ordinal) || path.EndsWith("/model/info", StringComparison.Ordinal)
                ? modelsJson
                : """
                  {"id":"x","object":"chat.completion","created":1,"model":"m",
                   "choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"hello"}}]}
                  """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
