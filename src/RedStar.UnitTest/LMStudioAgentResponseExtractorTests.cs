using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

using RedStar.Base.Agents.LMStudio;

namespace RedStar.UnitTest;

public class LMStudioAgentResponseExtractorTests
{
    private static readonly LMStudioAgentResponseExtractor Extractor = new();

    [Fact]
    public void TryGetToolStatus_AlwaysReturnsNull() =>
        Assert.Null(Extractor.TryGetToolStatus(new AgentResponseUpdate()));

    [Fact]
    public void TryGetWebSearchResults_AlwaysReturnsNull() =>
        Assert.Null(Extractor.TryGetWebSearchResults(new AgentResponseUpdate()));

    [Fact]
    public void TryGetToolStatus_Throws_WhenUpdateIsNull() =>
        Assert.Throws<ArgumentNullException>(() => Extractor.TryGetToolStatus(null!));

    [Fact]
    public void TryGetWebSearchResults_Throws_WhenUpdateIsNull() =>
        Assert.Throws<ArgumentNullException>(() => Extractor.TryGetWebSearchResults(null!));

    private static AgentResponseUpdate Wrap(string json) =>
        new() { RawRepresentation = new ChatResponseUpdate(ChatRole.Assistant, (string?)null) { RawRepresentation = json } };

    [Fact]
    public void TryGetToolStatus_LabelsToolCallStart_WithPluginId() =>
        Assert.Equal("Running: firecrawl_scrape (mcp/firecrawl)", Extractor.TryGetToolStatus(Wrap(
            """{"type":"tool_call.start","tool":"firecrawl_scrape","provider_info":{"type":"plugin","plugin_id":"mcp/firecrawl"}}""")));

    [Fact]
    public void TryGetToolStatus_LabelsToolCallStart_WithEphemeralServerLabel() =>
        Assert.Equal("Running: model_search (huggingface)", Extractor.TryGetToolStatus(Wrap(
            """{"type":"tool_call.start","tool":"model_search","provider_info":{"type":"ephemeral_mcp","server_label":"huggingface"}}""")));

    [Fact]
    public void TryGetToolStatus_LabelsToolCallStart_WithoutProvider() =>
        Assert.Equal("Running: t", Extractor.TryGetToolStatus(Wrap("""{"type":"tool_call.start","tool":"t"}""")));

    [Fact]
    public void TryGetToolStatus_LabelsToolCallSuccess() =>
        Assert.Equal("Done: t", Extractor.TryGetToolStatus(Wrap("""{"type":"tool_call.success","tool":"t","output":"x"}""")));

    [Fact]
    public void TryGetToolStatus_LabelsToolCallFailure() =>
        Assert.Equal("Failed: t - bad args", Extractor.TryGetToolStatus(Wrap(
            """{"type":"tool_call.failure","reason":"bad args","metadata":{"type":"invalid_arguments","tool_name":"t"}}""")));

    [Theory]
    [InlineData("""{"type":"tool_call.arguments","tool":"t","arguments":{}}""")]
    [InlineData("""{"type":"message.delta","content":"x"}""")]
    [InlineData("""{"type":"chat.end"}""")]
    [InlineData("not json")]
    public void TryGetToolStatus_ReturnsNull_ForNonLabelEvents(string json) =>
        Assert.Null(Extractor.TryGetToolStatus(Wrap(json)));

    [Fact]
    public void TryGetToolStatus_ReturnsNull_ForOpenAiSdkRawObjects() =>
        Assert.Null(Extractor.TryGetToolStatus(new AgentResponseUpdate
        {
            RawRepresentation = new ChatResponseUpdate(ChatRole.Assistant, "hi") { RawRepresentation = new object() },
        }));
}
