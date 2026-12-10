namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// The one map from an alert's severity to the urgency a notification or an attention reason shows.
/// </summary>
public static class AlertRuleSeverityExtensions
{
    /// <summary>
    /// Critical is <see cref="NotificationUrgency.Urgent"/>, warning is <see cref="NotificationUrgency.Warn"/> and
    /// info is <see cref="NotificationUrgency.Info"/>. A value no arm names reads as <see cref="NotificationUrgency.Warn"/>,
    /// so a severity added without a mapping is never shown as less than a warning.
    /// </summary>
    public static NotificationUrgency ToUrgency(this AlertRuleSeverity severity) =>
        severity switch
        {
            AlertRuleSeverity.Critical => NotificationUrgency.Urgent,
            AlertRuleSeverity.Warning => NotificationUrgency.Warn,
            AlertRuleSeverity.Info => NotificationUrgency.Info,
            _ => NotificationUrgency.Warn,
        };
}
