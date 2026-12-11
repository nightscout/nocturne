namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// The one map from an alert's severity to the urgency a notification or an attention reason shows.
/// </summary>
public static class AlertRuleSeverityExtensions
{
    /// <summary>
    /// A value no arm names reads as <see cref="NotificationUrgency.Warn"/>, so a severity added without a
    /// mapping is never shown as less than a warning.
    /// </summary>
    public static NotificationUrgency ToUrgency(this AlertRuleSeverity severity) =>
        severity switch
        {
            AlertRuleSeverity.Critical => NotificationUrgency.Urgent,
            AlertRuleSeverity.Warning => NotificationUrgency.Warn,
            AlertRuleSeverity.Info => NotificationUrgency.Info,
            _ => NotificationUrgency.Warn,
        };

    /// <summary>
    /// An alert whose severity is unknown reads as <see cref="NotificationUrgency.Warn"/>, as an unnamed severity does.
    /// </summary>
    public static NotificationUrgency ToUrgency(this AlertRuleSeverity? severity) =>
        severity is { } known ? known.ToUrgency() : NotificationUrgency.Warn;
}
