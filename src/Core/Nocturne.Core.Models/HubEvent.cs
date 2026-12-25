using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>
/// The events the SignalR hubs send, by the client method name they arrive under. The names Nightscout's
/// socket has keep its spelling.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<HubEvent>))]
public enum HubEvent
{
    [EnumMember(Value = "dataUpdate"), JsonStringEnumMemberName("dataUpdate")]
    DataUpdate,

    [EnumMember(Value = "retroUpdate"), JsonStringEnumMemberName("retroUpdate")]
    RetroUpdate,

    [EnumMember(Value = "create"), JsonStringEnumMemberName("create")]
    Create,

    [EnumMember(Value = "update"), JsonStringEnumMemberName("update")]
    Update,

    [EnumMember(Value = "delete"), JsonStringEnumMemberName("delete")]
    Delete,

    [EnumMember(Value = "trackerUpdate"), JsonStringEnumMemberName("trackerUpdate")]
    TrackerUpdate,

    [EnumMember(Value = "trackerDefinitionUpdate"), JsonStringEnumMemberName("trackerDefinitionUpdate")]
    TrackerDefinitionUpdate,

    [EnumMember(Value = "notificationCreated"), JsonStringEnumMemberName("notificationCreated")]
    NotificationCreated,

    [EnumMember(Value = "notificationUpdated"), JsonStringEnumMemberName("notificationUpdated")]
    NotificationUpdated,

    [EnumMember(Value = "notificationArchived"), JsonStringEnumMemberName("notificationArchived")]
    NotificationArchived,

    [EnumMember(Value = "device_action"), JsonStringEnumMemberName("device_action")]
    DeviceAction,

    [EnumMember(Value = "device_notification"), JsonStringEnumMemberName("device_notification")]
    DeviceNotification,

    [EnumMember(Value = "notification"), JsonStringEnumMemberName("notification")]
    Notification,

    [EnumMember(Value = "announcement"), JsonStringEnumMemberName("announcement")]
    Announcement,

    [EnumMember(Value = "treatment_announcement"), JsonStringEnumMemberName("treatment_announcement")]
    TreatmentAnnouncement,

    [EnumMember(Value = "alarm"), JsonStringEnumMemberName("alarm")]
    Alarm,

    [EnumMember(Value = "urgent_alarm"), JsonStringEnumMemberName("urgent_alarm")]
    UrgentAlarm,

    [EnumMember(Value = "clear_alarm"), JsonStringEnumMemberName("clear_alarm")]
    ClearAlarm,

    [EnumMember(Value = "overlay_clear_alarm"), JsonStringEnumMemberName("overlay_clear_alarm")]
    OverlayClearAlarm,

    [EnumMember(Value = "ackConfirm"), JsonStringEnumMemberName("ackConfirm")]
    AckConfirm,

    [EnumMember(Value = "alarmAck"), JsonStringEnumMemberName("alarmAck")]
    AlarmAck,

    /// <summary>The alert engine's own alarm. The bridge relays the three engine events to the Socket.IO
    /// <c>/alarm</c> namespace alone: the web app shows engine alerts as in-app notifications and keeps its
    /// alarm overlay for alarms raised through v2 notifications.</summary>
    [EnumMember(Value = "engine_alarm"), JsonStringEnumMemberName("engine_alarm")]
    EngineAlarm,

    [EnumMember(Value = "engine_urgent_alarm"), JsonStringEnumMemberName("engine_urgent_alarm")]
    EngineUrgentAlarm,

    [EnumMember(Value = "engine_clear_alarm"), JsonStringEnumMemberName("engine_clear_alarm")]
    EngineClearAlarm,

    [EnumMember(Value = "configChanged"), JsonStringEnumMemberName("configChanged")]
    ConfigChanged,

    [EnumMember(Value = "syncProgress"), JsonStringEnumMemberName("syncProgress")]
    SyncProgress,

    [EnumMember(Value = "overviewUpdate"), JsonStringEnumMemberName("overviewUpdate")]
    OverviewUpdate,

    [EnumMember(Value = "alert_dispatch"), JsonStringEnumMemberName("alert_dispatch")]
    AlertDispatch,

    [EnumMember(Value = "alert_resolved"), JsonStringEnumMemberName("alert_resolved")]
    AlertResolved,

    [EnumMember(Value = "alert_acknowledged"), JsonStringEnumMemberName("alert_acknowledged")]
    AlertAcknowledged,

    [EnumMember(Value = "alert_snoozed"), JsonStringEnumMemberName("alert_snoozed")]
    AlertSnoozed,

    [EnumMember(Value = "alert_silenced"), JsonStringEnumMemberName("alert_silenced")]
    AlertSilenced,

    [EnumMember(Value = "alert_released"), JsonStringEnumMemberName("alert_released")]
    AlertReleased,

    [EnumMember(Value = "alert_test_fire"), JsonStringEnumMemberName("alert_test_fire")]
    AlertTestFire,

    [EnumMember(Value = "glucose_reading"), JsonStringEnumMemberName("glucose_reading")]
    GlucoseReading,
}
