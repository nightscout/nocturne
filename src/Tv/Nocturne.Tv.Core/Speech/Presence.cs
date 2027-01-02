namespace Nocturne.Tv.Core.Speech;

/// <summary>What is known of someone at the app's own screen.</summary>
public enum Viewer
{
    Here,

    /// <summary>They opened the screen or pressed a key on it, and what they want to hear can still come.</summary>
    Asks,

    /// <summary>They can have left it for something else.</summary>
    Unknown,
}

/// <summary>
/// Whether the app's own screen is in front. The app is not told when someone leaves it with the Home button, so it asks
/// the TV whether it is.
/// </summary>
/// <remarks>
/// An alert over a film also counts as the app, and the TV does not tell it from the screen. A TV that never says that
/// the app is in front is not believed when it says that it is not: the screen would be silent for someone who looks at it.
/// </remarks>
public sealed class Presence
{
    /// <summary>How long after someone opened the app the TV can still have what was there before.</summary>
    public static readonly TimeSpan OpensFor = TimeSpan.FromSeconds(3);

    /// <summary>How long after that it is asked whether it ever says that the app is in front.</summary>
    private static readonly TimeSpan LearnsFor = TimeSpan.FromMinutes(1);

    /// <summary>How long a key can take to change the screen.</summary>
    private static readonly TimeSpan KeyAsksFor = TimeSpan.FromSeconds(2);

    /// <summary>How long a site can take to give the glucose that someone opened the app for.</summary>
    private static readonly TimeSpan OpeningAsksFor = TimeSpan.FromSeconds(20);

    /// <summary>After this what the TV said last does not count any more.</summary>
    private static readonly TimeSpan OldAfter = TimeSpan.FromSeconds(5);

    private bool _tells;
    private bool? _last;
    private bool _isSure;
    private DateTimeOffset _openedAt;
    private DateTimeOffset _asksUntil;
    private DateTimeOffset _knownAt;

    public bool IsInFront { get; private set; }

    /// <summary>Whether to ask the TV also while nobody needs the answer yet.</summary>
    public bool Learns(DateTimeOffset now) => now - _openedAt < (_tells ? OpensFor : LearnsFor);

    /// <param name="isAlerting">Whether an alert is up. During one, and until the TV answered after it, someone can have left.</param>
    /// <param name="now">The time now.</param>
    public Viewer ViewerAt(bool isAlerting, DateTimeOffset now) =>
        now < _asksUntil ? Viewer.Asks : isAlerting || !_isSure ? Viewer.Unknown : Viewer.Here;

    /// <summary>Takes note that someone opened the app.</summary>
    public void Opened(DateTimeOffset now)
    {
        _openedAt = now;
        Used(now);
        _asksUntil = now + OpeningAsksFor;
    }

    /// <summary>Takes note that someone pressed a key on the app's own screen.</summary>
    public void Used(DateTimeOffset now)
    {
        (IsInFront, _isSure, _last, _knownAt) = (true, true, null, now);
        if (_asksUntil < now + KeyAsksFor)
            _asksUntil = now + KeyAsksFor;
    }

    /// <summary>Begins to depend on the answer. One from long ago does not count: a film can be playing since.</summary>
    public void Wake(DateTimeOffset now)
    {
        if (now - _knownAt >= OldAfter)
            (IsInFront, _isSure, _last) = (false, false, null);
    }

    /// <summary>Takes over what the TV says.</summary>
    /// <param name="inFront">Whether it counts the app as in front.</param>
    /// <param name="isAlerting">Whether an alert is up.</param>
    /// <param name="now">The time now.</param>
    public void Take(bool inFront, bool isAlerting, DateTimeOffset now)
    {
        _tells |= inFront;
        if (isAlerting)
        {
            (_isSure, _last) = (false, null);
            return;
        }

        // The TV can be a moment behind, so it has to say it twice.
        var isAgain = _last == inFront;
        _last = inFront;
        if (isAgain && (inFront || now - _openedAt >= OpensFor))
            (IsInFront, _isSure, _knownAt) = (inFront || !_tells, true, now);
    }
}
