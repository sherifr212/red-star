using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

using RedStar.Agent.Configuration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;
using RedStar.Agent.Tools;
using RedStar.UnitTest.Agent.Fakes;

namespace RedStar.UnitTest.Agent;

[Trait(TestCategories.Name, TestCategories.Runtime)]
public sealed class TapeAgentRunnerTests
{
    private static (TapeAgentRunner Runner, TapeSession Session) Build(
        ScriptedChatClient client, TapeAgentOptions? options = null)
    {
        var session = new TapeSession(new InMemoryTapeStore(), "s1");
        var tools = new TapeTools(session, allowCrossSession: false);
        var agent = client.AsAIAgent(new ChatClientAgentOptions { ChatOptions = new ChatOptions { Instructions = "test" } });
        return (new TapeAgentRunner(agent, session, tools, options ?? new TapeAgentOptions()), session);
    }

    [Fact]
    public async Task PlainAnswer_IsRecordedAfterSessionStartAndUserMessage()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Text("hi there"));
        var (runner, session) = Build(client);

        var result = await runner.RunAsync("hello");

        Assert.Equal("hi there", result.FinalText);
        Assert.Equal(1, result.Steps);
        var entries = await session.Current.ReadAsync();
        Assert.Equal(Tape.SessionStartAnchor, entries[0].AnchorName);
        Assert.Equal(["user", "assistant"], entries.Skip(1).Select(e => e.Payload.GetProperty("role").GetString()));
        Assert.Contains(client.Options[0]!.Tools!, t => t.Name == TapeTools.Handoff);
    }

    [Fact]
    public async Task HandoffToolCall_IsRunByTheRunner_AndTheNextStepSeesOnlyTheInheritedState()
    {
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("c1", TapeTools.Handoff, new()
            {
                ["phase"] = "implement",
                ["summary"] = "User wants a haiku about tapes.",
                ["next_steps"] = new[] { "write it" },
                ["source_ids"] = new[] { 2 },
            }),
            ScriptedChatClient.Text("Append, never erase"));
        var (runner, session) = Build(client);

        var result = await runner.RunAsync("write a haiku about tapes");

        Assert.Equal("Append, never erase", result.FinalText);
        Assert.Equal(2, result.Steps);
        Assert.Equal(2, client.Calls.Count);

        var entries = await session.Current.ReadAsync();
        var anchor = Assert.Single(entries, e => e.AnchorName == "handoff/implement");
        Assert.Equal([2L], anchor.GetAnchorState()!.SourceIds);
        Assert.Single(entries, e => e.Kind == TapeEntryKinds.ToolCall);
        Assert.Single(entries, e => e.Kind == TapeEntryKinds.ToolResult);

        // Step 2's context was rebuilt from the tape: it starts at the new anchor, so the original user
        // message is gone from it and the inherited state leads.
        var secondCall = client.Calls[1];
        var text = string.Join("\n", secondCall.Select(m => m.Text));
        Assert.DoesNotContain("write a haiku about tapes", text);
        Assert.Contains("User wants a haiku about tapes.", text);
        Assert.Equal(ChatRole.User, secondCall[0].Role);
    }

    [Fact]
    public async Task ToolCalls_AreRecordedAsCallAndResultPairs_AndReplayedToTheModel()
    {
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("c1", TapeTools.Info, new()),
            ScriptedChatClient.Text("done"));
        var (runner, _) = Build(client);

        await runner.RunAsync("how big is the tape?");

        var second = client.Calls[1];
        Assert.Contains(second, m => m.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == "c1"));
        var result = second.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.Contains("\"entries\"", result.Result?.ToString());
    }

    [Fact]
    public async Task StepLimit_StopsTheRun_AndRecordsAnError()
    {
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("c1", TapeTools.Info, new()),
            ScriptedChatClient.Call("c2", TapeTools.Info, new()));
        var (runner, session) = Build(client, new TapeAgentOptions { MaxStepsPerRun = 2 });

        var result = await runner.RunAsync("loop");

        Assert.True(result.HitStepLimit);
        var entries = await session.Current.ReadAsync();
        Assert.Equal(TapeEntryKinds.Error, entries[^1].Kind);
    }

    [Fact]
    public async Task OverBudgetView_IsCompactedIntoAnAutoHandoffAnchor_WithoutDeletingHistory()
    {
        var client = new ScriptedChatClient(
            ScriptedChatClient.Text("answer one " + new string('x', 400)),
            ScriptedChatClient.Text("answer two " + new string('y', 400)),
            ScriptedChatClient.Text("{\"summary\": \"Two questions answered (#2-#5).\", \"next_steps\": [\"answer the third\"]}"),
            ScriptedChatClient.Text("answer three"));
        var (runner, session) = Build(client, new TapeAgentOptions { ContextBudgetTokens = 100 });

        await runner.RunAsync("question one");
        await runner.RunAsync("question two");
        var countBefore = (await session.Current.ReadAsync()).Count;
        var result = await runner.RunAsync("question three");

        Assert.Equal("answer three", result.FinalText);
        var entries = await session.Current.ReadAsync();
        var anchor = Assert.Single(entries, e => e.AnchorName == TapeAgentRunner.AutoHandoffAnchor);
        var state = anchor.GetAnchorState()!;
        Assert.Equal("Two questions answered (#2-#5).", state.Summary);
        Assert.Equal(["answer the third"], state.NextSteps);
        Assert.Equal(TapeOrigins.Runtime, state.Owner);
        Assert.NotEmpty(state.SourceIds);
        Assert.True(entries.Count > countBefore);
        Assert.Contains(entries, e => e.Payload.TryGetProperty("content", out var c) && c.GetString() == "question one"); // still on the tape

        var finalCall = client.Calls[^1];
        Assert.DoesNotContain("question one", string.Join("\n", finalCall.Select(m => m.Text)));
    }

    [Theory]
    [InlineData("```json\n{\"summary\":\"s\",\"next_steps\":[\"a\",\"b\"]}\n```", "s", 2)]
    [InlineData("not json at all", "not json at all", 0)]
    [InlineData("{\"next_steps\":[]}", "{\"next_steps\":[]}", 0)]
    public void ParseCompaction_ToleratesFencesAndFallsBackToRawText(string text, string summary, int steps)
    {
        var (parsedSummary, nextSteps) = TapeAgentRunner.ParseCompaction(text);

        Assert.Equal(summary, parsedSummary);
        Assert.Equal(steps, nextSteps.Count);
    }
}