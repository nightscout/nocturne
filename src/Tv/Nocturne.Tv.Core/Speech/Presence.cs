namespace Nocturne.Tv.Core.Speech;

/// <summary>
/// Whether the app's own screen is in front. The app is not told when someone leaves it with the Home button, so it asks
/// the TV which apps are in front.
/// </summary>
/// <remarks>
/// A TV that never says that the app is in front is not believed when it says that it is not: the screen would be silent
/// for someone who looks at it.
/// </remarks>
public sealed class Presence
{
    private bool _wasInFront;
    private bool? _last;

    public bool IsInFront { get; private set; }

    /// <summary>Takes note that someone opened the app.</summary>
    public void Opened() => (IsInFront, _wasInFront, _last) = (true, false, null);

    /// <summary>Takes over what the TV says.</summary>
    /// <param name="inFront">Whether it counts the app as in front.</param>
    /// <param name="isAlerting">Whether an alert is up, which also counts as the app, over whatever plays.</param>
    public void Take(bool inFront, bool isAlerting)
    {
        // The TV can be a moment behind, so it has to say it twice.
        var isSure = !isAlerting && _last == inFront;
        _last = isAlerting ? null : inFront;
        if (!isSure)
            return;
        _wasInFront |= inFront;
        if (_wasInFront)
            IsInFront = inFront;
    }
}
