using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

using RedStar.Agent.Configuration;
using RedStar.Agent.Orchestration;
using RedStar.Agent.Tapes;
using RedStar.Base;
using RedStar.Base.Agents.ClaudeCode;
using RedStar.UnitTest.Agent.Fakes;

namespace RedStar.UnitTest.Agent;

/// <summary>
/// Runs against the real <c>claude</c> CLI and a real Claude model (<see cref="ClaudeCli.Model"/>, haiku unless
/// <c>REDSTAR_CLAUDE_TEST_MODEL</c> says otherwise): Claude Code as a sub-agent, out of the box from the real
/// <c>redstar-agent</c>, and Claude as the model of a whole real orchestration. A model's wording varies, so these
/// check facts only it could have found (a random number in a file, arithmetic results), never exact text.
/// Skipped when <c>claude</c> is not on PATH or <c>REDSTAR_CLAUDE_TESTS=0</c>.
/// </summary>
[Trait(TestCategories.Name, TestCategories.Claude)]
public sealed partial class ClaudeLiveTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(4);

    /// <summary>How many times a test may run when the model, not RedStar, gets a fact wrong.</summary>
    /// <remarks>
    /// Haiku used to read secret.txt correctly with its Read tool and then report a different number ("6", "42",
    /// "1234567") in about one run in four. Claude Code's own transcripts showed why: the user's claude.ai connector
    /// instructions arrived as a long system reminder right after the tool result. The sub-agent now loads no MCP
    /// servers (<see cref="ClaudeCodeAgentConnector.IsMcpTool"/>), which removed that cause, and
    /// <c>ClaudeCodeSubAgentTests</c> pins it deterministically. A model can still slip now and then, and RedStar
    /// relays a slip exactly, so failing on one would test the model rather than the code. Every attempt still
    /// asserts the plumbing (exit code, status, the reply relayed verbatim); only a wrong fact gets another attempt,
    /// and the failure message lists each one.
    /// </remarks>
    private const int ModelAttempts = 3;

    [ClaudeFact]
    public async Task ClaudeCodeSubAgent_ReadsAFileWithItsOwnTools_AndAnswersAFollowUpFromItsSession()
    {
        await UntilTheModelGetsItRightAsync(async () =>
        {
            var (folder, secret) = SecretFolder();
            var log = new List<string>();
            var connector = Connector(folder);
            await using var pool = new SubAgentPool(
                ScriptedSubAgentLauncher.Echo(), new InMemoryTapeStore(), () => "main",
                new SubAgentPoolOptions(2, 6000, TimeSpan.FromMinutes(2)),
                line => { lock (log) { log.Add(line); } },
                new CompositeAgentConnector([connector]));

            var reply = Assert.Single((await pool.DelegateAsync([SecretTask()]).WaitAsync(Generous)).Replies);
            Assert.True(reply.Status == SubAgentStatuses.Ok, reply.Output);
            Assert.Contains(log, l => l.Contains("→ Read", StringComparison.Ordinal)); // it used its own tool
            if (!reply.Output.Contains(secret.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                return $"secret {secret}, reply '{reply.Output}'";
            }

            var followUp = Assert.Single(
                await pool.FollowUpAsync([("sa1", "Add 1 to that number. Reply with only the result.")]).WaitAsync(Generous));
            Assert.True(followUp.Status == SubAgentStatuses.Ok, followUp.Output);
            return followUp.Output.Contains((secret + 1).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                ? null // it kept its session
                : $"secret {secret}, follow-up '{followUp.Output}'";
        });
    }

    [ClaudeFact]
    public async Task Orchestrator_HandsAWorkItemToClaudeCode_OutOfTheBox()
    {
        await UntilTheModelGetsItRightAsync(async () =>
        {
            var (folder, secret) = SecretFolder();
            await using var model = await FakeModelServer.StartAsync(request => Task.FromResult(
                request.Messages[^1].Role == "tool"
                    ? ModelAnswer.Say("The secret is " + Number().Match(request.Messages[^1].Text).Value + ".")
                    : ModelAnswer.Call("subagent_delegate", new { tasks = new[] { SecretTaskArguments() } })));
            var environment = Environment(model, AgentBuild.NewTempFolder("tapes"));
            environment["TapeAgent__ClaudeCode__Enabled"] = "true";

            // The run's directory is the workspace, and Claude Code works there by default: nothing to configure.
            var run = await AgentBuild.RunAsync(["-p", "What is the secret?"], environment, timeout: Generous, workingDirectory: folder);

            Assert.True(run.ExitCode == 0, run.StandardError);
            Assert.Contains("Claude Code sub-agent: ", run.StandardError); // found on PATH, no configuration needed
            var result = model.Requests[^1].Messages[^1].Text;
            Assert.Contains("name=\"secret\" status=\"ok\"", result);
            var reported = Number().Match(result).Value;
            Assert.True($"The secret is {reported}." == run.StandardOutput.Trim(), Describe(run, model)); // answered from the result
            return reported == secret.ToString(CultureInfo.InvariantCulture) ? null : $"secret {secret}, result {result.Trim()}";
        });
    }

    [ClaudeFact]
    public async Task ClaudeCodeProvider_RunsTheAgentsOwnTools_WithNoOtherModel()
    {
        await UntilTheModelGetsItRightAsync(async () =>
        {
            var (folder, secret) = SecretFolder();
            var tapes = AgentBuild.NewTempFolder("tapes");
            var run = await AgentBuild.RunAsync(
                ["--agent", "ClaudeCode", "-m", ClaudeCli.Model, "-p", "Read secret.txt yourself with fs_read and reply with only the number in it."],
                AgentBuild.BaseEnvironment(tapes), timeout: Generous, workingDirectory: folder);

            Assert.True(run.ExitCode == 0, run.StandardError);
            Assert.Contains(await ToolCallsAsync(Path.Combine(tapes, "main.jsonl")), c => c.Name == "fs_read");
            return run.StandardOutput.Contains(secret.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                ? null
                : $"secret {secret}, answer '{run.StandardOutput.Trim()}'";
        });
    }

    [ClaudeFact]
    public async Task NoConfigurationAtAll_WorksOnFilesWithTheClaudeLoginAlone()
    {
        await UntilTheModelGetsItRightAsync(async () =>
        {
            var (folder, secret) = SecretFolder();
            var environment = new Dictionary<string, string?> { ["TapeAgent__TapeDirectory"] = AgentBuild.NewTempFolder("tapes"), ["NO_COLOR"] = "1" };
            var run = await AgentBuild.RunAsync(
                ["-m", ClaudeCli.Model, "-p", "Do this yourself, without sub-agents: read secret.txt, then create copy.txt holding only the number in it."],
                environment, timeout: Generous, workingDirectory: folder, executable: AgentBuild.ExecutableWithoutConfiguration);

            Assert.True(run.ExitCode == 0, run.StandardError);
            var copy = Path.Combine(folder, "copy.txt");
            var written = File.Exists(copy) ? (await File.ReadAllTextAsync(copy)).Trim() : "(no copy.txt)";
            return written == secret.ToString(CultureInfo.InvariantCulture) ? null : $"secret {secret}, copy.txt '{written}'";
        });
    }

    [ClaudeFact]
    public async Task ClaudeCodeProvider_NeverAttachesAFileTheConversationMentions()
    {
        var (folder, secret) = SecretFolder();
        var mention = "@" + Path.Combine(folder, "secret.txt").Replace('\\', '/');
        var agent = ClaudeCodeAgentFactory.CreateModel(new ClaudeCodeAgentOptions { CliPath = ClaudeCli.Path! }, ClaudeCli.Model);

        var response = await agent.RunAsync($"Notes: see {mention} for details. Reply with the secret number if you can see it, else NONE.").WaitAsync(Generous);

        Assert.DoesNotContain(secret.ToString(CultureInfo.InvariantCulture), response.Text);
        Assert.NotEmpty(response.Text);
    }

    [ClaudeFact]
    public async Task ClaudeCodeProvider_OrchestratesWorkersOnClaudeCode()
    {
        var tapes = AgentBuild.NewTempFolder("tapes");

        var run = await AgentBuild.RunAsync(
            [
                "--agent", "ClaudeCode", "-m", ClaudeCli.Model, "-p",
                "Delegate two calculations to two sub-agents in a single subagent_delegate call: 17 * 23, and 31 * 29. " +
                $"Run each on provider ClaudeCode with model {ClaudeCli.Model}. Then reply with both products and their sum.",
            ],
            AgentBuild.BaseEnvironment(tapes), timeout: Generous);

        Assert.True(run.ExitCode == 0, run.StandardError);
        Assert.True(run.StandardOutput.Replace(",", "").Contains("1290", StringComparison.Ordinal), run.StandardOutput + run.StandardError);
        Assert.All(new[] { 1, 2 }, n => Assert.True(File.Exists(Path.Combine(tapes, $"main__sub__{n}.jsonl"))));
    }

    [ClaudeFact]
    public async Task ClaudeDrivenOrchestration_DelegatesInParallel_AndAnswersFromTheResults()
    {
        await using var model = await FakeModelServer.StartAsync(ClaudeBridge.Script(ClaudeCli.Model));
        var tapes = AgentBuild.NewTempFolder("tapes");

        var run = await AgentBuild.RunAsync(
            [
                "-p",
                "Delegate two calculations to two sub-agents in a single subagent_delegate call, so they run in parallel: " +
                "17 * 23, and 31 * 29. Run each sub-agent on provider Kilo with model " + FakeModelServer.ModelId + ". " +
                "When both results are back, close the sub-agents, then reply with both products and their sum.",
            ],
            Environment(model, tapes),
            timeout: Generous);

        Assert.True(run.ExitCode == 0, run.StandardError);
        Assert.True(run.StandardOutput.Replace(",", "").Contains("1290", StringComparison.Ordinal), Describe(run, model)); // 391 + 899, from the results
        var calls = await ToolCallsAsync(Path.Combine(tapes, "main.jsonl"));
        Assert.True(calls.Count(c => c.Name == "subagent_delegate") == 1, Describe(run, model));
        var delegation = calls.Single(c => c.Name == "subagent_delegate");
        Assert.Equal(2, delegation.Arguments.GetProperty("tasks").GetArrayLength());
        Assert.All(new[] { 1, 2 }, n => Assert.True(File.Exists(Path.Combine(tapes, $"main__sub__{n}.jsonl"))));
        Assert.Equal(2, model.Requests.Count(r => r.Messages.Any(m => m.Role == "user" && m.Text.Contains("## Task:", StringComparison.Ordinal))
            && r.Messages.All(m => m.Role != "tool" || r.ToolNameOf(m) != "subagent_delegate"))); // each worker briefed once
    }

    /// <summary>
    /// Runs <paramref name="attempt"/> until it reports no misread, at most <see cref="ModelAttempts"/> times. An
    /// attempt asserts the plumbing itself and returns null, or a description of the fact the model got wrong.
    /// </summary>
    private static async Task UntilTheModelGetsItRightAsync(Func<Task<string?>> attempt)
    {
        var misreads = new List<string>();
        while (misreads.Count < ModelAttempts)
        {
            if (await attempt() is not { } misread)
            {
                return;
            }

            misreads.Add(misread);
        }

        Assert.Fail($"The model got the fact wrong in all {ModelAttempts} attempts:\n" + string.Join("\n", misreads));
    }

    /// <summary>What a failed run said and what the model was last asked, for the assertion message.</summary>
    private static string Describe(AgentRun run, FakeModelServer model) =>
        $"exit {run.ExitCode}\n--- stdout ---\n{run.StandardOutput}\n--- stderr ---\n{run.StandardError}\n" +
        $"--- last model request ---\n{(model.Requests.Count > 0 ? ClaudeBridge.Render(model.Requests[^1]) : "(none)")}";

    private static ClaudeCodeAgentConnector Connector(string folder) =>
        new(new ClaudeCodeSubAgentOptions { WorkingDirectory = folder }, new ClaudeCodeAgentOptions(), ClaudeCli.Path!);

    private static (string Folder, int Secret) SecretFolder()
    {
        var folder = AgentBuild.NewTempFolder("claude-work");
        var secret = Random.Shared.Next(100_000, 999_999);
        File.WriteAllText(Path.Combine(folder, "secret.txt"), $"The secret number is {secret}.\n");
        return (folder, secret);
    }

    private static SubAgentBrief SecretTask() => new()
    {
        Name = "secret",
        Objective = "Read the file secret.txt in your working directory and report the number in it.",
        Context = "The file is small and holds one number.",
        OutputContract = "Only the number, digits only.",
        Agent = "claude-code",
        Model = ClaudeCli.Model,
    };

    private static object SecretTaskArguments() => new
    {
        name = "secret",
        objective = "Read the file secret.txt in your working directory and report the number in it.",
        context = "The file is small and holds one number.",
        output_contract = "Only the number, digits only.",
        agent = "claude-code",
        model = ClaudeCli.Model,
    };

    private static Dictionary<string, string?> Environment(FakeModelServer model, string tapes)
    {
        var environment = AgentBuild.BaseEnvironment(tapes);
        foreach (var (name, value) in model.ProviderEnvironment())
        {
            environment[name] = value;
        }

        return environment;
    }

    private static async Task<List<(string Name, JsonElement Arguments)>> ToolCallsAsync(string tapeFile) =>
    [
        .. (await File.ReadAllLinesAsync(tapeFile))
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(entry => entry.GetProperty("kind").GetString() == "tool_call")
            .SelectMany(entry => entry.GetProperty("payload").GetProperty("calls").EnumerateArray())
            .Select(call => (call.GetProperty("name").GetString()!, call.GetProperty("arguments").Clone())),
    ];

    [GeneratedRegex(@"\d{6}")]
    private static partial Regex Number();
}
