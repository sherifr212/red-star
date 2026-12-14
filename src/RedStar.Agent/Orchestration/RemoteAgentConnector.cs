using System.Net.Http.Headers;

using A2A;

using Microsoft.Agents.AI;
using Microsoft.Agents.AI.A2A;

using RedStar.Agent.Configuration;

namespace RedStar.Agent.Orchestration;

/// <summary>An external agent the orchestrator may delegate to.</summary>
/// <param name="ModelHint">Null for an agent that runs its own model (an A2A agent: a task names no model);
/// otherwise the agent takes the task's model, and this says which values fit (the Claude Code sub-agent).</param>
internal sealed record RemoteAgentInfo(string Name, string Description, string? ModelHint = null);

/// <summary>Connects to configured external A2A agents.</summary>
internal interface IRemoteAgentConnector
{
    /// <summary>The configured agents, in configuration order.</summary>
    IReadOnlyList<RemoteAgentInfo> Agents { get; }

    /// <summary>Returns a fresh connection to the named agent (a new conversation).</summary>
    /// <param name="name">The agent's name.</param>
    /// <param name="model">The task's model; empty for an agent without a <see cref="RemoteAgentInfo.ModelHint"/>.</param>
    /// <param name="cancellationToken">Cancels connecting.</param>
    Task<ISubAgentConnection> ConnectAsync(string name, string model, CancellationToken cancellationToken);
}

/// <summary>
/// Connects to the external A2A agents in <c>TapeAgent:RemoteAgents</c> through MAF's A2A client: each connection
/// reads the agent card (so a moved or upgraded agent is picked up) and wraps it in an <c>A2AAgent</c>.
/// </summary>
/// <remarks>
/// <para>Card addresses are checked before anything is sent: only the configured URL's host, or the configured
/// <see cref="RemoteAgentOptions.AllowedHosts"/>, may receive requests, and plain <c>http</c> is accepted only for a
/// loopback URL. That keeps a card from steering the API key to another host.</para>
/// <para>One <see cref="HttpClient"/> per agent, made on first use: each carries its own key, follows no redirects,
/// keeps no cookies and has no overall timeout (the pool's idle timeout bounds a turn). The key is only ever put in
/// the <c>Authorization</c> header, never logged.</para>
/// </remarks>
internal sealed class RemoteAgentConnector : IRemoteAgentConnector, IDisposable
{
    private readonly Dictionary<string, RemoteAgentOptions> _options;
    private readonly Dictionary<string, HttpClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<RemoteAgentOptions, HttpClient> _createClient;
    private readonly Lock _lock = new();

    public RemoteAgentConnector(IEnumerable<RemoteAgentOptions> agents, Func<RemoteAgentOptions, HttpClient>? createClient = null)
    {
        ArgumentNullException.ThrowIfNull(agents);
        _options = new(StringComparer.OrdinalIgnoreCase);
        var infos = new List<RemoteAgentInfo>();
        foreach (var agent in agents)
        {
            var name = agent.Name?.Trim() ?? "";
            if (name.Length == 0 || !Uri.TryCreate(agent.Url, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
            {
                throw new ArgumentException($"TapeAgent:RemoteAgents: every entry needs a Name and an absolute http(s) Url (got '{name}', '{agent.Url}').");
            }

            // The very first request (the agent card) already carries ApiKey, so plain http is refused here, before
            // anything is sent, rather than by the card checks, which only run on the card's own addresses.
            if (url.Scheme == Uri.UriSchemeHttp && !url.IsLoopback)
            {
                throw new ArgumentException(
                    $"TapeAgent:RemoteAgents: '{name}' must use https; plain http is allowed only on loopback (got '{agent.Url}').");
            }

            if (!_options.TryAdd(name, agent))
            {
                throw new ArgumentException($"TapeAgent:RemoteAgents: the name '{name}' is used twice.");
            }

            infos.Add(new RemoteAgentInfo(name, agent.Description?.Trim() ?? ""));
        }

        Agents = infos;
        _createClient = createClient ?? CreateClient;
    }

    public IReadOnlyList<RemoteAgentInfo> Agents { get; }

    public async Task<ISubAgentConnection> ConnectAsync(string name, string model, CancellationToken cancellationToken)
    {
        if (!_options.TryGetValue(name?.Trim() ?? "", out var options))
        {
            throw new ArgumentException(
                $"No external agent '{name}'. Configured: {(Agents.Count == 0 ? "none" : string.Join(", ", Agents.Select(a => a.Name)))}.");
        }

        var url = new Uri(options.Url.TrimEnd('/') + "/");
        HttpClient http;
        lock (_lock)
        {
            if (!_clients.TryGetValue(options.Name, out http!))
            {
                http = _createClient(options);
                _clients[options.Name] = http;
            }
        }

        var allowedHosts = options.AllowedHosts.Count > 0 ? options.AllowedHosts : [url.Authority];
#pragma warning disable MAAI001 // experimental in MAF 1.29; http only when every host a card may name is loopback
        var agentOptions = new A2AAgentOptions { Name = options.Name, AllowAgentCardHostsInsecureHttp = AllowsInsecureCardHosts(allowedHosts) };
#pragma warning restore MAAI001
        var agent = await new A2ACardResolver(url, http).GetAIAgentAsync(
            allowedHosts,
            agentOptions,
            http,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new RemoteConnection(agent, url);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var client in _clients.Values)
            {
                client.Dispose();
            }

            _clients.Clear();
        }
    }

    /// <summary>Whether a card may point at plain-http addresses: only when every host it may name is loopback.</summary>
    /// <remarks>
    /// MAF's switch is all-or-nothing: once on, it accepts http for every allowed host. Keying it on the configured URL
    /// alone would let a loopback agent whose <see cref="RemoteAgentOptions.AllowedHosts"/> names a remote host send
    /// the remote host the API key in clear text. So with any off-loopback host allowed, every card address must be
    /// https, loopback ones included.
    /// </remarks>
    internal static bool AllowsInsecureCardHosts(IEnumerable<string> allowedHosts) =>
        allowedHosts.All(host => Uri.TryCreate("http://" + host.Trim(), UriKind.Absolute, out var uri) && uri.IsLoopback);

    private static HttpClient CreateClient(RemoteAgentOptions options)
    {
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
        if (!string.IsNullOrWhiteSpace(options.ApiKey))
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey.Trim());
        }

        return http;
    }

    private sealed class RemoteConnection(AIAgent agent, Uri url) : ISubAgentConnection
    {
        public AIAgent Agent { get; } = agent;

        public int? ProcessId => null;

        public string Diagnostics => $"external agent at {url}";

        public void Kill()
        {
            // Not ours to kill: cancelling the request is all we can do, and the pool already does that.
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}