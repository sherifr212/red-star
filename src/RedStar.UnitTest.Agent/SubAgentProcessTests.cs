using System.Text.RegularExpressions;

using RedStar.Agent.Orchestration;
using RedStar.Agent.Tapes;
using RedStar.UnitTest.Agent.Fakes;

namespace RedStar.UnitTest.Agent;

/// <summary>
/// Orchestration as it runs for a user: the real <c>redstar-agent</c> executable, real <c>worker</c> child processes,
/// A2A over loopback HTTP, the Kilo provider and OpenAI SDK against a model endpoint on a real socket, tapes on disk.
/// Only the model's choices are scripted (<see cref="ArithmeticScript"/>), so every run is deterministic.
/// </summary>
[Trait(TestCategories.Name, TestCategories.Processes)]
public sealed partial class SubAgentProcessTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task Pool_WithRealWorkerProcesses_RunsAStageInParallel_KeepsContextForAFollowUp_AndCloseEndsThem()
    {
        // Both briefs must reach the model before either is answered: proof the two workers ran at the same time.
        using var bothArrived = new CountdownEvent(2);
        var parallel = true;
        var script = new ArithmeticScript
        {
            OnSubAgentTurn = request =>
            {
                if (request.Messages.Last(m => m.Role == "user").Text.Contains("## Context", StringComparison.Ordinal))
                {
                    bothArrived.Signal();
                    parallel &= bothArrived.Wait(TimeSpan.FromSeconds(60));
                }

                return Task.CompletedTask;
            },
        };
        await using var model = await FakeModelServer.StartAsync(script.AnswerAsync);
        var tapes = AgentBuild.NewTempFolder("tapes");
        var log = new List<string>();
        await using var pool = RealPool(model, tapes, log);

        var stage = await pool.DelegateAsync([Brief("first", "2, 3"), Brief("second", "10, 20")]).WaitAsync(Generous);
        var followUp = await pool.FollowUpAsync([("sa1", "Reply with the product of your numbers instead.")]).WaitAsync(Generous);

        Assert.Equal(["5", "30"], stage.Replies.Select(r => r.Output));
        Assert.All(stage.Replies, r => Assert.Equal(SubAgentStatuses.Ok, r.Status));
        Assert.True(parallel, "the two sub-agents' first model calls did not overlap");
        Assert.Equal("6", Assert.Single(followUp).Output); // from the brief the worker kept: the follow-up has no numbers

        var pids = Pids(log);
        Assert.Equal(2, pids.Distinct().Count());
        Assert.DoesNotContain(System.Environment.ProcessId, pids);
        var subTape = await File.ReadAllTextAsync(Path.Combine(tapes, "main__sub__1.jsonl"));
        Assert.Contains("tape_info", subTape); // the worker ran a real tool on its own tape
        Assert.Contains("product of your numbers", subTape);
        Assert.True(File.Exists(Path.Combine(tapes, "main__sub__2.jsonl")));

        Assert.Equal(["sa1", "sa2"], await pool.CloseAsync([]));
        Assert.True(await AgentBuild.AllExitAsync(pids, TimeSpan.FromSeconds(20)), "closed workers are still running");
    }

    [Fact]
    public async Task CancellingTheTurn_KillsTheRealWorkerProcess()
    {
        await using var model = await FakeModelServer.StartAsync(new ArithmeticScript().AnswerAsync);
        var log = new List<string>();
        await using var pool = RealPool(model, AgentBuild.NewTempFolder("tapes"), log);
        using var cancel = new CancellationTokenSource();

        var stage = pool.DelegateAsync([Brief("stuck", "hang")], cancel.Token);
        await WaitUntilAsync(() => Pids(log).Count == 1);
        await WaitUntilAsync(() => model.Requests.Any(r => r.Instructions.Contains("SUB-AGENT", StringComparison.Ordinal)));
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stage.WaitAsync(Generous));
        Assert.True(await AgentBuild.AllExitAsync(Pids(log), TimeSpan.FromSeconds(20)), "the cancelled worker is still running");
        Assert.Equal(SubAgentStates.Failed, Assert.Single(pool.List()).State);
    }

    [Fact]
    public async Task WorkerThatCannotStart_FailsItsItem_WithTheChildsOwnReason()
    {
        await using var model = await FakeModelServer.StartAsync(new ArithmeticScript().AnswerAsync);
        await using var pool = RealPool(model, AgentBuild.NewTempFolder("tapes"), []);

        var reply = Assert.Single((await pool.DelegateAsync([Brief("doomed", "1, 2") with { Model = "no/such-model" }]).WaitAsync(Generous)).Replies);

        Assert.Equal(SubAgentStatuses.Error, reply.Status);
        Assert.Contains("exited before it was ready", reply.Output);
        Assert.Contains("sub-agent failed to start", reply.Output); // the child's own stderr line
        Assert.Contains("no/such-model", reply.Output);
    }

    [Fact]
    public async Task OneShotPrompt_OrchestratesRealSubAgentProcesses_AndAnswersFromTheirResults()
    {
        await using var model = await FakeModelServer.StartAsync(new ArithmeticScript().AnswerAsync);
        var tapes = AgentBuild.NewTempFolder("tapes");

        var run = await AgentBuild.RunAsync(
            ["-p", "Use sub-agents: sum 2 and 3; sum 10 and 20. Then ask the first for the product, then total, then close."],
            Environment(model, tapes));

        Assert.True(run.ExitCode == 0, run.StandardError);
        Assert.Equal("The total is 41.", run.StandardOutput.Trim()); // 5 + 30 + 6, each computed in a worker process
        var pids = Pids(run.StandardError);
        Assert.Equal(3, pids.Distinct().Count()); // two in parallel, then the serial "total" stage
        Assert.True(await AgentBuild.AllExitAsync(pids, TimeSpan.FromSeconds(20)), "sub-agent processes outlived the orchestrator");

        // The orchestrator's graph, in order, as recorded on its tape: parallel stage, follow-up, serial stage, close.
        Assert.Equal(
            ["subagent_delegate", "subagent_follow_up", "subagent_delegate", "subagent_close"],
            await ToolCallsAsync(Path.Combine(tapes, "main.jsonl")));
        Assert.All(new[] { 1, 2, 3 }, n => Assert.True(File.Exists(Path.Combine(tapes, $"main__sub__{n}.jsonl"))));
        var totalBrief = await File.ReadAllTextAsync(Path.Combine(tapes, "main__sub__3.jsonl"));
        Assert.Contains("numbers: 5, 30, 6", totalBrief); // the serial stage was briefed with the earlier results
    }

    [Fact]
    public async Task Repl_KeepsSubAgentsAliveAcrossUserTurns_AndEndsThemOnQuit()
    {
        await using var model = await FakeModelServer.StartAsync(new ArithmeticScript().AnswerAsync);

        var run = await AgentBuild.RunAsync(
            [],
            Environment(model, AgentBuild.NewTempFolder("tapes")),
            ["Please sum 2 and 3; sum 10 and 20.", "Now ask sa1 for the product.", ",quit"]);

        Assert.True(run.ExitCode == 0, run.StandardError);
        var answers = run.StandardOutput.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(["Results: sa1=5, sa2=30.", "Results: sa1=6."], answers); // turn 2 reused the live sa1 and its context
        var pids = Pids(run.StandardError);
        Assert.Equal(2, pids.Count);
        Assert.True(await AgentBuild.AllExitAsync(pids, TimeSpan.FromSeconds(20)), "sub-agent processes outlived the REPL");
    }

    private static SubAgentPool RealPool(FakeModelServer model, string tapes, List<string> log) =>
        new(
            new ProcessSubAgentLauncher(AgentBuild.Executable, Environment(model, tapes)),
            new JsonlTapeStore(tapes),
            () => "main",
            new SubAgentPoolOptions(4, 6000, TimeSpan.FromSeconds(120), ConnectTimeout: TimeSpan.FromSeconds(120)),
            line => { lock (log) { log.Add(line); } });

    private static Dictionary<string, string?> Environment(FakeModelServer model, string tapes)
    {
        var environment = AgentBuild.BaseEnvironment(tapes);
        foreach (var (name, value) in model.ProviderEnvironment())
        {
            environment[name] = value;
        }

        return environment;
    }

    private static SubAgentBrief Brief(string name, string numbers) => new()
    {
        Name = name,
        Objective = "Add the numbers.",
        Context = "numbers: " + numbers,
        OutputContract = "Only the result, as a number.",
        Provider = "Kilo",
        Model = FakeModelServer.ModelId,
    };

    private static List<int> Pids(List<string> log)
    {
        lock (log)
        {
            return Pids(string.Join("\n", log));
        }
    }

    private static List<int> Pids(string text) => [.. PidMarker().Matches(text).Select(m => int.Parse(m.Groups[1].Value))];

    /// <summary>The names of the tool calls on a JSONL tape, in order.</summary>
    private static async Task<List<string>> ToolCallsAsync(string tapeFile) =>
    [
        .. (await File.ReadAllLinesAsync(tapeFile))
            .Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement)
            .Where(entry => entry.GetProperty("kind").GetString() == "tool_call")
            .SelectMany(entry => entry.GetProperty("payload").GetProperty("calls").EnumerateArray())
            .Select(call => call.GetProperty("name").GetString()!),
    ];

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 600 && !condition(); i++)
        {
            await Task.Delay(100);
        }

        Assert.True(condition(), "timed out waiting");
    }

    [GeneratedRegex(@"\(pid (\d+)\)")]
    private static partial Regex PidMarker();
}
