using RedStar.Base;
using RedStar.Base.Agents.OpenRouter;

namespace RedStar.UnitTest;

public class OpenRouterTests
{
    [Fact]
    public void ApplyOverrides_RoutesApiKeyAndModel_ToOpenRouterSection_LeavingOthersUntouched()
    {
        var options = new RedStarOptions();

        var result = options.ApplyOverrides(
            agent: AgentNames.OpenRouter, apiKey: "sk-or-test", defaultModel: "openai/gpt-4o-mini");

        Assert.Equal("sk-or-test", result.Agents.OpenRouter.ApiKey);
        Assert.Equal("openai/gpt-4o-mini", result.Agents.OpenRouter.DefaultModel);
        Assert.Equal("https://openrouter.ai/api/v1", result.Agents.OpenRouter.BaseUrl);
        Assert.Equal(options.Agents.Unsloth, result.Agents.Unsloth);
        Assert.Equal(options.Agents.LMStudio, result.Agents.LMStudio);
    }

    [Fact]
    public void Defaults_UseOpenRouterAutoModel()
    {
        Assert.Equal("openrouter/auto", new RedStarOptions().Agents.OpenRouter.DefaultModel);
    }

    [Fact]
    public void Create_Throws_WhenApiKeyMissing()
    {
        using var http = new HttpClient();

        Assert.Throws<InvalidOperationException>(
            () => OpenRouterAgentFactory.Create(http, new RedStarOptions(), "openai/gpt-4o-mini"));
    }

    [Fact]
    public void Create_BuildsAgent_WhenApiKeyPresent()
    {
        using var http = new HttpClient();
        var options = new RedStarOptions().ApplyOverrides(agent: AgentNames.OpenRouter, apiKey: "sk-or-test");

        var agent = OpenRouterAgentFactory.Create(http, options, "openai/gpt-4o-mini", "be terse");

        Assert.NotNull(agent);
    }

    [Fact]
    public void GetHeaders_ReturnsAttributionHeaders_FromOptions()
    {
        var headers = OpenRouterAttribution.GetHeaders(new OpenRouterAgentOptions());

        Assert.Contains(headers, h => h.Key == "HTTP-Referer" && h.Value == "https://github.com/sherifr212/red-star");
        Assert.Contains(headers, h => h.Key == "X-OpenRouter-Title" && h.Value == "RedStar");
        Assert.Contains(headers, h => h.Key == "X-OpenRouter-Categories" && h.Value == "cli-agent");
    }

    [Fact]
    public void GetHeaders_ReturnsNothing_WhenAppUrlBlank()
    {
        Assert.Empty(OpenRouterAttribution.GetHeaders(new OpenRouterAgentOptions { AppUrl = "" }));
    }

    [Fact]
    public async Task Create_BuiltAgent_SendsAttributionHeadersAndBearerKey_OnTheWire()
    {
        var handler = new CapturingHandler();
        using var http = new HttpClient(handler);
        var options = new RedStarOptions().ApplyOverrides(agent: AgentNames.OpenRouter, apiKey: "sk-or-test");

        var agent = OpenRouterAgentFactory.Create(http, options, "openai/gpt-4o-mini");
        await agent.RunAsync("hi");

        var request = Assert.IsType<HttpRequestMessage>(handler.LastRequest);
        Assert.Equal("https://openrouter.ai/api/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Equal("Bearer sk-or-test", request.Headers.Authorization!.ToString());
        Assert.Equal("https://github.com/sherifr212/red-star", Assert.Single(request.Headers.GetValues("HTTP-Referer")));
        Assert.Equal("RedStar", Assert.Single(request.Headers.GetValues("X-OpenRouter-Title")));
        Assert.Equal("cli-agent", Assert.Single(request.Headers.GetValues("X-OpenRouter-Categories")));
    }

    [Fact]
    public async Task ModelsClient_SendsAttributionHeaders_OnTheWire()
    {
        var handler = new CapturingHandler("""{"data":[{"id":"openrouter/auto","context_length":2000000}]}""");
        using var http = new HttpClient(handler);
        var options = new RedStarOptions().ApplyOverrides(agent: AgentNames.OpenRouter, apiKey: "sk-or-test");

        var models = await new OpenRouterModelsClient(http, options).ListAsync();

        Assert.Equal("openrouter/auto", Assert.Single(models).Id);
        Assert.Equal("RedStar", Assert.Single(handler.LastRequest!.Headers.GetValues("X-OpenRouter-Title")));
        Assert.Equal("https://github.com/sherifr212/red-star", Assert.Single(handler.LastRequest.Headers.GetValues("HTTP-Referer")));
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

    [Fact]
    public void ModelsClient_Throws_WhenApiKeyMissing()
    {
        using var http = new HttpClient();

        Assert.Throws<InvalidOperationException>(() => new OpenRouterModelsClient(http, new RedStarOptions()));
    }
}