using System.Net;
using System.Text.Json.Nodes;

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

using RedStar.Base;
using RedStar.Base.Agents.LMStudio;
using RedStar.UnitTest.Fakes;

namespace RedStar.UnitTest;

public class LMStudioNativeChatClientTests
{
    private static readonly Uri Endpoint = new("http://127.0.0.1:1234/api/v1/chat");

    private const string Start = """{"type":"chat.start","model_instance_id":"m"}""";
    private const string End1 = """{"type":"chat.end","result":{"model_instance_id":"m","output":[],"stats":{"input_tokens":10,"total_output_tokens":5},"response_id":"resp_1"}}""";

    private static LMStudioNativeChatClient NewClient(
        ScriptedSseHandler handler, string? apiKey = "sk-lm-test", params string[] plugins) =>
        new(new HttpClient(handler), Endpoint, apiKey, "my-model", plugins.Length == 0 ? ["mcp/firecrawl"] : plugins);

    private static async Task<List<ChatResponseUpdate>> CollectAsync(
        LMStudioNativeChatClient client, string text, ChatOptions? options = null)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, text)], options))
        {
            updates.Add(u);
        }

        return updates;
    }

    private static JsonObject Body(ScriptedSseHandler handler, int index = 0) =>
        JsonNode.Parse(handler.Requests[index].Body!)!.AsObject();

    [Fact]
    public async Task SendsNativeChatRequest_WithPluginsStreamAndBearerToken()
    {
        var handler = new ScriptedSseHandler().EnqueueSse(ScriptedSseHandler.Sse(("chat.end", End1)));
        var client = NewClient(handler, plugins: ["mcp/firecrawl", "mcp/playwright"]);

        await CollectAsync(client, "hello");

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(Endpoint, request.Uri);
        Assert.Equal("Bearer sk-lm-test", request.Authorization);

        var body = Body(handler);
        Assert.Equal("my-model", body["model"]!.GetValue<string>());
        Assert.Equal("hello", body["input"]!.GetValue<string>());
        Assert.True(body["stream"]!.GetValue<bool>());
        Assert.Equal(["mcp/firecrawl", "mcp/playwright"], body["integrations"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task NeverSendsContextLength_BecauseLmStudioTreatsItAsALoadParameter()
    {
        var handler = new ScriptedSseHandler().EnqueueSse(ScriptedSseHandler.Sse(("chat.end", End1)));

        await CollectAsync(NewClient(handler), "hello");

        Assert.False(Body(handler).ContainsKey("context_length"));
    }

    [Fact]
    public async Task OmitsAuthorizationHeader_WhenNoApiKey()
    {
        var handler = new ScriptedSseHandler().EnqueueSse(ScriptedSseHandler.Sse(("chat.end", End1)));

        await CollectAsync(NewClient(handler, apiKey: ""), "hello");

        Assert.Null(handler.Requests[0].Authorization);
    }

    [Fact]
    public async Task FirstTurn_SendsInstructionsAsSystemPrompt_AndNoPreviousResponseId()
    {
        var handler = new ScriptedSseHandler().EnqueueSse(ScriptedSseHandler.Sse(("chat.end", End1)));

        await CollectAsync(NewClient(handler), "hello", new ChatOptions { Instructions = "be terse" });

        var body = Body(handler);
        Assert.Equal("be terse", body["system_prompt"]!.GetValue<string>());
        Assert.False(body.ContainsKey("previous_response_id"));
    }

    [Fact]
    public async Task SecondTurn_ChainsPreviousResponseId_AndDoesNotResendSystemPromptOrHistory()
    {
        var handler = new ScriptedSseHandler()
            .EnqueueSse(ScriptedSseHandler.Sse(("chat.end", End1)))
            .EnqueueSse(ScriptedSseHandler.Sse(("chat.end", End1.Replace("resp_1", "resp_2"))));
        var client = NewClient(handler);
        var options = new ChatOptions { Instructions = "be terse" };

        await CollectAsync(client, "first", options);
        Assert.Equal("resp_1", client.PreviousResponseId);

        // The framework hands the client the whole history every call; only the newest user message may be sent.
        await foreach (var _ in client.GetStreamingResponseAsync(
            [new(ChatRole.User, "first"), new(ChatRole.Assistant, "answer"), new(ChatRole.User, "second")], options))
        {
        }

        var second = Body(handler, 1);
        Assert.Equal("second", second["input"]!.GetValue<string>());
        Assert.Equal("resp_1", second["previous_response_id"]!.GetValue<string>());
        Assert.False(second.ContainsKey("system_prompt"));
        Assert.Equal("resp_2", client.PreviousResponseId);
    }

    [Fact]
    public async Task MapsSamplingOptions()
    {
        var handler = new ScriptedSseHandler().EnqueueSse(ScriptedSseHandler.Sse(("chat.end", End1)));

        await CollectAsync(NewClient(handler), "hi", new ChatOptions { Temperature = 0.2f, TopP = 0.9f, MaxOutputTokens = 256 });

        var body = Body(handler);
        Assert.Equal(0.2, body["temperature"]!.GetValue<float>(), 3);
        Assert.Equal(0.9, body["top_p"]!.GetValue<float>(), 3);
        Assert.Equal(256, body["max_output_tokens"]!.GetValue<int>());
    }

    [Fact]
    public async Task ImageContent_IsSentAsInputItemArray()
    {
        var handler = new ScriptedSseHandler().EnqueueSse(ScriptedSseHandler.Sse(("chat.end", End1)));
        var message = new ChatMessage(ChatRole.User,
        [
            new TextContent("what is this?"),
            new DataContent("data:image/png;base64,AAAA", "image/png"),
        ]);

        await foreach (var _ in NewClient(handler).GetStreamingResponseAsync([message]))
        {
        }

        var input = Body(handler)["input"]!.AsArray();
        Assert.Equal("text", input[0]!["type"]!.GetValue<string>());
        Assert.Equal("what is this?", input[0]!["content"]!.GetValue<string>());
        Assert.Equal("image", input[1]!["type"]!.GetValue<string>());
        Assert.Equal("data:image/png;base64,AAAA", input[1]!["data_url"]!.GetValue<string>());
    }

    [Fact]
    public async Task StreamsReasoningTextToolEventsAndUsage_InOrder()
    {
        const string toolStart = """{"type":"tool_call.start","tool":"firecrawl_scrape","provider_info":{"type":"plugin","plugin_id":"mcp/firecrawl"}}""";
        const string toolOk = """{"type":"tool_call.success","tool":"firecrawl_scrape","arguments":{},"output":"x","provider_info":{"type":"plugin","plugin_id":"mcp/firecrawl"}}""";
        var sse = ScriptedSseHandler.Sse(
            ("chat.start", Start),
            ("prompt_processing.start", """{"type":"prompt_processing.start"}"""),
            ("reasoning.start", """{"type":"reasoning.start"}"""),
            ("reasoning.delta", """{"type":"reasoning.delta","content":"think"}"""),
            ("tool_call.start", toolStart),
            ("tool_call.arguments", """{"type":"tool_call.arguments","tool":"firecrawl_scrape","arguments":{}}"""),
            ("tool_call.success", toolOk),
            ("message.delta", """{"type":"message.delta","content":"Hel"}"""),
            ("message.delta", """{"type":"message.delta","content":"lo"}"""),
            ("chat.end", End1));
        var handler = new ScriptedSseHandler().EnqueueSse(sse);

        var updates = await CollectAsync(NewClient(handler), "hi");

        Assert.Equal(
            ["reasoning", "tool_call.start", "tool_call.arguments", "tool_call.success", "text", "text", "usage"],
            updates.Select(Classify));
        Assert.Equal("think", updates[0].Contents.OfType<TextReasoningContent>().Single().Text);
        Assert.Equal("Hello", string.Concat(updates.Where(u => Classify(u) == "text").Select(u => u.Text)));
        Assert.Equal(toolStart, updates[1].RawRepresentation);

        var usage = updates[^1].Contents.OfType<UsageContent>().Single().Details;
        Assert.Equal(5, usage.OutputTokenCount);
        Assert.Equal(10, usage.InputTokenCount);
        Assert.Equal("resp_1", updates[^1].ResponseId);
    }

    private static string Classify(ChatResponseUpdate u)
    {
        if (u.Contents.OfType<TextReasoningContent>().Any()) return "reasoning";
        if (u.Contents.OfType<UsageContent>().Any()) return "usage";
        if (u.Contents.OfType<TextContent>().Any()) return "text";
        return LMStudioStreamEvent.TryParse(u.RawRepresentation as string)?.Type ?? "?";
    }

    [Fact]
    public async Task ToleratesCrLfLinesCommentsAndUnknownEvents()
    {
        var sse = "event: chat.start\r\ndata: " + Start + "\r\n\r\n"
            + ": keep-alive\n\n"
            + "event: future.thing\ndata: {\"type\":\"future.thing\"}\n\n"
            + "event: message.delta\r\ndata: {\"type\":\"message.delta\",\"content\":\"ok\"}\r\n\r\n";
        var handler = new ScriptedSseHandler().EnqueueSse(sse);

        var updates = await CollectAsync(NewClient(handler), "hi");

        Assert.Equal("ok", Assert.Single(updates).Text);
    }

    [Fact]
    public async Task ErrorEventWithNoText_Throws()
    {
        var sse = ScriptedSseHandler.Sse(("error", """{"type":"error","error":{"type":"x","message":"model crashed"}}"""));
        var handler = new ScriptedSseHandler().EnqueueSse(sse);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CollectAsync(NewClient(handler), "hi"));

        Assert.Contains("model crashed", ex.Message);
    }

    [Fact]
    public async Task ErrorEventAfterPartialText_KeepsThePartialAnswer()
    {
        var sse = ScriptedSseHandler.Sse(
            ("message.delta", """{"type":"message.delta","content":"partial"}"""),
            ("error", """{"type":"error","error":{"type":"x","message":"late"}}"""),
            ("chat.end", End1));
        var handler = new ScriptedSseHandler().EnqueueSse(sse);

        var updates = await CollectAsync(NewClient(handler), "hi");

        Assert.Contains(updates, u => u.Text == "partial");
    }

    [Fact]
    public async Task HttpError_ThrowsWithStatusAndServerMessage()
    {
        var handler = new ScriptedSseHandler().EnqueueError(HttpStatusCode.BadRequest,
            """{"error":{"message":"Permission denied to use plugin 'mcp/x'.","param":"integrations"}}""");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => CollectAsync(NewClient(handler), "hi"));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Contains("Permission denied to use plugin", ex.Message);
    }

    [Fact]
    public async Task FailedTurn_DoesNotAdvancePreviousResponseId()
    {
        var handler = new ScriptedSseHandler().EnqueueError(HttpStatusCode.InternalServerError, "{}");
        var client = NewClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => CollectAsync(client, "hi"));

        Assert.Null(client.PreviousResponseId);
    }

    [Fact]
    public async Task NoUserMessage_Throws()
    {
        var client = NewClient(new ScriptedSseHandler());

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.Assistant, "x")]))
            {
            }
        });
    }

    [Fact]
    public async Task EmptyUserMessage_Throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => CollectAsync(NewClient(new ScriptedSseHandler()), ""));
    }

    [Fact]
    public async Task GetResponseAsync_AggregatesStreamedText()
    {
        var sse = ScriptedSseHandler.Sse(
            ("message.delta", """{"type":"message.delta","content":"Hel"}"""),
            ("message.delta", """{"type":"message.delta","content":"lo"}"""),
            ("chat.end", End1));
        var client = NewClient(new ScriptedSseHandler().EnqueueSse(sse));

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("Hello", response.Text);
    }

    [Fact]
    public void Constructor_ValidatesArguments()
    {
        var http = new HttpClient();
        Assert.Throws<ArgumentNullException>(() => new LMStudioNativeChatClient(null!, Endpoint, "k", "m", []));
        Assert.Throws<ArgumentNullException>(() => new LMStudioNativeChatClient(http, null!, "k", "m", []));
        Assert.Throws<ArgumentException>(() => new LMStudioNativeChatClient(http, Endpoint, "k", "", []));
        Assert.Throws<ArgumentNullException>(() => new LMStudioNativeChatClient(http, Endpoint, "k", "m", null!));
    }

    [Fact]
    public async Task WorksThroughAgentAndChatSession_EndToEnd()
    {
        var sse = ScriptedSseHandler.Sse(
            ("tool_call.start", """{"type":"tool_call.start","tool":"firecrawl_scrape","provider_info":{"type":"plugin","plugin_id":"mcp/firecrawl"}}"""),
            ("message.delta", """{"type":"message.delta","content":"The title is Example."}"""),
            ("chat.end", End1));
        var handler = new ScriptedSseHandler().EnqueueSse(sse);
        var options = new RedStarOptions
        {
            Agents = new AgentsOptions
            {
                LMStudio = new LMStudioAgentOptions { BaseUrl = "http://127.0.0.1:1234/v1", ApiKey = "sk-lm-test" },
            },
        };
        var agent = LMStudioAgentFactory.Create(new HttpClient(handler), options, "my-model", "be terse", ["mcp/firecrawl"]);
        var session = new ChatSession(agent);
        var labels = new List<string?>();
        var extractor = new LMStudioAgentResponseExtractor();

        var answer = new System.Text.StringBuilder();
        await session.SendAsync("scrape example.com", onTextChunk: c => answer.Append(c), onUpdate: u => labels.Add(extractor.TryGetToolStatus(u)));

        Assert.Equal("The title is Example.", answer.ToString());
        Assert.Contains("Running: firecrawl_scrape (mcp/firecrawl)", labels);
        Assert.EndsWith("/api/v1/chat", handler.Requests[0].Uri!.ToString());
        Assert.Equal("be terse", Body(handler)["system_prompt"]!.GetValue<string>());
    }
}
