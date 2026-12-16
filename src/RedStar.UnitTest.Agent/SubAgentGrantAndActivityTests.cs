using Microsoft.Extensions.AI;

using RedStar.Agent.Commands;
using RedStar.Agent.Configuration;
using RedStar.Agent.Orchestration;
using RedStar.Agent.Tapes;
using RedStar.Agent.Tools;
using RedStar.UnitTest.Agent.Fakes;

namespace RedStar.UnitTest.Agent;

/// <summary>
/// Workspace tools granted to a sub-agent at spawn, and the activity sub-agents stream to the orchestrator's
/// observers (never to its model).
/// </summary>
[Trait(TestCategories.Name, TestCategories.Orchestration)]
public sealed class SubAgentGrantAndActivityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redstar-grant-" + Guid.NewGuid().ToString("N"));

    public SubAgentGrantAndActivityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static SubAgentBrief Brief(string name, IReadOnlyList<string>? tools = null, string agent = "") => new()
    {
        Name = name,
        Objective = $"Do {name}.",
        Context = "none",
        OutputContract = "One word.",
        Agent = agent,
        Provider = agent.Length == 0 ? "Kilo" : "",
        Model = agent.Length == 0 ? "kilo-auto/free" : "",
        Tools = tools ?? [],
    };

    private static SubAgentPool Pool(
        ISubAgentLauncher launcher, IReadOnlyList<string>? grantable = null, ISubAgentObserver? observer = null, IRemoteAgentConnector? remote = null) =>
        new(launcher, new InMemoryTapeStore(), () => "main",
            new SubAgentPoolOptions(4, 6000, TimeSpan.FromSeconds(10), GrantableTools: grantable ?? WorkspaceTools.All),
            remote: remote, observer: observer);

    [Fact]
    public async Task GrantedTools_AreExactlyWhatTheSubAgentGets_AndItCanUseThemInTheWorkspace()
    {
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("w1", WorkspaceTools.Write, new() { ["path"] = "out.txt", ["content"] = "done" }),
            ScriptedChatClient.Text("written"));
        var launcher = new InProcessSubAgentLauncher(client) { WorkspaceRoot = _root };
        await using var pool = Pool(launcher);

        var stage = await pool.DelegateAsync([Brief("write", ["FS_WRITE"])]);

        Assert.Equal(SubAgentStatuses.Ok, stage.Replies[0].Status);
        Assert.Equal([WorkspaceTools.Write], launcher.LaunchedTools[0]);
        Assert.Equal("done", await File.ReadAllTextAsync(Path.Combine(_root, "out.txt")));
        var offered = client.Options[0]!.Tools!.Select(t => t.Name).ToList();
        Assert.Contains(WorkspaceTools.Write, offered);
        Assert.DoesNotContain(WorkspaceTools.Read, offered);
        Assert.DoesNotContain(WorkspaceTools.Shell, offered);
        Assert.Contains("## Tools", string.Join("\n", client.Calls[0].Select(m => m.Text)));
        Assert.Equal([WorkspaceTools.Write], pool.List()[0].Tools);
    }

    [Fact]
    public async Task NoGrant_MeansTapeToolsOnly()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Text("ok"));
        var launcher = new InProcessSubAgentLauncher(client) { WorkspaceRoot = _root };
        await using var pool = Pool(launcher);

        await pool.DelegateAsync([Brief("plain")]);

        Assert.Empty(launcher.LaunchedTools[0]);
        Assert.DoesNotContain(client.Options[0]!.Tools!, t => WorkspaceTools.All.Contains(t.Name));
    }

    [Fact]
    public async Task AToolTheOrchestratorCannotGrant_RefusesTheStageBeforeAnythingStarts()
    {
        var launcher = new InProcessSubAgentLauncher(new ScriptedChatClient(ScriptedChatClient.Text("ok"))) { WorkspaceRoot = _root };
        await using var pool = Pool(launcher, grantable: [WorkspaceTools.Read]);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => pool.DelegateAsync([Brief("x", [WorkspaceTools.Shell])]));

        Assert.Contains(WorkspaceTools.Shell, error.Message);
        Assert.Empty(launcher.LaunchedTools);
        Assert.Empty(pool.List());
    }

    [Fact]
    public async Task ToolsForAnExternalAgent_AreRefused()
    {
        var remote = new ScriptedRemoteConnector(turn => turn.ReplyAsync("hi"), new RemoteAgentInfo("helper", "An external helper."));
        await using var pool = Pool(ScriptedSubAgentLauncher.Echo(), remote: remote);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => pool.DelegateAsync([Brief("x", [WorkspaceTools.Read], agent: "helper")]));

        Assert.Contains("external agent", error.Message);
    }

    [Fact]
    public void WorkerGrant_ComesFromTheSpawnEnvironment_AndOnlyNamesAvailableTools()
    {
        var options = new TapeAgentOptions();
        options.Tools.Available = [WorkspaceTools.Read, WorkspaceTools.Search];

        Assert.Null(WorkerCommand.GrantedTools(options, ""));
        Assert.Equal([WorkspaceTools.Read], WorkerCommand.GrantedTools(options, " fs_read ")!.Granted);
        Assert.Throws<ArgumentException>(() => WorkerCommand.GrantedTools(options, WorkspaceTools.Shell));
    }

    [Fact]
    public async Task ActivityOfParallelSubAgents_ReachesTheObserver_AttributedPerTurn_AndNotTheReply()
    {
        var clients = new[] { "a", "b" }.Select(name => new ScriptedChatClient(
            [new TextReasoningContent($"thinking {name}"), new FunctionCallContent($"c-{name}", TapeTools.Info, new Dictionary<string, object?>())],
            ScriptedChatClient.Text($"reply {name}"))).ToArray();
        var launcher = new InProcessSubAgentLauncher(clients) { WorkspaceRoot = _root };
        var observer = new RecordingObserver();
        await using var pool = Pool(launcher, observer: observer);

        var stage = await pool.DelegateAsync([Brief("a"), Brief("b")], parentCallId: "parent-call");

        Assert.All(stage.Replies, r => Assert.DoesNotContain("thinking", r.Output));
        Assert.Equal(2, observer.Started.Count);
        Assert.All(observer.Started, s => Assert.Equal("parent-call", s.Turn.ParentCallId));
        Assert.All(observer.Started, s => Assert.Contains("## Required reply", s.Message));
        foreach (var start in observer.Started)
        {
            var mine = observer.Activity.Where(a => a.Turn.RunId == start.Turn.RunId).Select(a => a.Activity).ToList();
            var name = start.Turn.Name;
            Assert.Contains(mine, a => a.Type == SubAgentActivityTypes.Reasoning && a.Text.Contains($"thinking {name}", StringComparison.Ordinal));
            Assert.Contains(mine, a => a.Type == SubAgentActivityTypes.ToolCall && a.ToolName == TapeTools.Info && a.ToolCallId == $"c-{name}");
            Assert.Contains(mine, a => a.Type == SubAgentActivityTypes.ToolResult && a.ToolCallId == $"c-{name}");
            Assert.DoesNotContain(mine, a => a.Text.Contains(name == "a" ? "thinking b" : "thinking a", StringComparison.Ordinal));
        }

        Assert.Equal(2, observer.Finished.Count);
    }

    [Fact]
    public void Classify_ReadsTheActivityFromAWorkingStatusUpdate()
    {
        var activity = new SubAgentActivity(SubAgentActivityTypes.ToolCall, "{\"path\":\"a\"}", "c1", WorkspaceTools.Read);

        var roundTripped = SubAgentActivity.FromElement(activity.ToElement());

        Assert.Equal(activity, roundTripped);
        Assert.Null(SubAgentActivity.FromElement(System.Text.Json.JsonDocument.Parse("\"text\"").RootElement));
    }

    private sealed class RecordingObserver : ISubAgentObserver
    {
        public List<SubAgentTurnStart> Started { get; } = [];

        public List<(SubAgentTurn Turn, SubAgentActivity Activity)> Activity { get; } = [];

        public List<(SubAgentTurn Turn, SubAgentReply Reply)> Finished { get; } = [];

        public void OnTurnStarted(SubAgentTurnStart start)
        {
            lock (this)
            {
                Started.Add(start);
            }
        }

        public void OnActivity(SubAgentTurn turn, SubAgentActivity activity)
        {
            lock (this)
            {
                Activity.Add((turn, activity));
            }
        }

        public void OnTurnFinished(SubAgentTurn turn, SubAgentReply reply)
        {
            lock (this)
            {
                Finished.Add((turn, reply));
            }
        }
    }
}
