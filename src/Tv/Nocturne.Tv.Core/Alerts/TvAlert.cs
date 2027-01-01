namespace Nocturne.Tv.Core.Alerts;

/// <summary>How serious an alert is, least serious first.</summary>
public enum AlertSeverity
{
    Info,
    Warning,
    Critical,
}

/// <summary>One alert of one of the people this TV follows.</summary>
public readonly record struct AlertKey(Guid Person, Guid Alert);

/// <summary>An alert that is active.</summary>
/// <param name="Key">Whose alert it is, and which.</param>
/// <param name="RuleName">The name of the alert, as its owner wrote it.</param>
/// <param name="Severity">How serious it is.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="RequestedByRule">Whether the alert names this TV as one of its channels.</param>
/// <param name="CanAcknowledge">
/// Whether acknowledging it here stops it for everyone. Where it would only mute the TV owner's own phone,
/// the TV does not offer it.
/// </param>
/// <param name="Answered">
/// Whether someone acknowledged, snoozed or silenced it. It does not show then, but it can open again, and one
/// that was hidden here has to stay so.
/// </param>
public sealed record TvAlert(
    AlertKey Key,
    string RuleName,
    AlertSeverity Severity,
    DateTimeOffset StartedAt,
    bool RequestedByRule,
    bool CanAcknowledge,
    bool Answered = false);

/// <summary>What the person at this TV chose. It holds for everyone the TV follows.</summary>
/// <param name="From">The least serious alert to show when its rule does not name the TV. An info alert always needs its rule to.</param>
/// <param name="Sound">Whether a critical alert plays a sound.</param>
public sealed record AlertScreenSettings(AlertSeverity From = AlertSeverity.Warning, bool Sound = true);
