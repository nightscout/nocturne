namespace Nocturne.Tv.Core.Alerts;

/// <summary>What the remote can choose on a card.</summary>
public enum CardChoice
{
    Hide,
    Acknowledge,
}

/// <summary>The keys of the remote that a card answers to.</summary>
public enum RemoteKey
{
    Ok,
    Back,
    Left,
    Right,
    Up,
    Down,
    Other,
}

/// <summary>Someone whose alerts the TV shows.</summary>
/// <param name="Person">What the TV knows them by.</param>
/// <param name="Name">The name it shows.</param>
/// <param name="InContact">Whether their site answered recently.</param>
/// <param name="Panel">Their glucose.</param>
public sealed record FollowedPerson(Guid Person, string Name, bool InContact, GlucosePanel Panel)
{
    /// <summary>Whether their site lets the TV show insulin and carbs.</summary>
    public bool MayChart { get; init; } = true;
}

/// <summary>A card over what is playing.</summary>
/// <param name="Alert">The alert it shows.</param>
/// <param name="PersonName">Whose alert it is, or null when the TV follows one person.</param>
/// <param name="Selected">The choice the remote is on; null for a card the remote does not control.</param>
/// <param name="AcknowledgeFailed">Whether an acknowledgement from this TV did not go through, so the alert is still active.</param>
/// <param name="Stale">Whether the TV has lost contact with the site, so what it shows can be out of date.</param>
public sealed record AlertCard(
    TvAlert Alert, string? PersonName, CardChoice? Selected, bool AcknowledgeFailed, bool Stale)
{
    /// <summary>A critical alert gets the large card with the choices; any other a small one that ignores the remote.</summary>
    public bool Large => Alert.Severity == AlertSeverity.Critical;
}

/// <summary>What a critical card shrinks to, for as long as its alert is active.</summary>
/// <inheritdoc cref="AlertCard" path="/param"/>
public sealed record AlertPill(TvAlert Alert, string? PersonName, bool Stale);

/// <summary>All that is on the screen, the most serious first.</summary>
public sealed record ScreenView(IReadOnlyList<AlertCard> Cards, IReadOnlyList<AlertPill> Pills)
{
    /// <summary>The names of the people whose alerts no longer come, because their site ended the link to this TV.</summary>
    public IReadOnlyList<string> Ended { get; init; } = [];

    /// <summary>The less serious alerts that are still active after the time of their card. They are not on the screen.</summary>
    public IReadOnlyList<AlertCard> Passed { get; init; } = [];

    /// <summary>Whether a card takes the keys of the remote. They go to what is playing at any other time.</summary>
    public bool HoldsRemote => Cards.Any(c => c.Selected is not null);
}

/// <summary>Something the screen asks its host to do.</summary>
public abstract record ScreenRequest(AlertKey Alert);

/// <summary>Play the alert sound, then report it with <see cref="AlertScreen.Sounded"/>.</summary>
public sealed record PlaySound(AlertKey Alert) : ScreenRequest(Alert);

/// <summary>Tell the site that the alert was shown here.</summary>
public sealed record ReportShown(AlertKey Alert, bool SoundPlayed) : ScreenRequest(Alert);

/// <summary>Tell the site that someone at this TV saw the alert.</summary>
public sealed record ReportSeen(AlertKey Alert) : ScreenRequest(Alert);

/// <summary>Acknowledge the alert for everyone. A failure goes to <see cref="AlertScreen.AcknowledgeFailed"/>.</summary>
public sealed record Acknowledge(AlertKey Alert) : ScreenRequest(Alert);
