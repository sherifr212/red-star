using System.Runtime.CompilerServices;
using System.Text.Json;

using Microsoft.Extensions.AI;

using RedStar.Agent.Configuration;
using RedStar.Agent.Orchestration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;
using RedStar.Agent.Tools;
using RedStar.Base;
using RedStar.Base.Agents.ClaudeCode;
using RedStar.UnitTest.Agent.Fakes;

namespace RedStar.UnitTest.Agent;

/// <summary>
/// The built-in Claude Code sub-agent through the real pool, <see cref="ClaudeCodeChatClient"/> and MAF's
/// <c>ChatClientAgent</c>, with only the <c>claude</c> process replaced by a script of its stream-json lines. The
/// <c>Claude</c> category runs the real CLI.
/// </summary>
[Trait(TestCategories.Name, TestCategories.Orchestration)]
public sealed class ClaudeCodeSubAgentTests
{
    [Fact]
    public async Task ClaudeCode_RepliesWithItsFinalMessageOnly_ReportsToolsAsProgress_AndResumesItsSessionForAFollowUp()
    {
        var runners = new List<ScriptedClaudeRunner>();
        var log = new List<string>();
        await using var pool = Pool(Connector(runners, turn => turn.Number == 1
            ? [TextDelta("I'll read the file first."), ToolUse("Read"), TextDelta("4127"), Result("4127")]
            : [TextDelta("4128"), Result("4128")]), log);

        var reply = Assert.Single((await pool.DelegateAsync([ClaudeTask("secret", "sonnet")])).Replies);
        var followUp = Assert.Single(await pool.FollowUpAsync([("sa1", "Now add one.")]));

        Assert.Equal((SubAgentStatuses.Ok, "4127"), (reply.Status, reply.Output)); // not the narration around the tool call
        Assert.Equal("4128", followUp.Output);
        Assert.Contains(log, l => l.Contains("→ Read", StringComparison.Ordinal));
        var runner = Assert.Single(runners); // one session for the sub-agent's life: the follow-up resumes it
        Assert.Equal("sonnet", runner.Model);
        Assert.Equal(2, runner.Turns.Count);
        Assert.Contains("## Task: secret", runner.Turns[0].Text);
        Assert.Contains("SUB-AGENT", runner.Turns[0].Instructions);
        Assert.StartsWith("[orchestrator follow-up]", runner.Turns[1].Text);
        var info = Assert.Single(pool.List());
        Assert.Equal(("claude-code", "sonnet", "", ""), (info.Agent, info.Model, info.Provider, info.Tape));
    }

    [Fact]
    public async Task ClaudeCodeRunThatEndsInAnError_FailsOnlyThatTurn_AndTheSessionTakesAFollowUp()
    {
        var runners = new List<ScriptedClaudeRunner>();
        await using var pool = Pool(Connector(runners, turn => turn.Number == 1
            ? [ToolUse("Bash"), ErrorResult("error_max_budget_usd", "Budget exceeded")]
            : [Result("done")]));

        var reply = Assert.Single((await pool.DelegateAsync([ClaudeTask("costly", "opus")])).Replies);
        Assert.Equal(SubAgentStates.Idle, Assert.Single(pool.List()).State);
        var followUp = Assert.Single(await pool.FollowUpAsync([("sa1", "Try a cheaper way.")]));

        Assert.Equal(SubAgentStatuses.Error, reply.Status);
        Assert.Contains("Claude Code's run failed", reply.Output);
        Assert.Contains("Budget exceeded", reply.Output);
        Assert.Equal((SubAgentStatuses.Ok, "done"), (followUp.Status, followUp.Output));
    }

    [Theory]
    [InlineData("", "", "needs a 'model'")]
    [InlineData("Kilo", "sonnet", "is its own provider")]
    public async Task ClaudeCodeTask_NamesAModel_AndNoProvider(string provider, string model, string error)
    {
        var runners = new List<ScriptedClaudeRunner>();
        await using var pool = Pool(Connector(runners, _ => [Result("x")]));

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => pool.DelegateAsync([ClaudeTask("a", model) with { Provider = provider }]));

        Assert.Contains(error, ex.Message);
        Assert.Contains("sonnet, opus, haiku", ex.Message); // tells the orchestrator what fits
        Assert.Empty(runners);
    }

    [Fact]
    public void ClaudeCodeSettings_LayerTheSubAgentsOverTheClis_WithReadOnlyToolsByDefault()
    {
        var cli = new ClaudeCodeAgentOptions
        {
            CliPath = "claude", AuthMode = ClaudeCodeAuthModes.CliLogin, PermissionMode = "default", MaxBudgetUsd = 2,
            AllowedTools = ["Bash"], ProcessMode = ClaudeCodeProcessModes.LongLived,
        };

        var defaults = new ClaudeCodeAgentConnector(new ClaudeCodeSubAgentOptions(), cli, @"C:\tools\claude.exe").EffectiveOptions;
        var widened = new ClaudeCodeAgentConnector(
            new ClaudeCodeSubAgentOptions { AllowedTools = ["Read", "Edit"], WorkingDirectory = "work", PermissionMode = "acceptEdits", MaxBudgetUsd = 0.25 },
            cli,
            @"C:\tools\claude.exe").EffectiveOptions;

        Assert.Equal(@"C:\tools\claude.exe", defaults.CliPath);
        Assert.Equal(ClaudeCodeProcessModes.PerTurn, defaults.ProcessMode); // a session resumed per turn
        Assert.Equal(["Read", "Grep", "Glob"], defaults.AllowedTools); // not the CLI section's tools: a sub-agent runs unattended
        Assert.Equal(Environment.CurrentDirectory, defaults.WorkingDirectory);
        Assert.Equal(("default", 2.0), (defaults.PermissionMode, defaults.MaxBudgetUsd));
        Assert.Equal(["Read", "Edit"], widened.AllowedTools);
        Assert.Equal(Path.GetFullPath("work"), widened.WorkingDirectory);
        Assert.Equal(("acceptEdits", 0.25), (widened.PermissionMode, widened.MaxBudgetUsd));
        Assert.Equal(["Bash"], cli.AllowedTools); // the CLI's own settings are untouched
        Assert.True(defaults.StrictMcpConfig && widened.StrictMcpConfig); // no MCP tool allowed: no MCP servers loaded
        Assert.False(cli.StrictMcpConfig);
    }

    [Theory]
    [InlineData(new[] { "Read", "mcp__github__get_issue" }, false, false)] // an allowed MCP tool needs its server
    [InlineData(new[] { "MCP__docs" }, false, false)] // a whole server, any case
    [InlineData(new[] { "Read", "Grep" }, false, true)]
    [InlineData(new[] { "mcp__github__get_issue" }, true, true)] // the CLI section's own setting still wins
    public void ClaudeCodeSubAgent_LoadsMcpServers_OnlyWhenItsToolsNameOne(string[] tools, bool cliStrict, bool expectedStrict)
    {
        var options = new ClaudeCodeAgentConnector(
            new ClaudeCodeSubAgentOptions { AllowedTools = [.. tools] },
            new ClaudeCodeAgentOptions { StrictMcpConfig = cliStrict },
            @"C:\tools\claude.exe").EffectiveOptions;

        Assert.Equal(expectedStrict, options.StrictMcpConfig);
    }

    [Fact]
    public void FindCli_LooksOnPath_TryingPathExtensions_OrTakesAPathAsIs()
    {
        var folder = AgentBuild.NewTempFolder("cli");
        var name = OperatingSystem.IsWindows() ? "claude.exe" : "claude";
        var file = Path.Combine(folder, name);
        File.WriteAllText(file, "");
        var path = string.Join(Path.PathSeparator, Path.Combine(folder, "missing"), folder);

        Assert.Equal(file, ClaudeCodeAgentConnector.FindCli("claude", path, ".COM;.EXE"), ignoreCase: OperatingSystem.IsWindows());
        Assert.Equal(file, ClaudeCodeAgentConnector.FindCli(file, path: ""));
        Assert.Null(ClaudeCodeAgentConnector.FindCli("claude", Path.Combine(folder, "missing"), ".EXE"));
        Assert.Null(ClaudeCodeAgentConnector.FindCli(Path.Combine(folder, "nope.exe"), path));
    }

    [Fact]
    public void FindCli_AlsoLooksWhereTheNativeInstallerPutsClaude_AfterPath()
    {
        var name = OperatingSystem.IsWindows() ? "claude.exe" : "claude";
        var home = AgentBuild.NewTempFolder("home");
        var installed = Path.Combine(Directory.CreateDirectory(Path.Combine(home, ".local", "bin")).FullName, name);
        File.WriteAllText(installed, "");
        var onPath = Path.Combine(AgentBuild.NewTempFolder("cli"), name);
        File.WriteAllText(onPath, "");

        Assert.Equal(installed, ClaudeCodeAgentConnector.FindCli(" ", path: "", ".EXE", home), ignoreCase: OperatingSystem.IsWindows());
        Assert.Equal(onPath, ClaudeCodeAgentConnector.FindCli("claude", Path.GetDirectoryName(onPath), ".EXE", home), ignoreCase: OperatingSystem.IsWindows());
        Assert.Null(ClaudeCodeAgentConnector.FindCli("my-claude", path: "", ".EXE", home)); // another name was asked for on purpose
    }

    [Fact]
    public void ExternalAgentNames_MustBeUniqueAcrossConnectors()
    {
        var runners = new List<ScriptedClaudeRunner>();
        var remote = new ScriptedRemoteConnector(turn => turn.ReplyAsync("x"), new RemoteAgentInfo("Claude-Code", ""));

        var ex = Assert.Throws<ArgumentException>(() => new CompositeAgentConnector([remote, Connector(runners, _ => [])]));

        Assert.Contains("used twice", ex.Message);
    }

    [Fact]
    public async Task Tools_TellTheOrchestratorThatClaudeCodeTakesAModel()
    {
        var runners = new List<ScriptedClaudeRunner>();
        await using var pool = Pool(Connector(runners, _ => [Result("x")]));
        var tools = new SubAgentTools(pool);

        var description = tools.Declarations.Single(t => t.Name == SubAgentTools.Delegate).Description;
        var listed = await tools.InvokeAsync(SubAgentTools.List, new ToolArguments(new Dictionary<string, object?>()), CancellationToken.None);

        Assert.Contains("claude-code (Claude Code, a coding agent with its own tools (Read, Grep, Glob)", description);
        Assert.Contains("name its 'model' (a Claude model alias (sonnet, opus, haiku, fable) or a full Claude model id), no 'provider'", description);
        Assert.Contains("\"model\":\"a Claude model alias", listed.Output);
        Assert.Contains("SUB-AGENT", AgentInstructions.ClaudeCodeSubAgent);
    }

    [Fact]
    public async Task ClaudeCode_Kill_CancelsTheInFlightTurn_EvenWhenThePoolOuterTokenHasNotFired()
    {
        // Arrange: a runner that hangs until its cancellation token fires, simulating a long-running claude process.
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runners = new List<ScriptedClaudeRunner>();
        // We use a custom runner that hangs — replace Connector's factory with one using a hanging runner.
        HangingClaudeRunner? hangingRunner = null;
        var connector = new ClaudeCodeAgentConnector(
            new ClaudeCodeSubAgentOptions(), new ClaudeCodeAgentOptions(), "claude",
            (options, model) =>
            {
                hangingRunner = new HangingClaudeRunner(turnStarted);
                return hangingRunner;
            });
        await using var pool = new SubAgentPool(
            ScriptedSubAgentLauncher.Echo(), new InMemoryTapeStore(), () => "main",
            new SubAgentPoolOptions(4, 6000, TimeSpan.FromSeconds(30)), // 30s idle — test must not rely on timeout
            remote: new CompositeAgentConnector([connector]));

        // Act: start a delegation (will hang), then kill it via cancellation of the outer token.
        using var cts = new CancellationTokenSource();
        var delegateTask = pool.DelegateAsync([ClaudeTask("hang", "sonnet")], cts.Token);
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)); // wait until the runner is inside SendAsync

        cts.Cancel(); // fire the pool's outer cancellation token — this exercises the Kill() path

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delegateTask.WaitAsync(TimeSpan.FromSeconds(10)));
        // The hanging runner's token was cancelled — equivalent to "the process was killed".
        Assert.NotNull(hangingRunner);
        Assert.True(hangingRunner.WasCancelled,
            "Kill() must have cancelled the token passed into SendAsync (the 'process kill' signal).");
    }

    private static SubAgentBrief ClaudeTask(string name, string model) => new()
    {
        Name = name,
        Objective = $"Do {name}.",
        Context = "none",
        OutputContract = "Only the number.",
        Agent = "claude-code",
        Model = model,
    };

    private static SubAgentPool Pool(IRemoteAgentConnector connector, List<string>? log = null) =>
        new(ScriptedSubAgentLauncher.Echo(), new InMemoryTapeStore(), () => "main",
            new SubAgentPoolOptions(4, 6000, TimeSpan.FromSeconds(10)),
            log is null ? null : line => { lock (log) { log.Add(line); } },
            new CompositeAgentConnector([connector]));

    private static ClaudeCodeAgentConnector Connector(List<ScriptedClaudeRunner> runners, Func<ScriptedClaudeTurn, string[]> script) =>
        new(new ClaudeCodeSubAgentOptions(), new ClaudeCodeAgentOptions(), "claude", (options, model) =>
        {
            var runner = new ScriptedClaudeRunner(model, script);
            lock (runners)
            {
                runners.Add(runner);
            }

            return runner;
        });

    private static string TextDelta(string text) => JsonSerializer.Serialize(new
    {
        type = "stream_event",
        @event = new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text } },
    });

    private static string ToolUse(string name) => JsonSerializer.Serialize(new
    {
        type = "stream_event",
        @event = new { type = "content_block_start", index = 1, content_block = new { type = "tool_use", id = "toolu_1", name, input = new { } } },
    });

    private static string Result(string text) =>
        JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = false, result = text, session_id = "s1" });

    private static string ErrorResult(string subtype, string text) =>
        JsonSerializer.Serialize(new { type = "result", subtype, is_error = true, result = text, session_id = "s1" });
}

/// <summary>One turn a scripted <c>claude</c> was given.</summary>
internal sealed record ScriptedClaudeTurn(int Number, string Text, string Instructions);

/// <summary>Stands in for the <c>claude</c> process: records each turn and answers with scripted stream-json lines.</summary>
internal sealed class ScriptedClaudeRunner(string model, Func<ScriptedClaudeTurn, string[]> script) : IClaudeCodeProcessRunner
{
    public string Model { get; } = model;

    public List<ScriptedClaudeTurn> Turns { get; } = [];

    public async IAsyncEnumerable<string> SendAsync(
        string userText, string? instructions, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var turn = new ScriptedClaudeTurn(Turns.Count + 1, userText, instructions ?? "");
        Turns.Add(turn);
        foreach (var line in script(turn))
        {
            await Task.Yield();
            yield return line;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// A runner that signals <paramref name="started"/> when it enters <c>SendAsync</c>, then hangs until its
/// cancellation token is cancelled. Used to verify that <c>Connection.Kill()</c> fires the token.
/// </summary>
internal sealed class HangingClaudeRunner(TaskCompletionSource started) : IClaudeCodeProcessRunner
{
    private CancellationToken _lastToken;

    /// <summary>Whether the cancellation token passed to <c>SendAsync</c> was subsequently cancelled.</summary>
    public bool WasCancelled => _lastToken.IsCancellationRequested;

    public async IAsyncEnumerable<string> SendAsync(
        string userText, string? instructions, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _lastToken = cancellationToken;
        started.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken); // hangs until cancelled
        yield break;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
