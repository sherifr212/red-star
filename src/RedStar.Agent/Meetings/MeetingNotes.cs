using System.Globalization;
using System.Text;
using System.Text.Json;

namespace RedStar.Agent.Meetings;

/// <param name="Lines">The transcript lines it rests on; with no screen either, the model named none that exist.</param>
/// <param name="Screens">The shared screens it rests on.</param>
internal sealed record Note(string Text, IReadOnlyList<int> Lines, IReadOnlyList<int> Screens, string Who = "", string Due = "");

/// <summary>
/// The notes so far. The model proposes only what is new in each stretch of transcript, and code adds it, so a weak local
/// model can't lose earlier notes by rewriting them. Citations are checked against the lines the model was given.
/// </summary>
internal sealed class MeetingNotes
{
    public List<Note> Points { get; } = [];

    public List<Note> Decisions { get; } = [];

    public List<Note> Actions { get; } = [];

    public List<Note> Questions { get; } = [];

    /// <summary>What was on each shared screen, by its number.</summary>
    public SortedDictionary<int, string> Screens { get; } = [];

    /// <summary>What the model gave no usable notes for, such as "L3 to L9".</summary>
    public List<string> Gaps { get; } = [];

    public string Summary { get; set; } = "";

    public bool IsEmpty => Points.Count + Decisions.Count + Actions.Count + Questions.Count + Screens.Count == 0;

    /// <summary>Adds what the model found in the given lines and screens; false when its reply isn't usable.</summary>
    public bool TryAdd(string reply, IReadOnlyCollection<int> lines, IReadOnlyCollection<int> screens)
    {
        var open = reply.IndexOf('{');
        var close = reply.LastIndexOf('}');
        if (open < 0 || close < open)
        {
            return false;
        }

        try
        {
            using var json = JsonDocument.Parse(reply[open..(close + 1)], new JsonDocumentOptions { AllowTrailingCommas = true });
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !new[] { "points", "decisions", "actions", "questions", "screens" }.Any(name => json.RootElement.TryGetProperty(name, out _)))
            {
                return false;
            }

            Add(Points, "points");
            Add(Decisions, "decisions");
            Add(Actions, "actions");
            Add(Questions, "questions");
            if (json.RootElement.TryGetProperty("screens", out var shown) && shown.ValueKind == JsonValueKind.Array)
            {
                foreach (var screen in shown.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object))
                {
                    if (screen.TryGetProperty("screen", out var n) && Number(n) is var number && screens.Contains(number)
                        && screen.TryGetProperty("text", out var what) && Text(what) is { Length: > 0 } description)
                    {
                        Screens[number] = description;
                    }
                }
            }

            return true;

            void Add(List<Note> notes, string name)
            {
                if (!json.RootElement.TryGetProperty(name, out var items) || items.ValueKind != JsonValueKind.Array)
                {
                    return;
                }

                foreach (var item in items.EnumerateArray())
                {
                    if (Parse(item, lines, screens) is { } note && !notes.Any(n => Key(n) == Key(note)))
                    {
                        notes.Add(note);
                    }
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The notes as text for the model or the terminal.</summary>
    public string ToText()
    {
        var text = new StringBuilder();
        Section("Decisions", Decisions);
        Section("Action items", Actions);
        Section("Open questions", Questions);
        Section("Key points", Points);
        Section("Shared on screen", [.. Screens.Select(s => new Note(s.Value, [], [s.Key]))]);
        return text.ToString().TrimEnd();

        void Section(string title, List<Note> notes)
        {
            if (notes.Count > 0)
            {
                text.Append(title).Append(":\n");
                notes.ForEach(n => text.Append("- ").Append(Describe(n)).Append('\n'));
            }
        }
    }

    public static string Describe(Note note)
    {
        var who = note.Who.Length > 0 ? $"{note.Who}: " : "";
        var due = note.Due.Length > 0 ? $" (due {note.Due})" : "";
        var sources = note.Lines.Select(l => $"L{l}").Concat(note.Screens.Select(s => $"S{s}")).ToList();
        var source = sources.Count > 0 ? string.Join(", ", sources) : "no source";
        return $"{who}{note.Text}{due} [{source}]";
    }

    /// <summary>The notes page for the owner.</summary>
    public string ToMarkdown(MeetingInvite invite, DateTimeOffset started, IReadOnlyList<string> owner, IReadOnlyList<TranscriptLine> mentions)
    {
        var page = new StringBuilder();
        page.Append("# ").Append(Escape(invite.Title)).Append("\n\n");
        page.Append(CultureInfo.InvariantCulture, $"{started.ToLocalTime():yyyy-MM-dd HH:mm}");
        if (invite.Organizer.Length > 0)
        {
            page.Append(" · organized by ").Append(Escape(invite.Organizer));
        }

        page.Append("\n\n*Private notes for ").Append(Escape(owner.Count > 0 ? owner[0] : "the owner"))
            .Append(", written by Claude from live captions and shared screens. Both can be wrong: L-numbers point to lines in transcript.md, S-numbers to pictures in screens.*\n");
        if (Summary.Length > 0)
        {
            page.Append("\n## Summary\n\n").Append(Escape(Summary)).Append('\n');
        }

        Section("For you", [.. Actions.Where(a => IsOwner(a.Who, owner)), .. mentions.Select(m => new Note($"{m.Speaker} mentioned you: {m.Text}", [m.Number], []))]);
        Section("Decisions", Decisions);
        Section("Action items", Actions);
        Section("Open questions", Questions);
        Section("Key points", Points);
        Section("Shared on screen", [.. Screens.Select(s => new Note(s.Value, [], [s.Key]))]);
        if (Gaps.Count > 0)
        {
            page.Append("\n## Not summarized\n\nClaude gave no usable notes for these; see transcript.md and the screens folder.\n\n");
            Gaps.ForEach(g => page.Append("- ").Append(g).Append('\n'));
        }

        return page.ToString();

        void Section(string title, List<Note> notes)
        {
            if (notes.Count > 0)
            {
                page.Append("\n## ").Append(title).Append("\n\n");
                notes.ForEach(n => page.Append("- ").Append(Escape(Describe(n))).Append('\n'));
            }
        }
    }

    public static bool IsOwner(string who, IReadOnlyList<string> owner) => owner.Any(name => Mentions(who, name));

    /// <summary>Whether <paramref name="text"/> has <paramref name="name"/> as whole words.</summary>
    public static bool Mentions(string text, string name)
    {
        for (var at = text.IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(name, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = at + name.Length;
            if ((at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (end == text.Length || !char.IsLetterOrDigit(text[end])))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Meeting text as literal Markdown. Without this, words spoken in a meeting could become a remote image that a
    /// Markdown viewer fetches when the owner opens the notes, which would tell its server so.
    /// </summary>
    public static string Escape(string text)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (var c in MeetingRules.Clean(text))
        {
            escaped.Append(c switch
            {
                '<' => "&lt;",
                '>' => "&gt;",
                '&' => "&amp;",
                '\\' or '`' or '*' or '_' or '[' or ']' or '!' or '#' or '|' => $"\\{c}",
                _ => c.ToString(),
            });
        }

        return escaped.ToString();
    }

    private static Note? Parse(JsonElement item, IReadOnlyCollection<int> knownLines, IReadOnlyCollection<int> knownScreens)
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            return Text(item) is { Length: > 0 } plain ? new Note(plain, [], []) : null;
        }

        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var text = Text(Property("text")) is { Length: > 0 } t ? t : Text(Property("task"));
        return text.Length > 0
            ? new Note(text, Cited("lines", knownLines), Cited("screens", knownScreens), Text(Property("who")), Text(Property("due")))
            : null;

        JsonElement Property(string name) => item.TryGetProperty(name, out var value) ? value : default;

        List<int> Cited(string name, IReadOnlyCollection<int> known) =>
            Property(name) is { ValueKind: JsonValueKind.Array } cited
                ? [.. cited.EnumerateArray().Select(Number).Where(known.Contains).Distinct().Order()]
                : [];
    }

    private static int Number(JsonElement value) =>
        int.TryParse(value.ToString().TrimStart('L', 'l', 'S', 's'), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    private static string Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String
            ? string.Join(' ', MeetingRules.Clean(value.GetString()!).Split([' ', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
            : "";

    private static string Key(Note note) => (note.Who + "|" + note.Text).ToLowerInvariant().TrimEnd('.', ' ');
}
