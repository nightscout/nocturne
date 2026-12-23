using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>
/// Category of tracker for grouping and UI filtering
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<TrackerCategory>))]
public enum TrackerCategory
{
    /// <summary>
    /// Pump parts and other consumables that are not a sensor, site, reservoir or battery, such as
    /// a pump's battery lid
    /// </summary>
    Consumable,

    /// <summary>
    /// Insulin reservoirs and cartridges
    /// </summary>
    Reservoir,

    /// <summary>
    /// Appointments: doctor visits, educator sessions, blood tests
    /// </summary>
    Appointment,

    /// <summary>
    /// General reminders: prescriptions, refills, etc.
    /// </summary>
    Reminder,

    /// <summary>
    /// User-defined custom category
    /// </summary>
    Custom,

    /// <summary>
    /// CGM Sensor: continuous glucose monitor sensor
    /// </summary>
    Sensor,

    /// <summary>
    /// Cannula/Infusion Site: insulin pump cannula or infusion site
    /// </summary>
    Cannula,

    /// <summary>
    /// Battery: pump or CGM battery
    /// </summary>
    Battery,

    /// <summary>
    /// A pump disposable that is the site and the reservoir together, such as an Omnipod pod
    /// </summary>
    Pod
}

/// <summary>
/// Reason for completing/ending a tracker instance
/// Category-aware: different reasons apply to different tracker types
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<CompletionReason>))]
public enum CompletionReason
{
    // === General (all categories) ===

    /// <summary>
    /// Normal completion at or near expected time
    /// </summary>
    Completed,

    /// <summary>
    /// Ran past expected lifespan
    /// </summary>
    Expired,

    /// <summary>
    /// Free-form reason, see CompletionNotes
    /// </summary>
    Other,

    // === Consumable-specific ===

    /// <summary>
    /// Device/sensor failure (error codes, malfunction)
    /// </summary>
    Failed,

    /// <summary>
    /// Physical detachment from body
    /// </summary>
    FellOff,

    /// <summary>
    /// Replaced before threshold (discomfort, site issues, travel)
    /// </summary>
    ReplacedEarly,

    // === Reservoir-specific ===

    /// <summary>
    /// Ran out of insulin
    /// </summary>
    Empty,

    /// <summary>
    /// Refilled or replaced cartridge
    /// </summary>
    Refilled,

    // === Appointment-specific ===

    /// <summary>
    /// Appointment completed successfully
    /// </summary>
    Attended,

    /// <summary>
    /// Appointment moved to different date
    /// </summary>
    Rescheduled,

    /// <summary>
    /// Appointment cancelled entirely
    /// </summary>
    Cancelled,

    /// <summary>
    /// Failed to attend appointment
    /// </summary>
    Missed
}

/// <summary>
/// Urgency level for tracker notification thresholds and in-app notifications.
/// Used by tracker definitions, <see cref="InAppNotificationDto"/>, and <see cref="NotificationTemplate"/>.
/// </summary>
/// <seealso cref="NotificationCategory"/>
/// <seealso cref="InAppNotificationDto"/>
[JsonConverter(typeof(JsonStringEnumConverter<NotificationUrgency>))]
public enum NotificationUrgency
{
    Info,

    /// <summary>
    /// Warning level notification
    /// </summary>
    Warn,

    /// <summary>
    /// Hazard level notification (more urgent than warning)
    /// </summary>
    Hazard,

    /// <summary>
    /// Urgent notification (highest priority)
    /// </summary>
    Urgent
}

/// <summary>
/// Dashboard visibility threshold for tracker pills
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<DashboardVisibility>))]
public enum DashboardVisibility
{
    /// <summary>
    /// Never show on dashboard
    /// </summary>
    Off,

    Always,

    /// <summary>
    /// Show when age reaches info threshold
    /// </summary>
    Info,

    /// <summary>
    /// Show when age reaches warn threshold
    /// </summary>
    Warn,

    /// <summary>
    /// Show when age reaches hazard threshold
    /// </summary>
    Hazard,

    /// <summary>
    /// Show when age reaches urgent threshold
    /// </summary>
    Urgent
}

/// <summary>Reads a stored or submitted <see cref="DashboardVisibility"/> name.</summary>
public static class DashboardVisibilities
{
    /// <summary>
    /// Matches <paramref name="value"/> to a level ignoring letter case; null or empty is
    /// <see cref="DashboardVisibility.Always"/>. False for any other text.
    /// </summary>
    public static bool TryRead(string? value, out DashboardVisibility visibility)
    {
        if (string.IsNullOrEmpty(value))
        {
            visibility = DashboardVisibility.Always;
            return true;
        }

        if (EnumNames.TryParseDefined(value, out visibility))
        {
            return true;
        }

        visibility = DashboardVisibility.Always;
        return false;
    }

    /// <summary>The level <paramref name="value"/> names; anything unrecognised reads as Always.</summary>
    public static DashboardVisibility Read(string? value)
    {
        TryRead(value, out var visibility);
        return visibility;
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<TrackerMode>))]
public enum TrackerMode
{
    /// <summary>
    /// Duration-based tracker - runs from StartedAt for LifespanHours
    /// </summary>
    Duration,

    /// <summary>
    /// Event-based tracker - occurs at ScheduledAt datetime
    /// </summary>
    Event
}

/// <summary>
/// How a bolus was calculated/initiated by an APS system
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<CalculationType>))]
public enum CalculationType
{
    /// <summary>
    /// User requested, system calculated recommended dose
    /// </summary>
    Suggested,

    /// <summary>
    /// User entered amount directly without system calculation
    /// </summary>
    Manual,

    /// <summary>
    /// AID system initiated automatically (auto-bolus)
    /// </summary>
    Automatic
}

/// <summary>
/// Reason why a notification was archived
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<NotificationArchiveReason>))]
public enum NotificationArchiveReason
{
    /// <summary>
    /// User completed the action associated with the notification
    /// </summary>
    Completed,

    /// <summary>
    /// User dismissed the notification without completing the action
    /// </summary>
    Dismissed,

    /// <summary>
    /// Automatic resolution condition was met (e.g., glucose returned to range)
    /// </summary>
    ConditionMet,

    /// <summary>
    /// Notification expired based on its configured expiration time
    /// </summary>
    Expired,

    /// <summary>
    /// Displaced by a newer notification once its source reached the per-source active cap
    /// </summary>
    Superseded,

    /// <summary>
    /// Taken back by the sender outside Nocturne that sent it
    /// </summary>
    Withdrawn
}

/// <summary>
/// Broad rendering category for notifications. Determines visual treatment (icon shape,
/// color palette, default sound) without coupling to a specific notification type.
/// </summary>
/// <seealso cref="NotificationUrgency"/>
/// <seealso cref="InAppNotificationDto"/>
/// <seealso cref="NotificationTemplate"/>
[JsonConverter(typeof(JsonStringEnumConverter<NotificationCategory>))]
public enum NotificationCategory
{
    /// <summary>
    /// Passive informational notifications (e.g., statistics summary, help response).
    /// Default value — safest fallback for uninitialized notifications.
    /// </summary>
    Informational,

    /// <summary>
    /// Time-sensitive alerts requiring immediate attention (e.g., predicted low, urgent high)
    /// </summary>
    Alert,

    /// <summary>
    /// Notifications that require user action to resolve (e.g., unconfigured tracker, login request)
    /// </summary>
    ActionRequired,

    /// <summary>
    /// Gentle reminders for optional actions (e.g., suggested meal match, tracker reset)
    /// </summary>
    Reminder
}

/// <summary>
/// A consumable a device event can renew. <see cref="V4.DeviceRenewals"/> names the event kinds that
/// renew each one. Legacy Nightscout shows each one's age as a pill (SAGE, CAGE, IAGE, BAGE), which a
/// tenant with no tracker for it still sees as a fallback.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<LegacyConsumableKind>))]
public enum LegacyConsumableKind
{
    /// <summary>CGM sensor (SAGE).</summary>
    Sensor,

    /// <summary>Infusion site, cannula or pod (CAGE).</summary>
    Site,

    /// <summary>Insulin reservoir or cartridge (IAGE).</summary>
    Reservoir,

    /// <summary>Pump battery (BAGE).</summary>
    PumpBattery,
}
