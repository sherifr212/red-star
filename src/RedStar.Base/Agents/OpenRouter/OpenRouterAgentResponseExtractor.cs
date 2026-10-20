using Microsoft.Agents.AI;

namespace RedStar.Base.Agents.OpenRouter;

/// <summary>
/// <see cref="IAgentResponseExtractor"/> implementation for OpenRouter-backed agents (see
/// <see cref="OpenRouterAgentFactory.Create"/>). OpenRouter's OpenAI-compatible streaming carries no custom
/// side-channel SSE events, so there is nothing to unwrap -- both methods always return null, same as
/// <see cref="RedStar.Base.Agents.LMStudio.LMStudioAgentResponseExtractor"/>.
/// </summary>
public sealed class OpenRouterAgentResponseExtractor : IAgentResponseExtractor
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