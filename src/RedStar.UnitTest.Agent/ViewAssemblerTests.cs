using System.Text.Json;

using Microsoft.Extensions.AI;

using RedStar.Agent.Context;
using RedStar.Agent.Tapes;

namespace RedStar.UnitTest.Agent;

[Trait(TestCategories.Name, TestCategories.Context)]
public sealed class ViewAssemblerTests
{
    private static readonly JsonElement NoArgs = JsonDocument.Parse("{}").RootElement;

    [Fact]
    public async Task View_StartsStrictlyAfterLastAnchor_AndOpensWithInheritedState()
    {
        var tape = new Tape(new InMemoryTapeStore(), "s1");
        await tape.AppendMessageAsync("user", "old question", TapeOrigins.User);
        await tape.AppendMessageAsync("assistant", "old answer", TapeOrigins.Agent);
        await tape.HandoffAsync("handoff/implement", new AnchorState { Phase = "implement", Summary = "Discovery done.", SourceIds = [1, 2] });
        await tape.AppendMessageAsync("user", "new question", TapeOrigins.User);

        var view = ViewAssembler.Assemble(await tape.ReadAsync());

        Assert.Equal("implement", view.Phase);
        Assert.Single(view.Entries, e => e.Kind == TapeEntryKinds.Message);
        var all = string.Join("\n", view.Messages.Select(m => m.Text));
        Assert.DoesNotContain("old question", all);
        Assert.Contains("Discovery done.", all);
        Assert.Contains("new question", all);
        Assert.Equal(ChatRole.User, view.Messages[0].Role);
        Assert.StartsWith("[tape] Inherited state", view.Messages[0].Text);
    }

    [Fact]
    public async Task EverythingOrigin_IncludesHistoryBeforeAnchors()
    {
        var tape = new Tape(new InMemoryTapeStore(), "s1");
        await tape.AppendMessageAsync("user", "old question", TapeOrigins.User);
        await tape.AppendAnchorAsync("checkpoint", null, TapeOrigins.Runtime);
        await tape.AppendMessageAsync("user", "new question", TapeOrigins.User);

        var view = ViewAssembler.Assemble(await tape.ReadAsync(), ViewOrigin.Everything);

        Assert.Contains("old question", string.Join("\n", view.Messages.Select(m => m.Text)));
    }

    [Fact]
    public async Task EntriesWithContextFalse_AreExcluded()
    {
        var tape = new Tape(new InMemoryTapeStore(), "s1");
        await tape.AppendMessageAsync("user", "visible", TapeOrigins.User);
        await tape.AppendEventAsync("telemetry", new { x = 1 }, TapeOrigins.Runtime);
        await tape.AppendErrorAsync("boom", "test");

        var view = ViewAssembler.Assemble(await tape.ReadAsync());

        Assert.Single(view.Entries);
    }

    [Fact]
    public async Task HandoffMidStep_DropsTheOrphanedToolResult_AndStillOpensWithUser()
    {
        // The model calls tape_handoff: tool_call (before anchor), anchor + event, tool_result (after anchor).
        var tape = new Tape(new InMemoryTapeStore(), "s1");
        await tape.AppendMessageAsync("user", "do the thing", TapeOrigins.User);
        await tape.AppendToolCallAsync([new RecordedToolCall("c1", "tape_handoff", NoArgs)]);
        await tape.HandoffAsync("handoff/verify", new AnchorState { Phase = "verify", Summary = "Built it." });
        await tape.AppendToolResultAsync([new RecordedToolResult("c1", "tape_handoff", "{\"ok\":true}")]);

        var view = ViewAssembler.Assemble(await tape.ReadAsync());

        Assert.DoesNotContain(view.Messages, m => m.Contents.OfType<FunctionResultContent>().Any());
        Assert.DoesNotContain(view.Messages, m => m.Contents.OfType<FunctionCallContent>().Any());
        Assert.Equal(ChatRole.User, view.Messages[0].Role);
        Assert.Contains("Built it.", view.Messages[0].Text);
    }

    [Fact]
    public async Task ToolCallAndResult_ProjectAsAPair_AndCorrectionsWaitUntilTheBatchCloses()
    {
        var tape = new Tape(new InMemoryTapeStore(), "s1");
        var first = await tape.AppendMessageAsync("user", "q", TapeOrigins.User);
        await tape.AppendToolCallAsync([new RecordedToolCall("c1", "tape_correct", NoArgs)]);
        await tape.CorrectAsync(first.Id, "I meant r", TapeOrigins.Agent); // written while the call is open
        await tape.AppendToolResultAsync([new RecordedToolResult("c1", "tape_correct", "ok")]);

        var view = ViewAssembler.Assemble(await tape.ReadAsync());
        var roles = view.Messages.Select(m => m.Role).ToList();

        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.User], roles);
        Assert.Equal("c1", view.Messages[1].Contents.OfType<FunctionCallContent>().Single().CallId);
        Assert.Equal("c1", view.Messages[2].Contents.OfType<FunctionResultContent>().Single().CallId);
        Assert.Contains("I meant r", view.Messages[3].Text);
    }

    [Fact]
    public async Task EmptyViewAfterStatelessAnchor_StillHasAUserTurn()
    {
        var tape = new Tape(new InMemoryTapeStore(), "s1");
        await tape.EnsureSessionStartAsync();

        var view = ViewAssembler.Assemble(await tape.ReadAsync());

        var message = Assert.Single(view.Messages);
        Assert.Equal(ChatRole.User, message.Role);
    }
}