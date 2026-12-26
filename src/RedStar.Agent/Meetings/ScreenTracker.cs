namespace RedStar.Agent.Meetings;

/// <summary>A picture of what was shared on screen, kept in the meeting folder as <see cref="File"/>.</summary>
internal sealed record SharedScreen(int Number, DateTimeOffset At, string File);

/// <summary>
/// Decides when the shared screen is worth a new picture: it differs from the last one kept and has stopped moving, so a
/// slide is taken once and not halfway through its transition.
/// </summary>
/// <param name="interval">The least time between two pictures.</param>
internal sealed class ScreenTracker(TimeSpan interval)
{
    /// <summary>Something that never stops moving (a shared video) still gets a picture this long after it changed.</summary>
    private static readonly TimeSpan MovingLimit = TimeSpan.FromSeconds(30);

    private int[]? _kept;
    private int[]? _previous;
    private DateTimeOffset _keptAt = DateTimeOffset.MinValue;
    private DateTimeOffset? _changedAt;

    /// <param name="print">The screen as a small grey-scale image, one 0-255 value per cell; null when nothing is shared.</param>
    public bool ShouldKeep(int[]? print, DateTimeOffset now)
    {
        var still = print is not null && _previous is not null && !Differs(_previous, print);
        _previous = print;
        if (print is null || (_kept is not null && !Differs(_kept, print)))
        {
            _changedAt = null;
            return false;
        }

        _changedAt ??= now;
        return (still || now - _changedAt >= MovingLimit) && now - _keptAt >= interval;
    }

    public void Kept(int[] print, DateTimeOffset now)
    {
        (_kept, _keptAt, _changedAt) = (print, now, null);
    }

    /// <summary>Whether more than 2% of the cells changed visibly. A mouse pointer or a clock changes fewer.</summary>
    private static bool Differs(int[] a, int[] b) =>
        a.Length != b.Length || a.Zip(b).Count(cell => Math.Abs(cell.First - cell.Second) > 12) > a.Length / 50;
}
