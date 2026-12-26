using RedStar.UnitTest.Agent.Fakes;

namespace RedStar.UnitTest.Agent;

/// <summary>
/// <c>redstar-agent --agent ClaudeCode</c> as a user runs it: the real executable and workers, with only the
/// <c>claude</c> executable replaced by <see cref="FakeClaudeCli"/>. <see cref="ClaudeLiveTests"/> uses the real one.
/// </summary>
[Trait(TestCategories.Name, TestCategories.Processes)]
public sealed class ClaudeCodeProviderProcessTests
{
    [Fact]
    public async Task OneShotPrompt_RunsTheToolLoopOnTheClaudeCli()
    {
        var workspace = AgentBuild.NewTempFolder("claude-work");
        await File.WriteAllTextAsync(Path.Combine(workspace, "note.txt"), "the word is pelican");
        var claude = new FakeClaudeCli(
            ("the word is pelican", "The word is pelican."),
            ("", "Reading it. <tool_calls>[{\"name\":\"fs_read\",\"arguments\":{\"path\":\"note.txt\"}}]</tool_calls>"));

        var run = await AgentBuild.RunAsync(
            ["--agent", "ClaudeCode", "-m", "haiku", "-p", "What is the word?"], Environment(claude), workingDirectory: workspace);

        Assert.True(run.ExitCode == 0, run.StandardError);
        Assert.Equal("The word is pelican.", run.StandardOutput.Trim());
        Assert.Equal(2, claude.Requests.Count);
        Assert.All(claude.Requests, r =>
        {
            Assert.Contains("--model haiku", r.Arguments);
            Assert.Contains("--no-session-persistence", r.Arguments);
            Assert.Contains("deny", r.Arguments); // no @file mention in the conversation is expanded
            Assert.Contains("What is the word?", r.Request);
        });
    }

    [Fact]
    public async Task NoConfigurationAndNoFlags_RunsOnTheClaudeCliFoundOnPath_WorkersIncluded()
    {
        const string delegation =
            "<tool_calls>[{\"name\":\"subagent_delegate\",\"arguments\":{\"tasks\":[{\"name\":\"word\",\"objective\":\"Say the word.\"," +
            "\"context\":\"none\",\"output_contract\":\"one word\",\"provider\":\"ClaudeCode\",\"model\":\"haiku\"}]}}]</tool_calls>";
        var claude = new FakeClaudeCli(
            ("You are a SUB-AGENT", "pelican"),
            ("<result id=", "The sub-agent said pelican."),
            ("", delegation));

        var run = await AgentBuild.RunAsync(
            ["-p", "Delegate it."], BareEnvironment(claude), workingDirectory: AgentBuild.NewTempFolder("claude-work"),
            executable: AgentBuild.ExecutableWithoutConfiguration);

        Assert.True(run.ExitCode == 0, run.StandardError);
        Assert.Equal("The sub-agent said pelican.", run.StandardOutput.Trim());
        Assert.Contains("ClaudeCode (CLI default model)", run.StandardError.ReplaceLineEndings(" "));
        Assert.Equal(3, claude.Requests.Count);
        Assert.All(claude.Requests, r => Assert.Equal(
            r.Request.Contains("You are a SUB-AGENT", StringComparison.Ordinal), r.Arguments.Contains("--model", StringComparison.Ordinal))); // the agent leaves it to the CLI
    }

    [Fact]
    public async Task SignedOutCli_FailsTheTurn_SayingHowToSignIn()
    {
        var run = await AgentBuild.RunAsync(
            ["-p", "hi"], BareEnvironment(FakeClaudeCli.SignedOut()), executable: AgentBuild.ExecutableWithoutConfiguration);

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.StandardOutput.Trim());
        var error = string.Join(' ', run.StandardError.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Not logged in", error);
        Assert.Contains("claude auth login", error);
        Assert.DoesNotContain("exited with code 0", error);
    }

    [Fact]
    public async Task Orchestrator_DelegatesToAWorkerOnClaudeCode_WhichInheritsTheEnvironmentsSettings()
    {
        const string delegation =
            "<tool_calls>[{\"name\":\"subagent_delegate\",\"arguments\":{\"tasks\":[{\"name\":\"word\",\"objective\":\"Say the word.\"," +
            "\"context\":\"none\",\"output_contract\":\"one word\",\"provider\":\"ClaudeCode\",\"model\":\"haiku\"}]}}]</tool_calls>";
        var claude = new FakeClaudeCli(
            ("You are a SUB-AGENT", "pelican"),
            ("<result id=", "The sub-agent said pelican."),
            ("", delegation));

        var run = await AgentBuild.RunAsync(["--agent", "ClaudeCode", "-p", "Delegate it."], Environment(claude));

        Assert.True(run.ExitCode == 0, run.StandardError);
        Assert.Equal("The sub-agent said pelican.", run.StandardOutput.Trim());
        var requests = claude.Requests; // the worker found the CLI only through RedStar__Agents__ClaudeCode__CliPath
        Assert.Equal(3, requests.Count);
        Assert.Contains("--model haiku", Assert.Single(requests, r => r.Request.Contains("You are a SUB-AGENT", StringComparison.Ordinal)).Arguments);
        Assert.Contains(requests, r => r.Request.Contains("status=\"ok\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingCli_FailsAtStartup_SayingHowToFixIt()
    {
        var environment = AgentBuild.BaseEnvironment(AgentBuild.NewTempFolder("tapes"));
        environment["RedStar__Agents__ClaudeCode__CliPath"] = Path.Combine(AgentBuild.NewTempFolder("empty"), "claude");

        var run = await AgentBuild.RunAsync(["--agent", "ClaudeCode", "-p", "hi"], environment);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("claude CLI was not found", run.StandardError.ReplaceLineEndings(" "));
        Assert.Contains("claude auth login", run.StandardError.ReplaceLineEndings(" ").Replace("  ", " "));
        Assert.Contains("GoogleAI, LMStudio", run.StandardError.ReplaceLineEndings(" ").Replace("  ", " ")); // and what else could run
    }

    /// <summary>What a user with nothing configured has: <c>claude</c> on PATH. The tape folder is the one setting, so
    /// the test leaves the developer's own tapes alone.</summary>
    private static Dictionary<string, string?> BareEnvironment(FakeClaudeCli claude) => new()
    {
        ["PATH"] = Path.GetDirectoryName(claude.Path) + Path.PathSeparator + System.Environment.GetEnvironmentVariable("PATH"),
        ["TapeAgent__TapeDirectory"] = AgentBuild.NewTempFolder("tapes"),
        ["NO_COLOR"] = "1",
    };

    private static Dictionary<string, string?> Environment(FakeClaudeCli claude)
    {
        var environment = AgentBuild.BaseEnvironment(AgentBuild.NewTempFolder("tapes"));
        environment["RedStar__Agents__ClaudeCode__CliPath"] = claude.Path;
        return environment;
    }
}
