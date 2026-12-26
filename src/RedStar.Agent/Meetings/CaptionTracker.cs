namespace RedStar.Agent.Meetings;

/// <summary>One caption as the meeting page shows it now.</summary>
internal sealed record Caption(string Speaker, string Text);

/// <summary>One settled line of the transcript. A later line with the same number replaces it (Teams revised the caption).</summary>
internal sealed record TranscriptLine(int Number, DateTimeOffset At, string Speaker, string Text);

/// <summary>Turns repeated readings of the captions on a meeting page into numbered transcript lines.</summary>
internal interface ICaptionTracker
{
    /// <summary>Takes one reading and returns the lines that settled or were revised since the last one.</summary>
    IReadOnlyList<TranscriptLine> Observe(IReadOnlyList<Caption> window, DateTimeOffset now);

    /// <summary>The meeting is over: everything still open becomes a line.</summary>
    IReadOnlyList<TranscriptLine> Flush(DateTimeOffset now);
}

/// <summary>
/// Turns the page's sliding caption window into a transcript. Teams shows only the latest captions, rewrites the
/// newest one while its speaker talks, and drops old ones, so every reading overlaps the one before.
/// </summary>
/// <remarks>
/// Each reading is aligned to the end of what is known by content, not by page element, because the page's virtual
/// list may reuse elements. The alignment with the most matching captions wins, and it tolerates a few that were
/// reworded. A caption becomes a line once it stopped changing for <c>settle</c>; lines are numbered in order.
/// </remarks>
internal sealed class CaptionTracker(TimeSpan settle) : ICaptionTracker
{
    private const int MaxOpen = 200;

    private readonly List<Entry> _entries = [];
    private int _lines;

    public IReadOnlyList<TranscriptLine> Observe(IReadOnlyList<Caption> window, DateTimeOffset now)
    {
        var captions = Normalize(window);
        var overlap = Overlap(_entries, captions, (known, shown) => known.Speaker == shown.Speaker && SameText(known.Text, shown.Text));
        for (var i = 0; i < overlap; i++)
        {
            var known = _entries[_entries.Count - overlap + i];
            if (known.Text != captions[i].Text && known.Speaker == captions[i].Speaker)
            {
                known.Text = captions[i].Text;
                known.Changed = now;
            }
        }

        _entries.AddRange(captions.Skip(overlap).Select(c => new Entry(c.Speaker, c.Text, now)));
        return Settle(now, settle);
    }

    public IReadOnlyList<TranscriptLine> Flush(DateTimeOffset now) => Settle(now, TimeSpan.Zero);

    private List<TranscriptLine> Settle(DateTimeOffset now, TimeSpan after)
    {
        var settled = new List<TranscriptLine>();
        foreach (var entry in _entries.Skip(Math.Max(0, _entries.Count - MaxOpen)))
        {
            if (now - entry.Changed < after)
            {
                if (entry.Number == 0)
                {
                    break; // later captions wait, so numbers follow the order of speech
                }

                continue;
            }

            if (entry.Recorded != entry.Text)
            {
                entry.Recorded = entry.Text;
                entry.Number = entry.Number == 0 ? ++_lines : entry.Number;
                settled.Add(new TranscriptLine(entry.Number, entry.Seen, entry.Speaker, entry.Text));
            }
        }

        return settled;
    }

    internal static List<Caption> Normalize(IReadOnlyList<Caption> window) =>
    [
        .. window
            .Select(c => new Caption(OneLine(c.Speaker) is { Length: > 0 } s ? s : "Unknown speaker", OneLine(c.Text)))
            .Where(c => c.Text.Length > 0),
    ];

    /// <summary>How many of <paramref name="captions"/>, from the first, are the last ones of <paramref name="known"/>.</summary>
    internal static int Overlap<T>(List<T> known, List<Caption> captions, Func<T, Caption, bool> same)
    {
        var best = 0;
        var bestMatches = 0;
        for (var size = Math.Min(known.Count, captions.Count); size > 0; size--)
        {
            var matches = 0;
            for (var i = 0; i < size; i++)
            {
                matches += same(known[known.Count - size + i], captions[i]) ? 1 : 0;
            }

            if (matches > bestMatches && matches >= size * 0.6)
            {
                (best, bestMatches) = (size, matches);
            }
        }

        return best;
    }

    internal static bool SameText(string known, string shown)
    {
        if (shown.StartsWith(known, StringComparison.OrdinalIgnoreCase) || known.StartsWith(shown, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var a = Words(known);
        var b = Words(shown);
        var smaller = Math.Min(a.Count, b.Count);
        return smaller >= 3 && a.Intersect(b).Count() >= smaller * 0.6;
    }

    private static HashSet<string> Words(string text) =>
        [.. text.ToLowerInvariant().Split([' ', ',', '.', '?', '!', ';', ':'], StringSplitOptions.RemoveEmptyEntries)];

    private static string OneLine(string text) =>
        string.Join(' ', MeetingRules.Clean(text).Split([' ', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));

    private sealed class Entry(string speaker, string text, DateTimeOffset seen)
    {
        public string Speaker { get; } = speaker;

        public string Text { get; set; } = text;

        public DateTimeOffset Seen { get; } = seen;

        public DateTimeOffset Changed { get; set; } = seen;

        public string? Recorded { get; set; }

        public int Number { get; set; }
    }
}
