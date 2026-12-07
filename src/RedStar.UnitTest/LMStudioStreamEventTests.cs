using RedStar.Base.Agents.LMStudio;

namespace RedStar.UnitTest;

public class LMStudioStreamEventTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"no":"type"}""")]
    [InlineData("""{"type":5}""")]
    public void TryParse_ReturnsNull_ForNonEvents(string? json) => Assert.Null(LMStudioStreamEvent.TryParse(json));

    [Fact]
    public void TryParse_ReadsDeltaContent()
    {
        var evt = LMStudioStreamEvent.TryParse("""{"type":"message.delta","content":"Hel"}""");

        Assert.Equal("message.delta", evt!.Type);
        Assert.Equal("Hel", evt.Content);
    }

    [Fact]
    public void TryParse_ReadsToolStartWithEphemeralServerLabel()
    {
        var evt = LMStudioStreamEvent.TryParse(
            """{"type":"tool_call.start","tool":"model_search","provider_info":{"type":"ephemeral_mcp","server_label":"huggingface"}}""");

        Assert.Equal("model_search", evt!.Tool);
        Assert.Equal("huggingface", evt.Provider);
    }

    [Fact]
    public void TryParse_ReadsToolSuccessWithPluginId()
    {
        var evt = LMStudioStreamEvent.TryParse(
            """{"type":"tool_call.success","tool":"firecrawl_scrape","arguments":{"url":"x"},"output":"<html/>","provider_info":{"type":"plugin","plugin_id":"mcp/firecrawl"}}""");

        Assert.Equal("firecrawl_scrape", evt!.Tool);
        Assert.Equal("mcp/firecrawl", evt.Provider);
        Assert.Equal("<html/>", evt.Output);
    }

    [Fact]
    public void TryParse_ReadsToolFailureReasonAndToolNameFromMetadata()
    {
        var evt = LMStudioStreamEvent.TryParse(
            """{"type":"tool_call.failure","reason":"bad args","metadata":{"type":"invalid_arguments","tool_name":"scrape"}}""");

        Assert.Equal("bad args", evt!.Reason);
        Assert.Equal("scrape", evt.Tool);
    }

    [Fact]
    public void TryParse_ReadsChatEndResponseIdAndStats()
    {
        var evt = LMStudioStreamEvent.TryParse(
            """{"type":"chat.end","result":{"response_id":"resp_abc","stats":{"input_tokens":646,"total_output_tokens":586}}}""");

        Assert.Equal("resp_abc", evt!.ResponseId);
        Assert.Equal(646, evt.InputTokens);
        Assert.Equal(586, evt.OutputTokens);
    }

    [Fact]
    public void TryParse_ReadsErrorMessage()
    {
        var evt = LMStudioStreamEvent.TryParse("""{"type":"error","error":{"type":"x","message":"boom"}}""");

        Assert.Equal("boom", evt!.ErrorMessage);
    }

    [Fact]
    public void TryParse_AcceptsUnknownEventTypes()
    {
        var evt = LMStudioStreamEvent.TryParse("""{"type":"future.event","whatever":1}""");

        Assert.Equal("future.event", evt!.Type);
    }
}
