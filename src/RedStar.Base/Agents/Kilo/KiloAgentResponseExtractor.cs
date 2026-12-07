using Microsoft.Agents.AI;

namespace RedStar.Base.Agents.Kilo;

/// <summary>
/// <see cref="IAgentResponseExtractor"/> for Kilo-backed agents. Kilo Gateway's OpenAI-compatible streaming
/// carries no custom side-channel SSE events, so there is nothing to unwrap -- both methods always return
/// null, same as <see cref="RedStar.Base.Agents.OpenRouter.OpenRouterAgentResponseExtractor"/>.
/// </summary>
public sealed class KiloAgentResponseExtractor : IAgentResponseExtractor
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
