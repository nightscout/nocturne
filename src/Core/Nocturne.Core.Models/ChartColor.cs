using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>
/// Semantic color assignments for chart elements.
/// Values are kebab-case strings matching CSS custom property names,
/// so the frontend can resolve colors with: <c>var(--{value})</c>.
/// Backend code assigns these values; the frontend performs no color computation.
/// </summary>
/// <remarks>
/// The enum member values (e.g., <c>"glucose-in-range"</c>) map directly to CSS custom properties
/// defined in the Nocturne theme. Adding a new member requires a corresponding CSS variable.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<ChartColor>))]
public enum ChartColor
{
    // Glucose ranges
    [EnumMember(Value = "glucose-very-low"), JsonStringEnumMemberName("glucose-very-low")]
    GlucoseVeryLow,

    [EnumMember(Value = "glucose-low"), JsonStringEnumMemberName("glucose-low")]
    GlucoseLow,

    [EnumMember(Value = "glucose-in-range"), JsonStringEnumMemberName("glucose-in-range")]
    GlucoseInRange,

    [EnumMember(Value = "glucose-high"), JsonStringEnumMemberName("glucose-high")]
    GlucoseHigh,

    [EnumMember(Value = "glucose-very-high"), JsonStringEnumMemberName("glucose-very-high")]
    GlucoseVeryHigh,

    // Insulin
    [EnumMember(Value = "insulin-bolus"), JsonStringEnumMemberName("insulin-bolus")]
    InsulinBolus,

    [EnumMember(Value = "insulin-basal"), JsonStringEnumMemberName("insulin-basal")]
    InsulinBasal,

    [EnumMember(Value = "insulin-temp-basal"), JsonStringEnumMemberName("insulin-temp-basal")]
    InsulinTempBasal,

    /// <summary>The part of an extended bolus delivered as a temp basal that lies above the schedule; bolus insulin, so no basal hue.</summary>
    [EnumMember(Value = "insulin-extended-bolus"), JsonStringEnumMemberName("insulin-extended-bolus")]
    InsulinExtendedBolus,

    /// <summary>The rate the basal schedule calls for: the basal hue, told apart from delivered and temp basal by lightness.</summary>
    [EnumMember(Value = "insulin-scheduled-basal"), JsonStringEnumMemberName("insulin-scheduled-basal")]
    InsulinScheduledBasal,

    /// <summary>Time with no known basal rate; no basal hue, since it is not delivery.</summary>
    [EnumMember(Value = "insulin-basal-unknown"), JsonStringEnumMemberName("insulin-basal-unknown")]
    InsulinBasalUnknown,

    // Carbs
    [EnumMember(Value = "carbs"), JsonStringEnumMemberName("carbs")]
    Carbs,

    // Pump modes
    [EnumMember(Value = "pump-mode-automatic"), JsonStringEnumMemberName("pump-mode-automatic")]
    PumpModeAutomatic,

    [EnumMember(Value = "pump-mode-limited"), JsonStringEnumMemberName("pump-mode-limited")]
    PumpModeLimited,

    [EnumMember(Value = "pump-mode-manual"), JsonStringEnumMemberName("pump-mode-manual")]
    PumpModeManual,

    [EnumMember(Value = "pump-mode-boost"), JsonStringEnumMemberName("pump-mode-boost")]
    PumpModeBoost,

    [EnumMember(Value = "pump-mode-ease-off"), JsonStringEnumMemberName("pump-mode-ease-off")]
    PumpModeEaseOff,

    [EnumMember(Value = "pump-mode-sleep"), JsonStringEnumMemberName("pump-mode-sleep")]
    PumpModeSleep,

    [EnumMember(Value = "pump-mode-exercise"), JsonStringEnumMemberName("pump-mode-exercise")]
    PumpModeExercise,

    [EnumMember(Value = "pump-mode-suspended"), JsonStringEnumMemberName("pump-mode-suspended")]
    PumpModeSuspended,

    [EnumMember(Value = "pump-mode-off"), JsonStringEnumMemberName("pump-mode-off")]
    PumpModeOff,

    [EnumMember(Value = "pump-mode-liberty"), JsonStringEnumMemberName("pump-mode-liberty")]
    PumpModeLiberty,

    // System events
    [EnumMember(Value = "system-event-alarm"), JsonStringEnumMemberName("system-event-alarm")]
    SystemEventAlarm,

    [EnumMember(Value = "system-event-hazard"), JsonStringEnumMemberName("system-event-hazard")]
    SystemEventHazard,

    [EnumMember(Value = "system-event-warning"), JsonStringEnumMemberName("system-event-warning")]
    SystemEventWarning,

    [EnumMember(Value = "system-event-info"), JsonStringEnumMemberName("system-event-info")]
    SystemEventInfo,

    // Activities
    [EnumMember(Value = "activity-sleep"), JsonStringEnumMemberName("activity-sleep")]
    ActivitySleep,

    [EnumMember(Value = "activity-exercise"), JsonStringEnumMemberName("activity-exercise")]
    ActivityExercise,

    [EnumMember(Value = "activity-illness"), JsonStringEnumMemberName("activity-illness")]
    ActivityIllness,

    [EnumMember(Value = "activity-travel"), JsonStringEnumMemberName("activity-travel")]
    ActivityTravel,

    // Trackers
    [EnumMember(Value = "tracker-sensor"), JsonStringEnumMemberName("tracker-sensor")]
    TrackerSensor,

    [EnumMember(Value = "tracker-cannula"), JsonStringEnumMemberName("tracker-cannula")]
    TrackerCannula,

    [EnumMember(Value = "tracker-pod"), JsonStringEnumMemberName("tracker-pod")]
    TrackerPod,

    [EnumMember(Value = "tracker-reservoir"), JsonStringEnumMemberName("tracker-reservoir")]
    TrackerReservoir,

    [EnumMember(Value = "tracker-battery"), JsonStringEnumMemberName("tracker-battery")]
    TrackerBattery,

    [EnumMember(Value = "tracker-consumable"), JsonStringEnumMemberName("tracker-consumable")]
    TrackerConsumable,

    [EnumMember(Value = "tracker-appointment"), JsonStringEnumMemberName("tracker-appointment")]
    TrackerAppointment,

    [EnumMember(Value = "tracker-reminder"), JsonStringEnumMemberName("tracker-reminder")]
    TrackerReminder,

    [EnumMember(Value = "tracker-custom"), JsonStringEnumMemberName("tracker-custom")]
    TrackerCustom,

    // Health
    [EnumMember(Value = "heart-rate"), JsonStringEnumMemberName("heart-rate")]
    HeartRate,

    [EnumMember(Value = "steps"), JsonStringEnumMemberName("steps")]
    Steps,

    // Generic
    [EnumMember(Value = "chart-1"), JsonStringEnumMemberName("chart-1")]
    Profile,

    [EnumMember(Value = "chart-2"), JsonStringEnumMemberName("chart-2")]
    Override,

    /// <summary>A series hue, for a layer whose fields' colour an earlier layer on its track takes.</summary>
    [EnumMember(Value = "chart-3"), JsonStringEnumMemberName("chart-3")]
    Chart3,

    [EnumMember(Value = "chart-4"), JsonStringEnumMemberName("chart-4")]
    Chart4,

    [EnumMember(Value = "chart-5"), JsonStringEnumMemberName("chart-5")]
    Chart5,

    [EnumMember(Value = "muted-foreground"), JsonStringEnumMemberName("muted-foreground")]
    MutedForeground,

    [EnumMember(Value = "primary"), JsonStringEnumMemberName("primary")]
    Primary,
}
