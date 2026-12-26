using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

using AGUI.Abstractions;
using AGUI.Formatting;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

using RedStar.Agent.Orchestration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tools;

namespace RedStar.Agent.Ui;

/// <summary>What the run UI serves: one parent agent run and what it shows about it.</summary>
/// <param name="Runner">The parent's runner; every turn the UI sends goes through it.</param>
/// <param name="Session">The parent's tape session (the thread).</param>
/// <param name="Pool">The parent's sub-agents; null for a solo agent.</param>
/// <param name="Workspace">The parent's workspace tools; null for none.</param>
/// <param name="Provider">The parent's provider and model, as shown.</param>
internal sealed record AgUiRunContext(
    TapeAgentRunner Runner, TapeSession Session, SubAgentPool? Pool, WorkspaceTools? Workspace, string Provider);

/// <summary>
/// The run's own UI: an AG-UI endpoint and the page that talks to it, served for one parent agent run and
/// nothing else. Kestrel on loopback, every API request guarded by a per-run bearer token.
/// </summary>
/// <remarks>
/// <para><b>Routes.</b> <c>GET /</c> is the page (the token travels in the URL fragment, which no request carries).
/// <c>GET /api/state</c> returns the run's state and the tape as AG-UI messages; <c>POST /api/run</c> takes an AG-UI
/// <c>RunAgentInput</c> and answers with the run's events as server-sent events; <c>POST /api/cancel</c> cancels the
/// turn in progress.</para>
/// <para><b>The tape is the history.</b> Of a <c>RunAgentInput</c>, only the last message is used, and it must be a
/// user message: everything else a client sends (earlier messages, state, tools, context) is ignored, so no client
/// can rewrite the conversation. Each run opens with a <c>MESSAGES_SNAPSHOT</c> built from the tape and a
/// <c>STATE_SNAPSHOT</c> (plan, sub-agents), and the thread id is the tape's name.</para>
/// <para><b>One turn at a time.</b> A run while another is in progress is refused with 409. A turn belongs to the
/// run, not to the request: closing the page doesn't cancel it (its events are then dropped, and the next page load
/// reads the result from the tape); <c>/api/cancel</c> or stopping the command does.</para>
/// </remarks>
internal sealed class AgUiHost : IAsyncDisposable
{
    public const string ResourceName = "RedStar.Agent.Ui.index.html";

    private readonly WebApplication _app;
    private readonly AgUiRunContext _run;
    private readonly AgUiEventBridge _bridge;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private CancellationTokenSource? _turn;
    private Task _current = Task.CompletedTask;

    private AgUiHost(WebApplication app, AgUiRunContext run, AgUiEventBridge bridge, string token, Uri address)
    {
        _app = app;
        _run = run;
        _bridge = bridge;
        Token = token;
        Address = address;
        _bridge.StateChanged += () => _ = PushStateAsync();
    }

    /// <summary>The run's bearer token.</summary>
    public string Token { get; }

    /// <summary>Where the host listens.</summary>
    public Uri Address { get; }

    /// <summary>The page's address with the token in its fragment.</summary>
    public Uri PageUri => new($"{Address.ToString().TrimEnd('/')}/#token={Token}");

    /// <summary>The application, for tests on the in-memory server.</summary>
    internal WebApplication App => _app;

    /// <param name="port">The loopback port; 0 picks a free one.</param>
    /// <param name="configure">Changes the builder before the app is built (tests swap in the in-memory server).</param>
    public static async Task<AgUiHost> StartAsync(
        AgUiRunContext run, AgUiEventBridge bridge, int port = 0, Action<WebApplicationBuilder>? configure = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(bridge);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port));
        configure?.Invoke(builder);
        var app = builder.Build();

        AgUiHost? host = null;
        var expected = Encoding.UTF8.GetBytes("Bearer " + token);
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api")
                && !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()), expected))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next(context).ConfigureAwait(false);
        });
        app.MapGet("/", ServePageAsync);
        app.MapGet("/api/state", (HttpContext context) => host!.StateAsync(context));
        app.MapPost("/api/run", (HttpContext context) => host!.RunAsync(context));
        app.MapPost("/api/cancel", () => host!.Cancel());

        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        var address = app.Services.GetService(typeof(Microsoft.AspNetCore.Hosting.Server.IServer)) is Microsoft.AspNetCore.Hosting.Server.IServer s
            && s.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault() is { } bound
                ? bound
                : "http://localhost";
        host = new AgUiHost(app, run, bridge, token, new Uri(address.TrimEnd('/') + "/"));
        return host;
    }

    /// <summary>The run's state, as <c>STATE_SNAPSHOT</c> carries it.</summary>
    internal async Task<JsonElement> BuildStateAsync(CancellationToken cancellationToken = default)
    {
        var entries = await _run.Session.Current.ReadAsync(cancellationToken).ConfigureAwait(false);
        var pool = _run.Pool;
        return JsonSerializer.SerializeToElement(new
        {
            threadId = _run.Session.Current.Name,
            provider = _run.Provider,
            workspace = _run.Workspace?.Workspace.Root,
            tools = _run.Workspace?.Granted ?? [],
            approvals = "bypass",
            busy = _busy.CurrentCount == 0,
            plan = TapeTools.LatestPlan(entries) is { } plan && plan.TryGetProperty("items", out var items) ? items : (JsonElement?)null,
            subagents = pool?.List().Select(a => new
            {
                id = a.Id,
                name = a.Name,
                state = a.State,
                turns = a.Turns,
                agent = a.Agent.Length > 0 ? a.Agent : null,
                provider = a.Provider.Length > 0 ? a.Provider : null,
                model = a.Model.Length > 0 ? a.Model : null,
                tools = a.Tools,
            }) ?? [],
            externalAgents = pool?.RemoteAgents.Select(a => a.Name) ?? [],
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _current.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        await _app.DisposeAsync().ConfigureAwait(false);
        _stopping.Dispose();
        _busy.Dispose();
    }

    private static async Task ServePageAsync(HttpContext context)
    {
        await using var page = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The UI page ({ResourceName}) is not embedded.");
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.ContentSecurityPolicy =
            "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        await page.CopyToAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task StateAsync(HttpContext context)
    {
        var entries = await _run.Session.Current.ReadAsync(context.RequestAborted).ConfigureAwait(false);
        var payload = new Dictionary<string, JsonElement>
        {
            ["state"] = await BuildStateAsync(context.RequestAborted).ConfigureAwait(false),
            ["messages"] = JsonSerializer.SerializeToElement(
                AgUiTranscript.FromTape(entries), AGUIJsonSerializerContext.Default.IListAGUIMessage),
        };
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await JsonSerializer.SerializeAsync(context.Response.Body, payload, cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }

    private IResult Cancel()
    {
        var turn = _turn;
        if (turn is null)
        {
            return Results.Ok(new { cancelled = false });
        }

        try
        {
            turn.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return Results.Ok(new { cancelled = true });
    }

    private async Task RunAsync(HttpContext context)
    {
        RunAgentInput? input;
        try
        {
            input = await JsonSerializer.DeserializeAsync(context.Request.Body, AGUIJsonSerializerContext.Default.RunAgentInput, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            await Problem(context, StatusCodes.Status400BadRequest, $"Not an AG-UI RunAgentInput: {ex.Message}").ConfigureAwait(false);
            return;
        }

        var threadId = _run.Session.Current.Name;
        if (input is null || input.Messages is not { Count: > 0 } || input.Messages[^1] is not AGUIUserMessage user
            || AgUiTranscript.TextOf(user).Trim() is not { Length: > 0 } text)
        {
            await Problem(context, StatusCodes.Status400BadRequest, "The last message must be a user message with text; it is the new turn (the tape holds the rest).")
                .ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrEmpty(input.ThreadId) && input.ThreadId != threadId)
        {
            await Problem(context, StatusCodes.Status409Conflict, $"This run's thread is '{threadId}'.").ConfigureAwait(false);
            return;
        }

        if (!await _busy.WaitAsync(0, context.RequestAborted).ConfigureAwait(false))
        {
            await Problem(context, StatusCodes.Status409Conflict, "A turn is already running; wait for it or cancel it.").ConfigureAwait(false);
            return;
        }

        var runId = string.IsNullOrEmpty(input.RunId) ? $"run_{Guid.NewGuid():N}" : input.RunId;
        var events = Channel.CreateUnbounded<BaseEvent>(new UnboundedChannelOptions { SingleReader = true });
        var turn = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        _turn = turn;
        try
        {
            var entries = await _run.Session.Current.ReadAsync(context.RequestAborted).ConfigureAwait(false);
            _bridge.Begin(events.Writer);
            events.Writer.TryWrite(new RunStartedEvent { ThreadId = threadId, RunId = runId });
            events.Writer.TryWrite(new MessagesSnapshotEvent { Messages = AgUiTranscript.FromTape(entries) });
            events.Writer.TryWrite(new StateSnapshotEvent { Snapshot = await BuildStateAsync(context.RequestAborted).ConfigureAwait(false) });
            var messageId = $"user_{Guid.NewGuid():N}";
            events.Writer.TryWrite(new TextMessageStartEvent { MessageId = messageId, Role = AGUIRoles.User });
            events.Writer.TryWrite(new TextMessageContentEvent { MessageId = messageId, Delta = text });
            events.Writer.TryWrite(new TextMessageEndEvent { MessageId = messageId });
        }
        catch
        {
            _bridge.End();
            _turn = null;
            turn.Dispose();
            _busy.Release();
            throw;
        }

        _current = Task.Run(() => TurnAsync(text, threadId, runId, events.Writer, turn));

        var formatter = new SseEventStreamFormatter();
        context.Response.ContentType = formatter.MediaType;
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            await formatter.WriteAsync(events.Reader.ReadAllAsync(context.RequestAborted), context.Response.Body, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The page went away; the turn goes on and its result lands on the tape.
        }
    }

    private async Task TurnAsync(string text, string threadId, string runId, ChannelWriter<BaseEvent> events, CancellationTokenSource turn)
    {
        try
        {
            var result = await _run.Runner.RunAsync(text, _bridge, turn.Token).ConfigureAwait(false);
            _bridge.End();
            events.TryWrite(new StateSnapshotEvent { Snapshot = await BuildStateAsync().ConfigureAwait(false) });
            events.TryWrite(new RunFinishedEvent
            {
                ThreadId = threadId,
                RunId = runId,
                Result = JsonSerializer.SerializeToElement(new { text = result.FinalText, steps = result.Steps, hitStepLimit = result.HitStepLimit }),
                Outcome = new RunFinishedSuccessOutcome(),
            });
        }
        catch (OperationCanceledException)
        {
            _bridge.End();
            events.TryWrite(new RunFinishedEvent { ThreadId = threadId, RunId = runId, Outcome = new RunFinishedCancelledOutcome() });
        }
        catch (Exception ex)
        {
            // Whatever ended the turn is the run's error; the tape keeps what was produced before it.
            _bridge.End();
            events.TryWrite(new RunErrorEvent { Message = ex.Message, Code = ex.GetType().Name });
        }
        finally
        {
            events.TryComplete();
            _turn = null;
            turn.Dispose();
            _busy.Release();
        }
    }

    private async Task PushStateAsync()
    {
        try
        {
            _bridge.Emit(new StateSnapshotEvent { Snapshot = await BuildStateAsync().ConfigureAwait(false) });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private static Task Problem(HttpContext context, int status, string detail)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error = detail }, context.RequestAborted);
    }
}
