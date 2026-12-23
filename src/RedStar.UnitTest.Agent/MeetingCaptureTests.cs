using RedStar.Agent.Meetings;

namespace RedStar.UnitTest.Agent;

/// <summary>Captions to transcript lines, and which shared screens are kept.</summary>
[Trait(TestCategories.Name, TestCategories.Meetings)]
public sealed class MeetingCaptureTests
{
    private static readonly DateTimeOffset Start = new(2027, 1, 15, 13, 0, 0, TimeSpan.Zero);

    private readonly CaptionTracker _tracker = new(TimeSpan.FromSeconds(3));

    [Fact]
    public void GrowingCaption_BecomesOneLine_OnceItSettles()
    {
        Assert.Empty(At(0, "Dana: We should"));
        Assert.Empty(At(1, "Dana: We should ship on Friday"));
        Assert.Empty(At(2, "Dana: We should ship on Friday."));

        Assert.Equal(["1 Dana: We should ship on Friday."], At(5, "Dana: We should ship on Friday."));
        Assert.Empty(At(9, "Dana: We should ship on Friday."));
    }

    [Fact]
    public void SlidingWindow_RepeatsAndLosesNothing()
    {
        At(0, "Dana: one apple", "Lee: Yes", "Dana: two pears");
        var lines = At(4, "Lee: Yes", "Dana: two pears", "Lee: Yes");
        lines.AddRange(At(8, "Dana: two pears", "Lee: Yes", "Lee: three plums"));
        lines.AddRange(Render(_tracker.Flush(Start.AddSeconds(9))));

        Assert.Equal(["1 Dana: one apple", "2 Lee: Yes", "3 Dana: two pears", "4 Lee: Yes", "5 Lee: three plums"], lines);
    }

    [Fact]
    public void LateRewording_RevisesTheSameLine()
    {
        At(0, "Dana: the budget is fifty thousand");
        At(4, "Dana: the budget is fifty thousand");
        At(5, "Dana: The budget is fifteen thousand");

        Assert.Equal(["1 Dana: The budget is fifteen thousand"], At(9, "Dana: The budget is fifteen thousand"));
    }

    [Fact]
    public void TerminalControlCharacters_NeverReachTheTranscript()
    {
        At(0, "Eve: \u001b[2Jhello\u202Eworld");

        Assert.Equal(["1 Eve: [2Jhelloworld"], At(4, "Eve: \u001b[2Jhello\u202Eworld"));
    }

    [Fact]
    public void Screen_IsKeptOnce_WhenItChangedAndStoodStill()
    {
        var tracker = new ScreenTracker(TimeSpan.FromSeconds(10));
        int[] blank = Print(0), slide = Print(200), other = Print(90);

        Assert.False(tracker.ShouldKeep(null, Start));
        Assert.False(tracker.ShouldKeep(blank, Start.AddSeconds(1)));
        Assert.True(tracker.ShouldKeep(blank, Start.AddSeconds(2)));
        tracker.Kept(blank, Start.AddSeconds(2));
        Assert.False(tracker.ShouldKeep(blank, Start.AddSeconds(3)));
        Assert.False(tracker.ShouldKeep(slide, Start.AddSeconds(4)));
        Assert.False(tracker.ShouldKeep(slide, Start.AddSeconds(5))); // still, but too soon after the last one
        Assert.True(tracker.ShouldKeep(slide, Start.AddSeconds(12)));
        tracker.Kept(slide, Start.AddSeconds(12));

        // Something that never stands still is kept after a while.
        var kept = Enumerable.Range(13, 60).First(s => tracker.ShouldKeep(s % 2 == 0 ? other : blank, Start.AddSeconds(s)));
        Assert.InRange(kept, 42, 45);
    }

    private static int[] Print(int value) => [.. Enumerable.Repeat(value, 100)];

    private List<string> At(int second, params string[] captions) =>
        Render(_tracker.Observe(
            [.. captions.Select(c => new Caption(c[..c.IndexOf(':')], c[(c.IndexOf(':') + 1)..]))], Start.AddSeconds(second)));

    private static List<string> Render(IReadOnlyList<TranscriptLine> lines) => [.. lines.Select(l => $"{l.Number} {l.Speaker}: {l.Text}")];
}
