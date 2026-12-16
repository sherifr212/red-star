using Microsoft.Agents.AI;

namespace RedStar.Base.Agents.IBMBob;

/// <summary>
/// <see cref="IAgentResponseExtractor"/> for IBM Bob-backed agents (see <see cref="IBMBobAgentFactory.Create"/>).
/// Bob's inference API streams plain OpenAI chat-completion chunks with no side-channel events, so both methods
/// always return null, same as the OpenRouter and Kilo extractors.
/// </summary>
public sealed class IBMBobAgentResponseExtractor : IAgentResponseExtractor
{
    public string? TryGetToolStatus(AgentResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return null;
    }

    public IReadOnlyList<WebSearchResult>? TryGetWebSearchResults(AgentResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return null;
    }
}
