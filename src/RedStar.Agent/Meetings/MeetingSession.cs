using System.Globalization;
using System.Text;
using System.Threading.Channels;

using RedStar.Agent.Configuration;
using RedStar.Agent.Tapes;

namespace RedStar.Agent.Meetings;

/// <summary>What the owner sees while the agent attends.</summary>
internal interface IMeetingOutput
{
    void Status(string text);

    void Alert(string text);

    void Answer(string text);
}

/// <summary>
/// One attended meeting: join, collect captions, keep notes, answer the owner in private, leave. The cycle is fixed: it is
/// driven by the clock, the page's state and the owner's own input, never by what is said in the meeting.
/// </summary>
/// <remarks>
/// The meeting folder holds <c>meeting.jsonl</c>, an append-only tape and the record of everything (captions, questions,
/// answers, which screen was kept when), pictures of what was shared in <c>screens/</c>, and <c>notes.md</c> and
/// <c>transcript.md</c>, which are views rewritten from it.
/// </remarks>
internal sealed class MeetingSession
{
    public const string TapeName = "meeting";
    private const int NotesAttempts = 3;
    private const int ScreensPerCall = 6;

    /// <summary>Under Claude's 5 MB for one image once it is base64 text, a third larger than the file.</summary>
    private const int MaxImageBytes = 3_500_000;

    private readonly MeetingInvite _invite;
    private readonly IMeetingRoom _room;
    private readonly MeetingAssistant _assistant;
    private readonly MeetingOptions _options;
    private readonly IMeetingOutput _output;
    private readonly string _folder;
    private readonly Tape _tape;
    private readonly TimeProvider _time;
    private readonly TimeSpan _poll;
    private readonly IReadOnlyList<string> _owner;
    private readonly ICaptionTracker _captions;
    private readonly ScreenTracker _screenTracker;
    private readonly CancellationTokenSource _leave = new();
    private readonly SemaphoreSlim _notesGate = new(1, 1);

    private readonly Lock _lock = new(); // guards the ones below; the notes only change under _notesGate as well
    private readonly SortedDictionary<int, TranscriptLine> _lines = [];
    private readonly HashSet<int> _mentions = [];
    private readonly MeetingNotes _notes = new();
    private readonly List<SharedScreen> _screens = [];
    private int _notedUpTo;
    private int _screensNotedUpTo;

    private DateTimeOffset _started;

    public MeetingSession(
        MeetingInvite invite, IMeetingRoom room, MeetingAssistant assistant, MeetingOptions options, IMeetingOutput output, string folder,
        TimeProvider? time = null, TimeSpan? poll = null, TimeSpan? settle = null)
    {
        _invite = invite;
        _room = room;
        _assistant = assistant;
        _options = options;
        _output = output;
        _folder = folder;
        _tape = new Tape(new JsonlTapeStore(folder, time), TapeName);
        _time = time ?? TimeProvider.System;
        _poll = poll ?? TimeSpan.FromSeconds(1);
        var still = settle ?? TimeSpan.FromSeconds(3);
        _captions = invite.App == MeetingApp.GoogleMeet ? new TurnTracker(still) : new CaptionTracker(still);
        _screenTracker = new ScreenTracker(TimeSpan.FromSeconds(options.ScreenIntervalSeconds));
        _owner = options.OwnerNames();
    }

    /// <summary>Attends until the meeting ends or the owner leaves, then answers questions until the owner quits.</summary>
    /// <param name="input">The owner's lines; completed when the input ends.</param>
    /// <returns>False when the agent never got into the meeting.</returns>
    public async Task<bool> RunAsync(ChannelReader<string> input, CancellationToken cancellationToken)
    {
        _started = _time.GetUtcNow();
        await _tape.EnsureSessionStartAsync(cancellationToken).ConfigureAwait(false);
        await RecordAsync("meeting", new { title = _invite.Title, organizer = _invite.Organizer, start = _invite.Start }).ConfigureAwait(false);

        var quit = false;
        var owner = Task.Run(async () => quit = await ServeOwnerAsync(input, cancellationToken).ConfigureAwait(false), CancellationToken.None);
        bool attended;
        using (var stay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _leave.Token))
        {
            attended = await AttendAsync(stay.Token).ConfigureAwait(false);
        }

        if (attended)
        {
            await FinishAsync(cancellationToken).ConfigureAwait(false);
            if (!quit && !cancellationToken.IsCancellationRequested && !owner.IsCompleted)
            {
                _output.Status("You can keep asking about the meeting; ,quit exits.");
            }
        }
        else
        {
            _leave.Cancel();
            return false;
        }

        try
        {
            await owner.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        return true;
    }

    private async Task<bool> AttendAsync(CancellationToken cancellationToken)
    {
        var entered = false;
        Task notes = Task.CompletedTask;
        try
        {
            _output.Status($"Joining as \"{_options.GuestName()}\"...");
            await _room.JoinAsync(_invite.JoinUrl, _options.GuestName(), cancellationToken).ConfigureAwait(false);

            var begun = _time.GetUtcNow();
            var state = RoomState.Joining;
            var lastCaption = begun;
            var lastNotes = begun;
            var captionTries = 0;
            var nextCaptionTry = begun;
            while (true)
            {
                var reading = await _room.ReadAsync(cancellationToken).ConfigureAwait(false);
                var now = _time.GetUtcNow();
                if (reading.State != state)
                {
                    state = reading.State;
                    await RecordAsync("room", new { state = state.ToString() }).ConfigureAwait(false);
                    Announce(state, entered);
                }

                if (state is RoomState.Ended or RoomState.Denied or RoomState.SignInRequired)
                {
                    return entered;
                }

                if (state != RoomState.InMeeting)
                {
                    if (now - begun > TimeSpan.FromMinutes(_options.LobbyTimeoutMinutes))
                    {
                        _output.Alert("Nobody let the notetaker in. Giving up.");
                        return false;
                    }
                }
                else
                {
                    if (!entered)
                    {
                        entered = true;
                        lastCaption = lastNotes = nextCaptionTry = begun = now;
                    }

                    if (!reading.CaptionsShown && now >= nextCaptionTry && captionTries < 4)
                    {
                        captionTries++;
                        nextCaptionTry = now + TimeSpan.FromSeconds(15);
                        await _room.ShowCaptionsAsync(cancellationToken).ConfigureAwait(false);
                        if (captionTries == 4)
                        {
                            _output.Alert(
                                "Live captions could not be turned on, so there is no speech to take notes from. Turn them on in the notetaker's own " +
                                $"browser window ({(_invite.App == MeetingApp.GoogleMeet ? "Turn on captions" : "More > Captions")}). The organizer may have switched them off for guests.");
                        }
                    }

                    if (reading.CaptionsShown)
                    {
                        captionTries = 0;
                    }

                    if (await AddAsync(_captions.Observe(reading.Captions, now)).ConfigureAwait(false))
                    {
                        lastCaption = now;
                    }

                    if (_options.CaptureSharedScreen && await KeepScreenAsync(reading.Screen, now, cancellationToken).ConfigureAwait(false))
                    {
                        lastCaption = now;
                    }

                    if (now - lastNotes >= TimeSpan.FromSeconds(_options.NotesIntervalSeconds) && notes.IsCompleted)
                    {
                        lastNotes = now;
                        notes = UpdateNotesAsync(final: false, cancellationToken);
                    }

                    if (now - lastCaption > TimeSpan.FromMinutes(_options.LeaveAfterSilentMinutes)
                        || now - begun > TimeSpan.FromMinutes(_options.MaxMeetingMinutes))
                    {
                        _output.Status("Leaving: nothing was said or shown for a long time, or the longest allowed stay is over.");
                        return true;
                    }
                }

                await Task.Delay(_poll, _time, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return entered; // the owner said ,leave or pressed Ctrl+C
        }
        catch (Exception ex) when (ex is Microsoft.Playwright.PlaywrightException or InvalidOperationException or TimeoutException)
        {
            _output.Alert($"The meeting page failed: {MeetingRules.Clean(ex.Message)}");
            await RecordAsync("failure", new { message = ex.Message }).ConfigureAwait(false);
            return entered;
        }
        finally
        {
            await _room.LeaveAsync().ConfigureAwait(false);
            await _room.DisposeAsync().ConfigureAwait(false);
            try
            {
                await notes.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private void Announce(RoomState state, bool entered)
    {
        switch (state)
        {
            case RoomState.Lobby:
                _output.Status("In the lobby. Someone in the meeting has to admit the notetaker" + (_invite.App == MeetingApp.GoogleMeet
                    ? ", usually the host. Google Meet drops the request after a while."
                    : "; Teams may list it under suspected threats, because it is a bot."));
                break;
            case RoomState.NeedsOwner:
                _output.Alert("The meeting page asks for something only you can give (a code, a check or your consent). Do it in the notetaker's browser window.");
                break;
            case RoomState.InMeeting:
                _output.Status("In the meeting. Ask me anything here; ,help lists shortcuts. Nobody in the meeting sees this.");
                break;
            case RoomState.SignInRequired:
                _output.Alert("This meeting only admits people who sign in, and the notetaker never signs in.");
                break;
            case RoomState.Denied:
                _output.Alert("The notetaker was not admitted." + (_invite.App == MeetingApp.GoogleMeet
                    ? " Google Meet turns many automated guests away by itself, and a host can switch off asking to join."
                    : ""));
                break;
            case RoomState.Ended when entered:
                _output.Status("The meeting is over for the notetaker.");
                break;
            case RoomState.Ended:
                _output.Alert("The meeting has already ended.");
                break;
        }
    }

    /// <summary>Keeps a picture of the shared screen when it shows something new. Returns whether it did.</summary>
    private async Task<bool> KeepScreenAsync(int[]? print, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!_screenTracker.ShouldKeep(print, now) || _screens.Count >= _options.MaxScreens
            || await _room.CaptureSharedScreenAsync(cancellationToken).ConfigureAwait(false) is not { } picture)
        {
            return false;
        }

        _screenTracker.Kept(print!, now);
        var screen = new SharedScreen(_screens.Count + 1, now, Path.Combine("screens", $"S{_screens.Count + 1:000}.jpg"));
        Directory.CreateDirectory(Path.Combine(_folder, "screens"));
        await File.WriteAllBytesAsync(Path.Combine(_folder, screen.File), picture, CancellationToken.None).ConfigureAwait(false);
        await RecordAsync("screen", new { screen = screen.Number, at = screen.At, file = screen.File }).ConfigureAwait(false);
        lock (_lock)
        {
            _screens.Add(screen);
        }

        if (screen.Number == _options.MaxScreens)
        {
            _output.Alert($"{_options.MaxScreens} screens kept, the most allowed (TapeAgent:Meetings:MaxScreens); later ones are not.");
        }

        return true;
    }

    private async Task<ScreenImage> LoadAsync(SharedScreen screen) =>
        new($"S{screen.Number}, shared at {screen.At.ToLocalTime():HH:mm}", await File.ReadAllBytesAsync(Path.Combine(_folder, screen.File)).ConfigureAwait(false));

    /// <summary>Records settled lines and tells the owner about mentions. Returns whether there were any lines.</summary>
    private async Task<bool> AddAsync(IReadOnlyList<TranscriptLine> lines)
    {
        foreach (var line in lines)
        {
            await RecordAsync("caption", new { line = line.Number, at = line.At, speaker = line.Speaker, text = line.Text }).ConfigureAwait(false);
            var mentioned = !MeetingNotes.IsOwner(line.Speaker, _owner) && _owner.Any(name => MeetingNotes.Mentions(line.Text, name));
            lock (_lock)
            {
                _lines[line.Number] = line;
                mentioned = mentioned && _mentions.Add(line.Number);
            }

            if (mentioned)
            {
                _output.Alert($"{line.Speaker} mentioned you: {line.Text} [L{line.Number}]");
            }
        }

        return lines.Count > 0;
    }

    /// <summary>
    /// Turns lines and screens not yet covered into notes. When Claude can't be reached they wait for the next run; what
    /// still has no usable notes at the end is listed as a gap, never dropped silently.
    /// </summary>
    private async Task UpdateNotesAsync(bool final, CancellationToken cancellationToken)
    {
        await _notesGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                IReadOnlyList<TranscriptLine> lines;
                IReadOnlyList<SharedScreen> screens;
                lock (_lock)
                {
                    lines = _assistant.NextChunk([.. _lines.Values.Where(l => l.Number > _notedUpTo)]);
                    screens = [.. _screens.Where(s => s.Number > _screensNotedUpTo).Take(ScreensPerCall)];
                }

                if (lines.Count + screens.Count == 0)
                {
                    break;
                }

                var added = false;
                string? failure = null;
                for (var attempt = 0; attempt < NotesAttempts && !added && failure is null; attempt++)
                {
                    try
                    {
                        var images = await Task.WhenAll(screens.Select(LoadAsync)).ConfigureAwait(false);
                        var reply = await _assistant.FindNotesAsync(lines, images, cancellationToken).ConfigureAwait(false);
                        lock (_lock)
                        {
                            added = _notes.TryAdd(reply, [.. lines.Select(l => l.Number)], [.. screens.Select(s => s.Number)]);
                        }
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        failure = ex.Message;
                        await RecordAsync("failure", new { message = failure }).ConfigureAwait(false);
                    }
                }

                if (failure is not null && !final)
                {
                    _output.Alert($"Claude Code failed, so the notes wait for the next try: {MeetingRules.Clean(failure)}");
                    break;
                }

                lock (_lock)
                {
                    _notedUpTo = lines.Count > 0 ? lines[^1].Number : _notedUpTo;
                    _screensNotedUpTo = screens.Count > 0 ? screens[^1].Number : _screensNotedUpTo;
                    if (!added)
                    {
                        if (lines.Count > 0)
                        {
                            _notes.Gaps.Add($"L{lines[0].Number} to L{lines[^1].Number}");
                        }

                        if (screens.Count > 0)
                        {
                            _notes.Gaps.Add($"S{screens[0].Number} to S{screens[^1].Number}");
                        }
                    }
                }

                if (!added)
                {
                    _output.Alert("Part of the meeting has no notes; notes.md says which. " + (failure is null ? "" : MeetingRules.Clean(failure)));
                }
            }

            WriteViews();
        }
        finally
        {
            _notesGate.Release();
        }
    }

    private async Task FinishAsync(CancellationToken cancellationToken)
    {
        await AddAsync(_captions.Flush(_time.GetUtcNow())).ConfigureAwait(false);
        WriteViews(); // whatever happens to the model from here, the transcript is on disk
        if (_lines.Count == 0 && _screens.Count == 0)
        {
            _output.Alert("Nothing was captured, so there are no notes.");
            return;
        }

        try
        {
            _output.Status("Finishing the notes...");
            await UpdateNotesAsync(final: true, cancellationToken).ConfigureAwait(false);
            if (!_notes.IsEmpty)
            {
                var summary = await _assistant.SummarizeAsync(_notes, cancellationToken).ConfigureAwait(false);
                lock (_lock)
                {
                    _notes.Summary = summary;
                }
            }

            await RecordAsync("notes", new { text = _notes.ToText(), summary = _notes.Summary }).ConfigureAwait(false);
            WriteViews();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _output.Alert($"The notes are incomplete: {MeetingRules.Clean(ex.Message)}");
        }

        _output.Status($"Notes: {Path.Combine(_folder, "notes.md")}");
    }

    /// <summary>Answers the owner's lines. Returns true when the owner quit.</summary>
    private async Task<bool> ServeOwnerAsync(ChannelReader<string> input, CancellationToken cancellationToken)
    {
        await foreach (var raw in input.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var text = raw.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (text.Equals(",quit", StringComparison.OrdinalIgnoreCase))
            {
                _leave.Cancel();
                return true;
            }

            if (text.Equals(",leave", StringComparison.OrdinalIgnoreCase))
            {
                _leave.Cancel();
                continue;
            }

            try
            {
                await _tape.AppendMessageAsync("user", text, TapeOrigins.User, cancellationToken: cancellationToken).ConfigureAwait(false);
                var answer = await RespondAsync(text, cancellationToken).ConfigureAwait(false);
                await _tape.AppendMessageAsync("assistant", answer, TapeOrigins.Agent, cancellationToken: cancellationToken).ConfigureAwait(false);
                _output.Answer(answer);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _output.Alert($"No answer: {MeetingRules.Clean(ex.Message)}");
            }
        }

        return false;
    }

    private async Task<string> RespondAsync(string text, CancellationToken cancellationToken)
    {
        MeetingNotes notes;
        IReadOnlyList<SharedScreen> screens;
        IReadOnlyList<TranscriptLine> lines;
        IReadOnlyList<TranscriptLine> mentions;
        lock (_lock)
        {
            notes = Copy(_notes);
            lines = [.. _lines.Values];
            screens = [.. _screens];
            mentions = Mentioned();
        }

        if (!text.StartsWith(','))
        {
            // The screens the question names, and what is on screen now: "what does this chart say?"
            var asked = screens.Where(s => s == screens[^1] || MeetingNotes.Mentions(text, $"S{s.Number}")).TakeLast(ScreensPerCall);
            return await _assistant.AnswerAsync(text, notes, lines, await Task.WhenAll(asked.Select(LoadAsync)).ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false);
        }

        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        switch (parts[0].ToLowerInvariant())
        {
            case ",missed":
                var minutes = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m) && m > 0 ? m : 10;
                var since = _time.GetUtcNow() - TimeSpan.FromMinutes(minutes);
                var recent = lines.Where(l => l.At >= since).ToList();
                return recent.Count == 0
                    ? $"Nothing was captured in the last {minutes} minutes."
                    : await _assistant.CatchUpAsync(notes, recent, cancellationToken).ConfigureAwait(false);

            case ",image":
                return await AskAboutFileAsync(text[",image".Length..].Trim(), notes, lines, cancellationToken).ConfigureAwait(false);

            case ",suggest":
                return lines.Count == 0 ? "Nothing was captured yet." : await _assistant.SuggestQuestionsAsync(notes, lines, cancellationToken).ConfigureAwait(false);

            case ",mine":
                var mine = new StringBuilder();
                foreach (var action in notes.Actions.Where(a => MeetingNotes.IsOwner(a.Who, _owner)))
                {
                    mine.Append("- to do: ").Append(MeetingNotes.Describe(action)).Append('\n');
                }

                foreach (var mention in mentions)
                {
                    mine.Append("- mentioned: ").Append(MeetingAssistant.Render(mention));
                }

                return mine.Length > 0 ? mine.ToString().TrimEnd() : "Nothing for you so far.";

            case ",notes":
                return notes.IsEmpty ? "No notes yet." : notes.ToText();

            default:
                return """
                    Type a question, or:
                    ,missed [minutes]   what happened in the last 10 (or that many) minutes
                    ,mine               your action items and where you were mentioned
                    ,notes              the notes so far
                    ,suggest            questions you could ask in the meeting
                    ,image file | text  ask about a picture of your own (jpg, png, gif, webp)
                    ,leave              leave the meeting and finish the notes
                    ,quit               leave, finish the notes and exit
                    """;
        }
    }

    private async Task<string> AskAboutFileAsync(
        string request, MeetingNotes notes, IReadOnlyList<TranscriptLine> lines, CancellationToken cancellationToken)
    {
        var parts = request.Split('|', 2, StringSplitOptions.TrimEntries);
        var path = parts[0].Trim('"');
        var type = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => null,
        };
        if (type is null || !File.Exists(path))
        {
            return "Give a jpg, png, gif or webp file: ,image C:\\path\\chart.png | What does it show?";
        }

        if (new FileInfo(path).Length > MaxImageBytes)
        {
            return "That picture is too large; the limit is 3.5 MB.";
        }

        var question = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : "What does this picture show, and how does it relate to the meeting?";
        var image = new ScreenImage("The owner's picture", await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), type);
        return await _assistant.AnswerAsync(question, notes, lines, [image], cancellationToken).ConfigureAwait(false);
    }

    private void WriteViews()
    {
        string notes;
        var transcript = new StringBuilder();
        lock (_lock)
        {
            notes = _notes.ToMarkdown(_invite, _started, _owner, Mentioned());
            transcript.Append("# Transcript: ").Append(MeetingNotes.Escape(_invite.Title)).Append("\n\n");
            foreach (var line in _lines.Values)
            {
                transcript.Append("- ").Append(MeetingNotes.Escape(MeetingAssistant.Render(line).TrimEnd('\n'))).Append('\n');
            }
        }

        File.WriteAllText(Path.Combine(_folder, "notes.md"), notes);
        File.WriteAllText(Path.Combine(_folder, "transcript.md"), transcript.ToString());
    }

    private List<TranscriptLine> Mentioned() => [.. _mentions.Order().Select(n => _lines[n])];

    private static MeetingNotes Copy(MeetingNotes notes)
    {
        var copy = new MeetingNotes { Summary = notes.Summary };
        copy.Points.AddRange(notes.Points);
        copy.Decisions.AddRange(notes.Decisions);
        copy.Actions.AddRange(notes.Actions);
        copy.Questions.AddRange(notes.Questions);
        foreach (var (number, text) in notes.Screens)
        {
            copy.Screens[number] = text;
        }

        return copy;
    }

    // Not cancellable: what already happened belongs on the record.
    private Task RecordAsync(string name, object data) => _tape.AppendEventAsync(name, data, TapeOrigins.Runtime);
}
