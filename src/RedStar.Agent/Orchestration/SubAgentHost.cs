using System.Net;
using System.Security.Cryptography;
using System.Text;

using A2A;
using A2A.AspNetCore;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace RedStar.Agent.Orchestration;

/// <summary>What a sub-agent's A2A agent card says about it.</summary>
internal sealed record SubAgentCardInfo(string Name, string Description);

/// <summary>
/// Hosts an A2A agent handler (a <see cref="SubAgentWorker"/> in production) on a loopback HTTP endpoint: A2A JSON-RPC
/// at <c>/</c> and the agent card at <c>/.well-known/agent-card.json</c>.
/// </summary>
/// <remarks>
/// <para>This uses the A2A .NET SDK's task server, which Microsoft Agent Framework's A2A hosting is built on, with
/// our own handler. MAF's bridge (<c>AddA2AServer</c> + <c>MapA2AJsonRpc</c>) hosts a plain <c>AIAgent</c> and, as
/// registered, always answers with one aggregated message, so it could not stream the progress notes the
/// orchestrator uses as a liveness signal. The orchestrator side does use MAF (<c>A2AAgent</c>).</para>
/// <para>Kestrel binds port 0 on loopback only, so the OS picks a free port and nothing off-machine can connect.
/// The card is filled in with the real address once the server listens (the SDK serializes it per request). When a
/// token is given, every request must carry it as a bearer token, so other local processes can't drive the
/// sub-agent. Logging is off: a worker's stdout carries only its endpoint announcement.</para>
/// </remarks>
internal sealed class SubAgentHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly A2AServer _server;

    private SubAgentHost(WebApplication app, A2AServer server, Uri endpoint)
    {
        _app = app;
        _server = server;
        Endpoint = endpoint;
    }

    /// <summary>The A2A base URL (also where the agent card is served from).</summary>
    public Uri Endpoint { get; }

    /// <summary>The underlying app's services (tests use it to reach an in-memory test server).</summary>
    public IServiceProvider Services => _app.Services;

    /// <param name="handler">The agent logic.</param>
    /// <param name="card">Name and description for the agent card.</param>
    /// <param name="token">Required bearer token, or null to accept any caller (tests).</param>
    /// <param name="configure">Last-minute builder changes; tests swap Kestrel for an in-memory test server.</param>
    /// <param name="cancellationToken">Cancels startup.</param>
    public static async Task<SubAgentHost> StartAsync(
        IAgentHandler handler, SubAgentCardInfo card, string? token, Action<WebApplicationBuilder>? configure = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(card);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear(); // the agent's appsettings are not web-host settings (urls, logging, ...)
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        configure?.Invoke(builder);

        var app = builder.Build();
        var server = new A2AServer(handler, new InMemoryTaskStore(), new ChannelEventNotifier(), NullLogger<A2AServer>.Instance, new A2AServerOptions());
        var agentCard = new AgentCard
        {
            Name = card.Name,
            Description = card.Description,
            Version = typeof(SubAgentHost).Assembly.GetName().Version?.ToString() ?? "1.0.0",
            Capabilities = new AgentCapabilities { Streaming = true, PushNotifications = false },
            DefaultInputModes = ["text/plain"],
            DefaultOutputModes = ["text/plain"],
            Skills =
            [
                new AgentSkill
                {
                    Id = "delegated-work-item",
                    Name = "Delegated work item",
                    Description = "Carries out one briefed work item with its own tools and replies with only the requested result.",
                    Tags = ["redstar", "sub-agent"],
                },
            ],
        };

        if (token is not null)
        {
            var expected = Encoding.UTF8.GetBytes("Bearer " + token);
            app.Use(async (context, next) =>
            {
                var presented = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
                if (!CryptographicOperations.FixedTimeEquals(presented, expected))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                await next(context).ConfigureAwait(false);
            });
        }

        app.MapWellKnownAgentCard(agentCard);
        app.MapA2A(server, "/");
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var address = app.Services.GetService(typeof(Microsoft.AspNetCore.Hosting.Server.IServer)) is Microsoft.AspNetCore.Hosting.Server.IServer s
                && s.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault() is { } bound
                    ? bound
                    : "http://localhost"; // the in-memory test server has no socket address
            var endpoint = new Uri(address.TrimEnd('/') + "/");
            agentCard.SupportedInterfaces = [new AgentInterface { Url = endpoint.ToString(), ProtocolBinding = ProtocolBindingNames.JsonRpc, ProtocolVersion = "1.0" }];
            return new SubAgentHost(app, server, endpoint);
        }
        catch
        {
            // The app started but post-start setup failed; stop and dispose it before propagating.
            try { using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2)); await app.StopAsync(stop.Token).ConfigureAwait(false); } catch { }
            await server.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _app.StopAsync(stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }

        await _server.DisposeAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }
}