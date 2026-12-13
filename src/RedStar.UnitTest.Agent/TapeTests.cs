using System.Text.Json;

using RedStar.Agent.Tapes;

namespace RedStar.UnitTest.Agent;

[Trait(TestCategories.Name, TestCategories.Tapes)]
public sealed class TapeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "redstar-tape-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task JsonlStore_AssignsMonotonicIds_AndPersistsAcrossInstances()
    {
        var tape = new Tape(new JsonlTapeStore(_dir), "s1");
        var a = await tape.AppendMessageAsync("user", "hello", TapeOrigins.User);
        var b = await tape.AppendMessageAsync("assistant", "hi", TapeOrigins.Agent);

        Assert.Equal(1, a.Id);
        Assert.Equal(2, b.Id);

        var reopened = new Tape(new JsonlTapeStore(_dir), "s1");
        var c = await reopened.AppendMessageAsync("user", "again", TapeOrigins.User);
        var all = await reopened.ReadAsync();

        Assert.Equal(3, c.Id);
        Assert.Equal([1L, 2L, 3L], all.Select(e => e.Id));
        Assert.Equal("hello", all[0].Payload.GetProperty("content").GetString());
        Assert.Equal(TapeOrigins.User, all[0].Origin);
    }

    [Fact]
    public async Task JsonlStore_SkipsTornFinalLine()
    {
        var store = new JsonlTapeStore(_dir);
        await new Tape(store, "s1").AppendMessageAsync("user", "kept", TapeOrigins.User);
        await File.AppendAllTextAsync(Path.Combine(_dir, "s1.jsonl"), "{\"id\":2,\"kind\":\"mess");

        var entries = await new JsonlTapeStore(_dir).ReadAsync("s1");

        Assert.Single(entries);
    }

    [Fact]
    public async Task Seed_RefusesToWriteIntoNonEmptyTape()
    {
        var store = new InMemoryTapeStore();
        var tape = new Tape(store, "s1");
        var entry = await tape.AppendMessageAsync("user", "x", TapeOrigins.User);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SeedAsync("s1", [entry]));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData(".hidden")]
    [InlineData("")]
    public void TapeNames_RejectsPathLikeNames(string name)
    {
        Assert.ThrowsAny<ArgumentException>(() => new Tape(new InMemoryTapeStore(), name));
    }

    [Fact]
    public async Task Correct_AppendsANewFact_AndKeepsTheOriginal()
    {
        var tape = new Tape(new InMemoryTapeStore(), "s1");
        var original = await tape.AppendMessageAsync("assistant", "The port is 8080.", TapeOrigins.Agent);

        var correction = await tape.CorrectAsync(original.Id, "The port is 8888.", TapeOrigins.Agent);
        var all = await tape.ReadAsync();

        Assert.Equal(2, all.Count);
        Assert.Equal("The port is 8080.", all[0].Payload.GetProperty("content").GetString());
        Assert.Equal(TapeEventNames.Correction, correction.EventName);
        Assert.Equal(original.Id, correction.Payload.GetProperty("data").GetProperty("corrects").GetInt64());
        Assert.True(correction.InContext);
    }

    [Fact]
    public async Task Correct_UnknownEntry_Throws()
    {
        var tape = new Tape(new InMemoryTapeStore(), "s1");
        await Assert.ThrowsAsync<ArgumentException>(() => tape.CorrectAsync(42, "nope", TapeOrigins.Agent));
    }

    [Fact]
    public async Task Handoff_WritesAnchorWithStateContract_PlusHiddenEvent()
    {
        var tape = new Tape(new InMemoryTapeStore(), "s1");
        var state = new AnchorState
        {
            Phase = "implement",
            Summary = "Discovery complete.",
            NextSteps = ["Run migration", "Integration tests"],
            SourceIds = [128, 130, 131],
            Owner = "agent",
        };

        var anchor = await tape.HandoffAsync("handoff/implement", state);
        var all = await tape.ReadAsync();

        Assert.Equal(TapeEntryKinds.Anchor, anchor.Kind);
        var roundTripped = anchor.GetAnchorState()!;
        Assert.Equal((state.Phase, state.Summary, state.Owner), (roundTripped.Phase, roundTripped.Summary, roundTripped.Owner));
        Assert.Equal(state.NextSteps, roundTripped.NextSteps);
        Assert.Equal(state.SourceIds, roundTripped.SourceIds);
        var json = anchor.Payload.GetProperty("state");
        Assert.Equal("implement", json.GetProperty("phase").GetString());
        Assert.Equal(3, json.GetProperty("source_ids").GetArrayLength());
        Assert.Equal(2, json.GetProperty("next_steps").GetArrayLength());

        var handoffEvent = Assert.Single(all, e => e.EventName == TapeEventNames.Handoff);
        Assert.False(handoffEvent.InContext);
    }

    [Fact]
    public async Task RepairInterruptedToolCalls_AppendsErrorResults_ForDanglingCallsOnly()
    {
        var tape = new Tape(new InMemoryTapeStore(), "s1");
        var args = JsonDocument.Parse("{}").RootElement;
        await tape.AppendToolCallAsync([new RecordedToolCall("c1", "tape_info", args), new RecordedToolCall("c2", "tape_info", args)]);
        await tape.AppendToolResultAsync([new RecordedToolResult("c1", "tape_info", "ok")]);

        var repaired = await tape.RepairInterruptedToolCallsAsync();
        var again = await tape.RepairInterruptedToolCallsAsync();

        Assert.Equal(1, repaired);
        Assert.Equal(0, again);
        var all = await tape.ReadAsync();
        var result = Assert.Single(RedStar.Agent.Context.TapeProjection.ReadResults(all[^1]));
        Assert.Equal("c2", result.CallId);
        Assert.True(result.IsError);
    }

    [Fact]
    public async Task ForkAndMerge_MergeAppendsOnlyTheDelta()
    {
        var store = new InMemoryTapeStore();
        var main = new Tape(store, "main");
        await main.AppendMessageAsync("user", "one", TapeOrigins.User);
        var forkPoint = await main.AppendMessageAsync("assistant", "two", TapeOrigins.Agent);
        await main.AppendMessageAsync("user", "main-only", TapeOrigins.User);

        var fork = await main.ForkAsync(forkPoint.Id);
        await fork.AppendMessageAsync("user", "fork-a", TapeOrigins.User);
        await fork.AppendMessageAsync("assistant", "fork-b", TapeOrigins.Agent);

        var forkEntries = await fork.ReadAsync();
        Assert.Equal("main__fork__1", fork.Name);
        Assert.Equal([1L, 2L], forkEntries.Take(2).Select(e => e.Id)); // verbatim prefix, same ids
        Assert.DoesNotContain(forkEntries, e => e.Payload.TryGetProperty("content", out var c) && c.GetString() == "main-only");

        var mainBefore = await main.ReadAsync();
        var (parent, merged) = await fork.MergeIntoParentAsync();
        var mainAfter = await main.ReadAsync();

        Assert.Equal("main", parent.Name);
        Assert.Equal(2, merged);
        Assert.Equal(mainBefore, mainAfter.Take(mainBefore.Count)); // nothing rewritten
        var mergedEntries = mainAfter.Skip(mainBefore.Count).Where(e => e.Kind == TapeEntryKinds.Message).ToList();
        Assert.Equal(["fork-a", "fork-b"], mergedEntries.Select(e => e.Payload.GetProperty("content").GetString()));
        Assert.All(mergedEntries, e => Assert.Equal("main__fork__1", e.Meta.GetProperty("merged_from").GetProperty("tape").GetString()));

        // A second merge with nothing new appends no further messages.
        var (_, mergedAgain) = await fork.MergeIntoParentAsync();
        Assert.Equal(0, mergedAgain);
    }
}