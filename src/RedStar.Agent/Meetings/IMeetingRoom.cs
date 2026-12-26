namespace RedStar.Agent.Meetings;

internal enum RoomState
{
    Joining,
    Lobby,

    /// <summary>The page asks for something only a person may give (an e-mailed code, a CAPTCHA).</summary>
    NeedsOwner,
    InMeeting,

    /// <summary>The meeting admits only signed-in people; the agent never signs in.</summary>
    SignInRequired,
    Denied,
    Ended,
}

/// <param name="Screen">What is shared on screen, as a small grey-scale print to compare with the last one; null when nothing is.</param>
internal sealed record RoomReading(RoomState State, bool CaptionsShown, IReadOnlyList<Caption> Captions, int[]? Screen = null);

/// <summary>
/// A meeting as the agent may use it. This is the whole surface: join, read captions and the shared screen, show itself captions, leave. Nothing here
/// can speak, write, react or share, and nothing may be added that does (rule 3 of <see cref="MeetingRules"/>;
/// <c>MeetingRulesTests</c> checks the member list).
/// </summary>
internal interface IMeetingRoom : IAsyncDisposable
{
    Task JoinAsync(Uri meeting, string guestName, CancellationToken cancellationToken);

    Task<RoomReading> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Shows live captions in the agent's own view; other participants' views don't change.</summary>
    Task ShowCaptionsAsync(CancellationToken cancellationToken);

    /// <summary>A JPEG of the screen someone shares now; null when nobody does. Never camera video.</summary>
    Task<byte[]?> CaptureSharedScreenAsync(CancellationToken cancellationToken);

    Task LeaveAsync();
}
