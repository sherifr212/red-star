using System.Text;
using System.Text.Json;

using A2A;

using Microsoft.Agents.AI;
using Microsoft.Agents.AI.A2A;
using Microsoft.Extensions.AI;

using RedStar.Agent.Configuration;
using RedStar.Agent.Orchestration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;
using RedStar.Agent.Tools;
using RedStar.UnitTest.Agent.Fakes;

namespace RedStar.UnitTest.Agent;

/// <summary>The worker side, driven through MAF's A2A client against a real A2A endpoint in memory.</summary>
[Trait(TestCategories.Name, TestCategories.Orchestration)]
public sealed class SubAgentWorkerTests
{
    private static readonly SubAgentBrief Brief = new()
    {
        Name = "count-words",
        Objective = "Count the words in the given sentence.",
        Context = "Sentence: \"append never erase\"",
        OutputContract = "Only the number, as digits.",
        Constraints = ["Do not explain."],
    };

    private sealed record Turn(string Status, string Text, bool Truncated, List<string> Progress, bool Final);

    private sealed class Harness : IAsyncDisposable
    {
        public required InMemoryA2AConnection Connection { get; init; }

        public required TapeSession Session { get; init; }

        public required AgentSession A2ASession { get; init; }

        public static async Task<Harness> StartAsync(ScriptedChatClient client, int replyMaxChars = 6000, TapeAgentOptions? options = null)
        {
            var session = new TapeSession(new InMemoryTapeStore(), "main__sub__1");
            var agent = client.AsAIAgent(new ChatClientAgentOptions { ChatOptions = new ChatOptions { Instructions = "sub" } });
            var runner = new TapeAgentRunner(agent, session, new TapeTools(session, allowCrossSession: false), options ?? new TapeAgentOptions());
            var connection = await InMemoryA2AConnection.StartAsync(new SubAgentWorker(runner, replyMaxChars), "main__sub__1");
            return new Harness { Connection = connection, Session = session, A2ASession = await connection.Agent.CreateSessionAsync() };
        }

        /// <summary>Runs one turn the way the pool does, collecting progress notes, the reply and its final status.</summary>
        public async Task<Turn> SendAsync(string text, AgentSession? session = null)
        {
            var progress = new List<string>();
            var content = new StringBuilder();
            SubAgentUpdate? final = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await foreach (var update in Connection.Agent.RunStreamingAsync(text, session ?? A2ASession, cancellationToken: timeout.Token))
            {
                var u = SubAgentUpdate.Classify(update);
                switch (u.Kind)
                {
                    case SubAgentUpdateKind.Progress when u.Text.Length > 0:
                        progress.Add(u.Text);
                        break;
                    case SubAgentUpdateKind.Content:
                        content.Append(u.Text);
                        break;
                    case SubAgentUpdateKind.Final:
                        final = u;
                        break;
                }
            }

            return new Turn(
                final?.Status ?? "(none)", content.Length > 0 ? content.ToString() : final?.Text ?? "", final?.Truncated == true, progress,
                final is not null);
        }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    [Fact]
    public async Task Task_RepliesWithOnlyTheFinalAnswer_AndKeepsReasoningAndToolTrafficOnItsOwnTape()
    {
        var client = new ScriptedChatClient(
            [new TextReasoningContent("secret reasoning"), new FunctionCallContent("c1", TapeTools.Info, new Dictionary<string, object?>())],
            [new TextReasoningContent("more private thoughts"), new TextContent("3")]);
        await using var harness = await Harness.StartAsync(client);

        var reply = await harness.SendAsync(Brief.Render(6000));

        Assert.True(reply.Final);
        Assert.Equal(SubAgentStatuses.Ok, reply.Status);
        Assert.Equal("3", reply.Text);
        Assert.False(reply.Truncated);
        Assert.DoesNotContain("secret", string.Join(" ", reply.Progress));

        // The brief is the sub-agent's whole opening context: objective, context, constraints and the contract.
        var opening = string.Join("\n", client.Calls[0].Select(m => m.Text));
        Assert.Contains(Brief.Objective, opening);
        Assert.Contains(Brief.Context, opening);
        Assert.Contains("Do not explain.", opening);
        Assert.Contains("## Required reply", opening);
        Assert.Contains(Brief.OutputContract, opening);

        // The work stayed on the sub-agent's own tape.
        var entries = await harness.Session.Current.ReadAsync();
        Assert.Single(entries, e => e.Kind == TapeEntryKinds.ToolCall);
        Assert.Single(entries, e => e.Kind == TapeEntryKinds.ToolResult);
    }

    [Fact]
    public async Task FollowUp_InTheSameA2AContext_ContinuesOnTheSameTape()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Text("3"), ScriptedChatClient.Text("append, never, erase"));
        await using var harness = await Harness.StartAsync(client);

        await harness.SendAsync(Brief.Render(6000));
        var reply = await harness.SendAsync(SubAgentBrief.RenderFollowUp("List the words, comma separated.", 6000));

        Assert.Equal("append, never, erase", reply.Text);
        Assert.NotNull(((A2AAgentSession)harness.A2ASession).ContextId);
        var followUpView = string.Join("\n", client.Calls[1].Select(m => m.Text));
        Assert.Contains("[orchestrator follow-up]", followUpView);
        Assert.Contains("List the words, comma separated.", followUpView);
        Assert.Contains(Brief.Objective, followUpView); // it kept its own working context
    }

    [Fact]
    public async Task AnotherConversation_IsRejected_SoTwoContextsNeverShareOneTape()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Text("3"));
        await using var harness = await Harness.StartAsync(client);
        await harness.SendAsync(Brief.Render(6000));

        var other = await harness.SendAsync("hello", await harness.Connection.Agent.CreateSessionAsync());

        Assert.Equal(SubAgentStatuses.Error, other.Status);
        Assert.Contains("one conversation", other.Text);
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task OverLongReply_IsCondensedOnRequest()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Text(new string('x', 500)), ScriptedChatClient.Text("short"));
        await using var harness = await Harness.StartAsync(client, replyMaxChars: 200);

        var reply = await harness.SendAsync(Brief.Render(200));

        Assert.Equal("short", reply.Text);
        Assert.False(reply.Truncated);
        Assert.Contains("the limit is 200", string.Join("\n", client.Calls[1].Select(m => m.Text)));
    }

    [Fact]
    public async Task ReplyStillTooLongAfterCondensing_IsCutToTheLimit_AndFlagged()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Text(new string('x', 500)), ScriptedChatClient.Text(new string('y', 400)));
        await using var harness = await Harness.StartAsync(client, replyMaxChars: 200);

        var reply = await harness.SendAsync(Brief.Render(200));

        Assert.Equal(new string('y', 200), reply.Text);
        Assert.True(reply.Truncated);
    }

    [Fact]
    public async Task StepLimit_AsksOnceForABestEffortReply_AndReportsItWithTheStepLimitStatus()
    {
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("c1", TapeTools.Info, new()), ScriptedChatClient.Call("c2", TapeTools.Info, new()),
            ScriptedChatClient.Text("3 (unverified)"));
        await using var harness = await Harness.StartAsync(client, options: new TapeAgentOptions { MaxStepsPerRun = 2 });

        var reply = await harness.SendAsync(Brief.Render(6000));

        Assert.Equal(SubAgentStatuses.StepLimit, reply.Status);
        Assert.Equal("3 (unverified)", reply.Text);
        Assert.Contains("ran out of steps", string.Join("\n", client.Calls[^1].Select(m => m.Text)));
    }

    [Fact]
    public async Task StepLimit_WithoutABestEffortReply_SaysSo()
    {
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("c1", TapeTools.Info, new()), ScriptedChatClient.Call("c2", TapeTools.Info, new()),
            ScriptedChatClient.Call("c3", TapeTools.Info, new()), ScriptedChatClient.Call("c4", TapeTools.Info, new()));
        await using var harness = await Harness.StartAsync(client, options: new TapeAgentOptions { MaxStepsPerRun = 2 });

        var reply = await harness.SendAsync(Brief.Render(6000));

        Assert.Equal(SubAgentStatuses.StepLimit, reply.Status);
        Assert.Contains("ran out of steps without a reply", reply.Text);
    }

    [Fact]
    public async Task Progress_ReportsStepsAndToolNames_ButNeverToolArgumentsOrResults()
    {
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("c1", TapeTools.Search, new() { ["query"] = "secret-query" }),
            ScriptedChatClient.Text("3"));
        await using var harness = await Harness.StartAsync(client);

        var reply = await harness.SendAsync(Brief.Render(6000));

        Assert.Equal("3", reply.Text);
        Assert.Equal(["→ tape_search", "step 2"], reply.Progress);
        Assert.DoesNotContain(reply.Progress, p => p.Contains("secret-query", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ModelFailure_IsAFailedTask_WithTheReason_AndTheWorkerKeepsServing()
    {
        var client = new ScriptedChatClient(); // runs out of responses on the first call
        await using var harness = await Harness.StartAsync(client);

        var reply = await harness.SendAsync(Brief.Render(6000));
        var again = await harness.SendAsync(SubAgentBrief.RenderFollowUp("still there?", 6000));

        Assert.Equal(SubAgentStatuses.Error, reply.Status);
        Assert.Contains("ran out of scripted responses", reply.Text);
        Assert.True(again.Final); // answered (with another failure), not dead
    }

    [Fact]
    public async Task AgentCard_DescribesAStreamingJsonRpcAgent_AtTheEndpoint()
    {
        await using var harness = await Harness.StartAsync(new ScriptedChatClient());

        var card = await new A2ACardResolver(harness.Connection.Endpoint, harness.Connection.Http).GetAgentCardAsync();

        Assert.Equal("main__sub__1", card.Name);
        Assert.True(card.Capabilities.Streaming);
        var endpoint = Assert.Single(card.SupportedInterfaces);
        Assert.Equal(ProtocolBindingNames.JsonRpc, endpoint.ProtocolBinding);
        Assert.Equal(harness.Connection.Endpoint.ToString(), endpoint.Url);
    }

    [Fact]
    public void Brief_RequiresAnObjectiveAndAnOutputContract()
    {
        Assert.Throws<ArgumentException>(() => (Brief with { Objective = " " }).Validate());
        var ex = Assert.Throws<ArgumentException>(() => (Brief with { OutputContract = "" }).Validate());
        Assert.Contains("output_contract", ex.Message);
    }

    [Theory]
    [InlineData("abcdef", 4, "abcd")]
    [InlineData("abc", 10, "abc")]
    [InlineData("ab\U0001F600cd", 3, "ab")]    // the cut would fall between the emoji's two halves: drop the whole emoji
    [InlineData("ab\U0001F600cd", 4, "ab\U0001F600")]
    [InlineData("\U0001F600", 1, "")]
    public void Truncate_NeverSplitsASurrogatePair(string text, int maxChars, string expected)
    {
        var cut = SubAgentBrief.Truncate(text, maxChars);

        Assert.Equal(expected, cut);
        Assert.False(cut.Length > 0 && char.IsHighSurrogate(cut[^1]));
    }

    [Fact]
    public void Classify_ReadsTaskEvents_AndTreatsAPlainMessageAsTheWholeReply()
    {
        // Metadata is read from the raw event's Metadata dict (not from update.AdditionalProperties):
        // that way an MAF change to AdditionalProperties mapping breaks status, truncated and event all at once,
        // making the upgrade-time failure obvious and the fix in one place (M-5 fix).
        static AgentResponseUpdate Update(object raw, string text = "")
        {
            return new AgentResponseUpdate { RawRepresentation = raw, Contents = text.Length > 0 ? [new TextContent(text)] : [] };
        }

        static TaskStatusUpdateEvent Status(TaskState state, Dictionary<string, JsonElement>? metadata = null)
        {
            var e = new TaskStatusUpdateEvent { TaskId = "t", ContextId = "c", Status = new A2A.TaskStatus { State = state } };
            if (metadata is not null)
            {
                e.Metadata = metadata;
            }

            return e;
        }

        Assert.Equal(SubAgentUpdateKind.Progress, SubAgentUpdate.Classify(Update(Status(TaskState.Working), "step 2")).Kind);
        Assert.Equal(
            SubAgentUpdateKind.Content,
            SubAgentUpdate.Classify(Update(new TaskArtifactUpdateEvent { TaskId = "t", ContextId = "c", Artifact = new Artifact() }, "x")).Kind);

        // Metadata travels on the raw event, not on AdditionalProperties (M-5: uniform source for all three keys).
        var done = SubAgentUpdate.Classify(Update(Status(TaskState.Completed, SubAgentA2A.FinalMetadata(SubAgentStatuses.StepLimit, truncated: true))));
        Assert.Equal((SubAgentUpdateKind.Final, SubAgentStatuses.StepLimit, true), (done.Kind, done.Status, done.Truncated));

        var plain = SubAgentUpdate.Classify(Update(Status(TaskState.Completed)));
        Assert.Equal(SubAgentStatuses.Ok, plain.Status); // an agent that sends no RedStar metadata is simply ok

        Assert.Equal(SubAgentStatuses.Error, SubAgentUpdate.Classify(Update(Status(TaskState.Rejected), "no")).Status);
        Assert.Equal(SubAgentStatuses.InputRequired, SubAgentUpdate.Classify(Update(Status(TaskState.InputRequired), "which one?")).Status);

        var message = SubAgentUpdate.Classify(Update(SubAgentA2A.AgentMessage("the answer"), "the answer"));
        Assert.Equal((SubAgentUpdateKind.Final, "the answer"), (message.Kind, message.Text));
    }
}