namespace RedStar.Agent.Configuration;

/// <summary>
/// Settings of <c>redstar-agent meeting</c> (<c>TapeAgent:Meetings</c>). There is deliberately no setting that relaxes
/// the owner's rules (output stays here, read only, no interaction with the meeting, Claude Code only): see <c>Meetings/MeetingRules</c>.
/// </summary>
internal sealed class MeetingOptions
{
    /// <summary>Whom the notes are for, as the name is said and shown in meetings. Required.</summary>
    public string OwnerName { get; set; } = "";

    /// <summary>Other names the owner is called (nicknames, first name), comma separated, for mentions and action items.</summary>
    public string OwnerAliases { get; set; } = "";

    /// <summary>
    /// The guest name shown to the meeting; empty means "RedStar for &lt;OwnerName&gt;". "(AI notetaker)" is always
    /// added, so nobody takes the guest for a person.
    /// </summary>
    public string DisplayName { get; set; } = "";

    /// <summary>Where each meeting gets its own private folder; empty means <c>%LOCALAPPDATA%/RedStar/meetings</c>. Must be a local disk.</summary>
    public string NotesDirectory { get; set; } = "";

    /// <summary>The installed browser that joins: <c>msedge</c> or <c>chrome</c>.</summary>
    public string BrowserChannel { get; set; } = "msedge";

    /// <summary>How long before the invitation's start time to join.</summary>
    public int JoinEarlyMinutes { get; set; } = 1;

    /// <summary>How long to wait to be let in. Teams itself drops a guest from the lobby after 30 minutes, Google Meet sooner.</summary>
    public int LobbyTimeoutMinutes { get; set; } = 30;

    /// <summary>Leave after this long without any caption.</summary>
    public int LeaveAfterSilentMinutes { get; set; } = 30;

    /// <summary>Leave after this long whatever happens.</summary>
    public int MaxMeetingMinutes { get; set; } = 240;

    /// <summary>How often new captions are turned into notes.</summary>
    public int NotesIntervalSeconds { get; set; } = 120;

    /// <summary>The most transcript and notes (estimated tokens) one model call gets.</summary>
    public int ContextTokens { get; set; } = 40_000;

    /// <summary>Whether to keep and read what is shared on screen (slides, documents). Camera video is never captured.</summary>
    public bool CaptureSharedScreen { get; set; } = true;

    /// <summary>The least time between two pictures of the shared screen.</summary>
    public int ScreenIntervalSeconds { get; set; } = 10;

    /// <summary>The most pictures of the shared screen kept in one meeting.</summary>
    public int MaxScreens { get; set; } = 150;

    public IReadOnlyList<string> OwnerNames() =>
        [.. new[] { OwnerName }.Concat(OwnerAliases.Split(',')).Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    public string GuestName()
    {
        const string suffix = " (AI notetaker)";
        var name = DisplayName.Trim() is { Length: > 0 } configured ? configured : $"RedStar for {OwnerName.Trim()}";
        return (name.Length > 45 ? name[..45].TrimEnd() : name) + suffix;
    }

    public string ResolveNotesDirectory() =>
        !string.IsNullOrWhiteSpace(NotesDirectory)
            ? Environment.ExpandEnvironmentVariables(NotesDirectory)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
                "RedStar", "meetings");
}
