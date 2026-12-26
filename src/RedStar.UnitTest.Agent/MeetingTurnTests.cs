using RedStar.Agent.Meetings;

namespace RedStar.UnitTest.Agent;

/// <summary>Google Meet's growing speaker turns to transcript lines.</summary>
[Trait(TestCategories.Name, TestCategories.Meetings)]
public sealed class MeetingTurnTests
{
    private static readonly DateTimeOffset Start = new(2027, 1, 15, 13, 0, 0, TimeSpan.Zero);

    private readonly TurnTracker _tracker = new(TimeSpan.FromSeconds(3));

    [Fact]
    public void WhatIsSaidAfterALineSettled_BecomesTheNextLine()
    {
        Assert.Empty(At(0, "Dana: We should"));
        Assert.Equal(["1 Dana: We should ship on Friday."], At(4, "Dana: We should ship on Friday.").Concat(At(8, "Dana: We should ship on Friday.")));
        Assert.Empty(At(9, "Dana: We should ship on Friday. Sam writes the notes."));
        Assert.Equal(["2 Dana: Sam writes the notes."], At(12, "Dana: We should ship on Friday. Sam writes the notes."));
        Assert.Empty(At(20, "Dana: We should ship on Friday. Sam writes the notes."));
    }

    [Fact]
    public void SomeoneWhoNeverPauses_IsNotedSentenceBySentence()
    {
        var lines = new List<string>();
        var words = "One is done. Two comes next. Three follows then".Split(' ');
        for (var i = 1; i <= words.Length; i++)
        {
            lines.AddRange(At(i, "Dana: " + string.Join(' ', words[..i])));
        }

        Assert.Equal(["1 Dana: One is done.", "2 Dana: Two comes next."], lines);
        Assert.Equal(["3 Dana: Three follows then"], Render(_tracker.Flush(Start.AddSeconds(10))));
    }

    [Fact]
    public void RewordedAndCutTurns_RepeatAndLoseNothing()
    {
        At(0, "Dana: mic, so, that is a new person okay");
        Assert.Equal(["1 Dana: mic, so, that is a new person okay"], At(3, "Dana: mic, so, that is a new person okay"));

        // Reworded with one word more, and longer; then the page drops the beginning.
        At(4, "Dana: Mic, so that is a brand new person. Okay. The budget is fifteen thousand");
        Assert.Equal(["2 Dana: The budget is fifteen thousand"], At(7, "Dana: person. Okay. The budget is fifteen thousand"));
        At(8, "Dana: The budget is fifteen thousand and we agreed");
        Assert.Equal(["3 Dana: and we agreed"], At(11, "Dana: The budget is fifteen thousand and we agreed"));
    }

    [Fact]
    public void SlidingTurns_KeepTheirOrder()
    {
        var lines = At(0, "Dana: one apple", "Lee: Yes");
        lines.AddRange(At(4, "Lee: Yes", "Dana: two pears", "Lee: Yes"));
        lines.AddRange(At(8, "Dana: two pears", "Lee: Yes", "Lee: three plums"));
        lines.AddRange(Render(_tracker.Flush(Start.AddSeconds(9))));

        Assert.Equal(["1 Dana: one apple", "2 Lee: Yes", "3 Dana: two pears", "4 Lee: Yes", "5 Lee: three plums"], lines);
    }

    [Fact]
    public void FirstWordsReplaced_AreNotATurnOfTheirOwn()
    {
        At(0, "Dana: Wee chute");
        At(1, "Dana: We should ship");

        Assert.Equal(["1 Dana: We should ship"], At(5, "Dana: We should ship"));
    }

    [Fact]
    public void ScriptsWithoutSpaces_ContinueInsideAWord()
    {
        At(0, "Yuki: 金曜日に出します");
        Assert.Equal(["1 Yuki: 金曜日に出します"], At(3, "Yuki: 金曜日に出します"));
        At(4, "Yuki: 金曜日に出します。予算は十五万");

        Assert.Equal(["2 Yuki: 予算は十五万"], At(8, "Yuki: 金曜日に出します。予算は十五万"));
    }

    private List<string> At(int second, params string[] captions) =>
        Render(_tracker.Observe([.. captions.Select(c => new Caption(c[..c.IndexOf(':')], c[(c.IndexOf(':') + 1)..]))], Start.AddSeconds(second)));

    private static List<string> Render(IEnumerable<TranscriptLine> lines) => [.. lines.Select(l => $"{l.Number} {l.Speaker}: {l.Text}")];
}
