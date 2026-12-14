namespace RedStar.Agent.Configuration;

/// <summary>One external A2A agent (an item of <c>TapeAgent:RemoteAgents</c>).</summary>
internal sealed class RemoteAgentOptions
{
    /// <summary>The name the orchestrator uses for it (the <c>agent</c> field of a delegated task). Required, unique.</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The agent's base URL; its agent card is read from <c>/.well-known/agent-card.json</c> under it. Must be
    /// <c>https</c>, except on loopback.
    /// </summary>
    public string Url { get; set; } = "";

    /// <summary>
    /// What the agent is good for, shown to the orchestrator model in the <c>subagent_delegate</c> tool description.
    /// Empty shows only the name. The card's own description isn't used: the tool list is built at startup, before
    /// any card is read, and reading every card then would make startup depend on every remote agent being up.
    /// </summary>
    public string Description { get; set; } = "";

    /// <summary>Optional bearer token sent with every request. Never logged or printed.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// Hosts the agent card may send requests to (<c>host</c> or <c>host:port</c>). Empty allows only the host of
    /// <see cref="Url"/>, so a card can't redirect requests -- and the key -- somewhere else. Naming any
    /// off-loopback host here means every card address must be https, loopback ones included.
    /// </summary>
    public List<string> AllowedHosts { get; set; } = [];
}