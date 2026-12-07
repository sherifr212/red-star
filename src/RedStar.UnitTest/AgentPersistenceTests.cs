using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

using RedStar.Base;
using RedStar.Base.Persistence;
using RedStar.UnitTest.Fakes;

namespace RedStar.UnitTest;

public class AgentPersistenceTests
{
    [Fact]
    public void WithInferenceLogging_LeavesProvidersUnset_WhenStoreIsNull()
    {
        var options = new ChatClientAgentOptions().WithInferenceLogging(null);

        Assert.Null(options.AIContextProviders);
    }

    [Fact]
    public void WithInferenceLogging_AddsDbProvider_WhenStoreIsProvided()
    {
        var (store, _) = InMemoryDocumentStore.Create();

        var options = new ChatClientAgentOptions().WithInferenceLogging(store);

        Assert.IsType<DbAIContextProvider>(Assert.Single(options.AIContextProviders!));
    }

    [Fact]
    public async Task DbAIContextProvider_PersistsRequestAndResponse_ForEachTurn()
    {
        var (store, documents) = InMemoryDocumentStore.Create();
        var agent = new ChatClientAgent(
            new FakeChatClient("hello ", "there"),
            new ChatClientAgentOptions { ChatOptions = new ChatOptions { Instructions = "be terse" } }
                .WithInferenceLogging(store));
        var session = new ChatSession(agent);

        await session.SendAsync("hi");

        var request = Assert.Single(documents.OfType<InferenceRequestPart>());
        Assert.Equal(agent.Id, request.AgentId);
        Assert.Contains(request.ContextMessages ?? [], m => m.Text == "hi");

        var response = Assert.Single(documents.OfType<InferenceResponsePart>());
        Assert.Equal(agent.Id, response.AgentId);
        Assert.Null(response.InvokeExceptionType);
    }
}
