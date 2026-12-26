using A2A;

using Microsoft.Agents.AI;
using Microsoft.Agents.AI.A2A;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

using RedStar.Agent.Configuration;
using RedStar.Agent.Orchestration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;
using RedStar.Agent.Tools;

namespace RedStar.UnitTest.Agent.Fakes;

/// <summary>
/// A sub-agent connection over the real A2A stack, in memory: a <see cref="SubAgentHost"/> on ASP.NET's test server
/// (no socket) and MAF's <see cref="A2AAgent"/> client resolved from its agent card. Only the process is faked.
/// </summary>
internal sealed class InMemoryA2AConnection : ISubAgentConnection
{
    private readonly SubAgentHost _host;
    private readonly CancellationTokenSource _kill;

    private InMemoryA2AConnection(SubAgentHost host, HttpClient http, AIAgent agent, CancellationTokenSource kill)
    {
        _host = host;
        Http = http;
        Agent = agent;
        _kill = kill;
    }

    public AIAgent Agent { get; }

    /// <summary>The A2A endpoint (the in-memory server's base address).</summary>
    public Uri Endpoint => _host.Endpoint;

    /// <summary>An HTTP client wired to the in-memory server.</summary>
    public HttpClient Http { get; }

    public int? ProcessId => null;

    public string Diagnostics { get; set; } = "exit code 3; stderr: boom";

    public bool Killed { get; private set; }

    public bool Disposed { get; private set; }

    /// <summary>Cancelled by <see cref="Kill"/>, so a scripted sub-agent can stop like a killed process.</summary>
    public CancellationToken KillToken => _kill.Token;

    public static async Task<InMemoryA2AConnection> StartAsync(IAgentHandler handler, string name, CancellationTokenSource? kill = null)
    {
        var host = await SubAgentHost.StartAsync(handler, new SubAgentCardInfo(name, "test sub-agent"), token: null, b => b.WebHost.UseTestServer());
        var server = (TestServer)host.Services.GetRequiredService<IServer>();
        var http = server.CreateClient();
#pragma warning disable MAAI001
        var options = new A2AAgentOptions { Name = name, AllowAgentCardHostsInsecureHttp = true };
#pragma warning restore MAAI001
        var agent = await new A2ACardResolver(host.Endpoint, http).GetAIAgentAsync([host.Endpoint.Authority], options, http);
        return new InMemoryA2AConnection(host, http, agent, kill ?? new CancellationTokenSource());
    }

    public void Kill()
    {
        Killed = true;
        _kill.Cancel();
    }

    /// <summary>When set, <see cref="DisposeAsync"/> shuts down and then throws, like a process that can't be signalled.</summary>
    public bool ThrowOnDispose { get; set; }

    public async ValueTask DisposeAsync()
    {
        Disposed = true;
        _kill.Cancel();
        await _host.DisposeAsync();
        if (ThrowOnDispose)
        {
            throw new InvalidOperationException("shutdown failed");
        }
    }
}

/// <summary>
/// Runs each sub-agent in memory: a real <see cref="SubAgentWorker"/> over a real <see cref="TapeAgentRunner"/> on
/// its own in-memory tape, driven by the next scripted chat client, behind a real A2A endpoint.
/// </summary>
internal sealed class InProcessSubAgentLauncher(params ScriptedChatClient[] clients) : ISubAgentLauncher
{
    private int _next;

    public List<string> LaunchedTapes { get; } = [];

    /// <summary>The provider and model each launch was asked for, in launch order.</summary>
    public List<(string Provider, string Model)> LaunchedModels { get; } = [];

    public List<TapeSession> Sessions { get; } = [];

    public List<InMemoryA2AConnection> Connections { get; } = [];

    public int ReplyMaxChars { get; init; } = 6000;

    public int MaxStepsPerRun { get; init; } = 24;

    /// <summary>The workers' heartbeat interval; null for the production default.</summary>
    public TimeSpan? HeartbeatInterval { get; init; }

    /// <summary>Where granted workspace tools work; null refuses grants, as a launcher without tools does.</summary>
    public string? WorkspaceRoot { get; init; }

    /// <summary>The tools each launch was granted, in launch order.</summary>
    public List<IReadOnlyList<string>> LaunchedTools { get; } = [];

    public Task<ISubAgentConnection> LaunchAsync(string tapeName, string provider, string model, CancellationToken cancellationToken) =>
        LaunchAsync(tapeName, provider, model, [], cancellationToken);

    public async Task<ISubAgentConnection> LaunchAsync(
        string tapeName, string provider, string model, IReadOnlyList<string> tools, CancellationToken cancellationToken)
    {
        if (tools.Count > 0 && WorkspaceRoot is null)
        {
            throw new InvalidOperationException("This launcher cannot grant workspace tools.");
        }

        var client = clients[Interlocked.Increment(ref _next) - 1];
        var session = new TapeSession(new InMemoryTapeStore(), tapeName);
        var agent = client.AsAIAgent(new ChatClientAgentOptions { ChatOptions = new ChatOptions { Instructions = "sub-agent" } });
        var workspace = tools.Count > 0 ? new WorkspaceTools(new Workspace(WorkspaceRoot!), tools) : null;
        var runner = new TapeAgentRunner(
            agent, session, new TapeTools(session, allowCrossSession: false, workspace: workspace), new TapeAgentOptions { MaxStepsPerRun = MaxStepsPerRun });
        var connection = await InMemoryA2AConnection.StartAsync(new SubAgentWorker(runner, ReplyMaxChars, HeartbeatInterval), tapeName);
        lock (Connections)
        {
            LaunchedTapes.Add(tapeName);
            LaunchedModels.Add((provider, model));
            LaunchedTools.Add(tools);
            Sessions.Add(session);
            Connections.Add(connection);
        }

        return connection;
    }
}

/// <summary>One turn of a scripted sub-agent: what it was sent, and ways to answer over A2A.</summary>
internal sealed class ScriptedTurn(int index, int number, string prompt, TaskUpdater updater, CancellationToken cancellationToken)
{
    /// <summary>Which sub-agent (launch order, from 0).</summary>
    public int Index { get; } = index;

    /// <summary>Which turn of that sub-agent (from 1).</summary>
    public int Number { get; } = number;

    public string Prompt { get; } = prompt;

    /// <summary>Cancelled when the turn is abandoned or the sub-agent killed.</summary>
    public CancellationToken CancellationToken { get; } = cancellationToken;

    /// <summary>The brief's task name, or null for a follow-up.</summary>
    public string? TaskName =>
        Prompt.Split('\n').FirstOrDefault(l => l.StartsWith("## Task: ", StringComparison.Ordinal))?["## Task: ".Length..].Trim();

    /// <summary>A follow-up's request text, or null for a brief.</summary>
    public string? FollowUp =>
        Prompt.StartsWith("[orchestrator follow-up]", StringComparison.Ordinal) ? Prompt.Split('\n')[1].Trim() : null;

    public async Task ProgressAsync(string note) =>
        await updater.StartWorkAsync(SubAgentA2A.AgentMessage(note, updater.ContextId, updater.TaskId), cancellationToken: CancellationToken);

    /// <summary>Streams part of a reply (an artifact) without ending the turn, as some external agents do.</summary>
    public async Task PartialAsync(string text) =>
        await updater.AddArtifactAsync([Part.FromText(text)], cancellationToken: CancellationToken);

    /// <summary>Ends the turn as a failed A2A task with the reason, the way a worker reports a failed turn.</summary>
    public async Task FailAsync(string reason) =>
        await updater.FailAsync(SubAgentA2A.AgentMessage(reason, updater.ContextId, updater.TaskId), cancellationToken: CancellationToken);

    /// <summary>Ends the turn the way an external agent asks a question back (A2A <c>input-required</c>).</summary>
    public async Task AskAsync(string question) =>
        await updater.RequireInputAsync(SubAgentA2A.AgentMessage(question, updater.ContextId, updater.TaskId), cancellationToken: CancellationToken);

    public async Task ReplyAsync(string text, string status = SubAgentStatuses.Ok, bool truncated = false)
    {
        await updater.AddArtifactAsync([Part.FromText(text)], cancellationToken: CancellationToken);
        await updater.CompleteAsync(metadata: SubAgentA2A.FinalMetadata(status, truncated), cancellationToken: CancellationToken);
    }
}

/// <summary>
/// A launcher whose sub-agents are A2A agents answered by a test-supplied script, over the real A2A stack. A script
/// that returns without replying ends the turn with no result (like a crash); one that waits on
/// <see cref="ScriptedTurn.CancellationToken"/> hangs until killed.
/// </summary>
internal sealed class ScriptedSubAgentLauncher(Func<ScriptedTurn, Task> script) : ISubAgentLauncher
{
    private readonly List<int> _launched = [];
    private int _next;

    /// <summary>A launcher that answers a brief with its task name and a follow-up with <c>follow:&lt;text&gt;</c>.</summary>
    public static ScriptedSubAgentLauncher Echo() => new(turn => turn.ReplyAsync(turn.TaskName ?? "follow:" + turn.FollowUp));

    public List<InMemoryA2AConnection> Connections { get; } = [];

    public List<string> LaunchedTapes { get; } = [];

    /// <summary>The provider and model each launch was asked for, in launch order.</summary>
    public List<(string Provider, string Model)> LaunchedModels { get; } = [];

    public async Task<ISubAgentConnection> LaunchAsync(string tapeName, string provider, string model, CancellationToken cancellationToken)
    {
        var index = Interlocked.Increment(ref _next) - 1;
        var kill = new CancellationTokenSource();
        var connection = await InMemoryA2AConnection.StartAsync(new ScriptedHandler(index, script, kill.Token), tapeName, kill);
        lock (Connections)
        {
            // Parallel launches can finish starting in any order; list them in the order they were asked for,
            // so Connections[i] is always the sub-agent whose turns have Index i.
            var position = _launched.Count(i => i < index);
            _launched.Insert(position, index);
            Connections.Insert(position, connection);
            LaunchedTapes.Insert(position, tapeName);
            LaunchedModels.Insert(position, (provider, model));
        }

        return connection;
    }

    /// <summary>Waits until <paramref name="count"/> sub-agents have been launched.</summary>
    public async Task WaitForLaunchesAsync(int count)
    {
        for (var i = 0; i < 400 && Connections.Count < count; i++)
        {
            await Task.Delay(25);
        }

        Assert.True(Connections.Count >= count, $"expected {count} launches, saw {Connections.Count}");
    }
}

/// <summary>An A2A handler that runs a test script per turn.</summary>
internal sealed class ScriptedHandler(int index, Func<ScriptedTurn, Task> script, CancellationToken killed) : IAgentHandler
{
    private int _turns;

    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        await updater.SubmitAsync(cancellationToken: cancellationToken);
        await updater.StartWorkAsync(cancellationToken: cancellationToken);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, killed);
        var prompt = string.Join("\n", context.IncomingMessage?.Parts.Select(p => p.Text).OfType<string>() ?? []);
        try
        {
            await script(new ScriptedTurn(index, Interlocked.Increment(ref _turns), prompt, updater, linked.Token));
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // Killed or abandoned: end without a result, like a dead process.
        }
    }

    public Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken) =>
        new TaskUpdater(eventQueue, context.TaskId, context.ContextId).CancelAsync(cancellationToken: cancellationToken).AsTask();
}

/// <summary>External agents for the pool, each a scripted A2A agent in memory.</summary>
internal sealed class ScriptedRemoteConnector(Func<ScriptedTurn, Task> script, params RemoteAgentInfo[] agents) : IRemoteAgentConnector
{
    private int _next;

    public IReadOnlyList<RemoteAgentInfo> Agents { get; } = agents;

    public List<string> Connected { get; } = [];

    public async Task<ISubAgentConnection> ConnectAsync(string name, string model, CancellationToken cancellationToken)
    {
        lock (Connected)
        {
            Connected.Add(name);
        }

        var index = Interlocked.Increment(ref _next) - 1;
        var kill = new CancellationTokenSource();
        return await InMemoryA2AConnection.StartAsync(new ScriptedHandler(index, script, kill.Token), name, kill);
    }
}