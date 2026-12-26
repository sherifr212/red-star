using System.Text.RegularExpressions;

namespace RedStar.Agent.Meetings;

/// <summary>
/// Turns Google Meet's captions into a transcript. Meet shows a few speaker turns, and the text of one keeps growing for as long as
/// that person talks, which can be many minutes; later it may lose its beginning.
/// </summary>
/// <remarks>
/// So a turn can't be one line, as a Teams caption is (<see cref="CaptionTracker"/>): notes are taken from new lines, and
/// what is said after a line was noted would never reach them. Here the words that stood still for <c>settle</c>
/// become a line, up to the end of a sentence while the speaker goes on. A line is final. The next one starts
/// behind the last words already taken, found by content, so neither a rewording nor a cut beginning repeats or loses
/// speech.
/// </remarks>
internal sealed partial class TurnTracker(TimeSpan settle) : ICaptionTracker
{
    private const int MaxOpen = 50;
    private const int AnchorWords = 6;

    /// <summary>A line this long doesn't wait for the end of its sentence; captions in some languages have no punctuation.</summary>
    private const int LongLine = 60;

    private readonly List<Turn> _turns = [];
    private int _lines;

    public IReadOnlyList<TranscriptLine> Observe(IReadOnlyList<Caption> window, DateTimeOffset now)
    {
        var captions = CaptionTracker.Normalize(window);
        var overlap = CaptionTracker.Overlap(_turns, captions, Same);
        for (var i = 0; i < captions.Count; i++)
        {
            if (i >= overlap)
            {
                _turns.Add(new Turn(captions[i].Speaker));
            }

            var turn = i < overlap ? _turns[_turns.Count - overlap + i] : _turns[^1];
            if (i >= overlap || turn.Speaker == captions[i].Speaker)
            {
                turn.Show(captions[i].Text, now);
            }
        }

        if (_turns.Count > MaxOpen && _turns[0].Pending.Count == 0)
        {
            _turns.RemoveAt(0);
        }

        return Settle(now, settle);
    }

    public IReadOnlyList<TranscriptLine> Flush(DateTimeOffset now) => Settle(now, TimeSpan.Zero);

    private List<TranscriptLine> Settle(DateTimeOffset now, TimeSpan after)
    {
        var settled = new List<TranscriptLine>();
        foreach (var turn in _turns)
        {
            while (turn.Take(now, after) is { } line)
            {
                settled.Add(new TranscriptLine(++_lines, line.Seen, turn.Speaker, line.Text));
            }

            if (turn.Pending.Count > 0)
            {
                break; // later turns wait, so numbers follow the order of speech
            }
        }

        return settled;
    }

    // The first words of a turn are often replaced as a whole, so the newest one is the same until something was taken from it.
    private bool Same(Turn known, Caption shown) =>
        known.Speaker == shown.Speaker && ((known == _turns[^1] && !known.Started) || CaptionTracker.SameText(known.Text, shown.Text));

    // A word, or one character of a script written without spaces (Thai to Myanmar, Japanese, Chinese), with the space before it.
    [GeneratedRegex(@"\s*(?:[\u0e00-\u109f\u3040-\u30ff\u3400-\u9fff\uf900-\ufaff]|[^\s\u0e00-\u109f\u3040-\u30ff\u3400-\u9fff\uf900-\ufaff]+)")]
    private static partial Regex WordPattern();

    private sealed record Word(string Text, DateTimeOffset Seen, DateTimeOffset Changed)
    {
        /// <summary>What counts as the same word: captions often change only case and punctuation afterwards.</summary>
        public string Key { get; } = KeyOf(Text);

        public bool EndsSentence => Text[^1] is '.' or '?' or '!' or '…' or '。' or '？' or '！' or '؟' or '।';

        private static string KeyOf(string text)
        {
            var key = new string([.. text.Where(char.IsLetterOrDigit)]).ToLowerInvariant();
            return key.Length > 0 ? key : text.Trim();
        }
    }

    private sealed class Turn(string speaker)
    {
        private readonly List<string> _taken = []; // the keys of the last words taken
        private int _start; // where Pending begins in the shown text
        private int _shown;

        public string Speaker { get; } = speaker;

        public string Text { get; private set; } = "";

        public List<Word> Pending { get; private set; } = [];

        public bool Started => _taken.Count > 0;

        public void Show(string text, DateTimeOffset now)
        {
            if (text == Text)
            {
                return;
            }

            var words = WordPattern().Matches(text).Select(m => new Word(m.Value, now, now)).ToList();
            Text = text;
            _start = Start(words);
            while (Started && _start < words.Count && !words[_start].Text.Any(char.IsLetterOrDigit))
            {
                _start++; // punctuation added to what was already taken
            }

            _shown = words.Count;
            var before = Pending;
            Pending = [.. words.Skip(_start).Select((word, i) =>
                i >= before.Count ? word : word with { Seen = before[i].Seen, Changed = before[i].Key == word.Key ? before[i].Changed : now })];
        }

        /// <summary>The next words that stood still long enough, as one line; null when there are none yet.</summary>
        public (DateTimeOffset Seen, string Text)? Take(DateTimeOffset now, TimeSpan after)
        {
            var still = Pending.TakeWhile(w => now - w.Changed >= after).Count();
            var length = still == Pending.Count ? still : Pending.FindLastIndex(Math.Max(0, still - 1), still, w => w.EndsSentence) + 1;
            length = length == 0 && still >= LongLine ? still : length;
            if (length == 0)
            {
                return null;
            }

            var line = (Pending[0].Seen, string.Concat(Pending.Take(length).Select(w => w.Text)).Trim());
            _taken.AddRange(Pending.Take(length).Select(w => w.Key));
            _taken.RemoveRange(0, Math.Max(0, _taken.Count - AnchorWords));
            Pending.RemoveRange(0, length);
            _start += length;
            return line;
        }

        /// <summary>The first word not taken yet: behind the last taken ones, nearest to where they were.</summary>
        private int Start(List<Word> words)
        {
            var expected = Math.Clamp(words.Count >= _shown ? _start : _start - (_shown - words.Count), 0, words.Count);
            for (var size = _taken.Count; size > 0 && size >= Math.Min(2, _taken.Count); size--)
            {
                var anchor = _taken.TakeLast(size).ToList();
                var ends = Enumerable.Range(size, Math.Max(0, words.Count - size + 1))
                    .Where(end => !anchor.Where((key, i) => words[end - size + i].Key != key).Any())
                    .ToList();
                if (ends.Count > 0)
                {
                    return ends.MinBy(end => Math.Abs(end - expected));
                }
            }

            return expected;
        }
    }
}
