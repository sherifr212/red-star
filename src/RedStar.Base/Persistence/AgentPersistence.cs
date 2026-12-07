using Marten;

using Microsoft.Agents.AI;

namespace RedStar.Base.Persistence;

/// <summary>
/// The one place every agent factory attaches database-backed inference logging
/// (<see cref="DbAIContextProvider"/>) to the agent it builds, so all agents log requests/responses the same way.
/// </summary>
public static class AgentPersistence
{
    /// <summary>
    /// Appends a <see cref="DbAIContextProvider"/> over <paramref name="documentStore"/> to
    /// <paramref name="agentOptions"/>' <see cref="ChatClientAgentOptions.AIContextProviders"/>. A <c>null</c>
    /// store means "no database configured" (unit tests, or a host that never registered Marten): the options
    /// are returned untouched and the agent runs without inference logging rather than failing.
    /// </summary>
    public static ChatClientAgentOptions WithInferenceLogging(
        this ChatClientAgentOptions agentOptions, IDocumentStore? documentStore)
    {
        ArgumentNullException.ThrowIfNull(agentOptions);

        if (documentStore is not null)
        {
            agentOptions.AIContextProviders = [.. agentOptions.AIContextProviders ?? [], new DbAIContextProvider(documentStore)];
        }

        return agentOptions;
    }
}
