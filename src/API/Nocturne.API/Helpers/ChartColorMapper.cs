using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Helpers;

/// <summary>
/// Maps domain enums to ChartColor values for chart visualization.
/// Single source of truth for all chart color assignments.
/// </summary>
public static class ChartColorMapper
{
    public static ChartColor FromPumpMode(string state) =>
        PumpModeLines.ModeOf(state) switch
        {
            PumpModeState.Automatic => ChartColor.PumpModeAutomatic,
            PumpModeState.Limited => ChartColor.PumpModeLimited,
            PumpModeState.Manual => ChartColor.PumpModeManual,
            PumpModeState.Boost => ChartColor.PumpModeBoost,
            PumpModeState.EaseOff => ChartColor.PumpModeEaseOff,
            PumpModeState.Sleep => ChartColor.PumpModeSleep,
            PumpModeState.Exercise => ChartColor.PumpModeExercise,
            PumpModeState.Suspended => ChartColor.PumpModeSuspended,
            PumpModeState.Off => ChartColor.PumpModeOff,
            PumpModeState.Liberty => ChartColor.PumpModeLiberty,
            _ => ChartColor.PumpModeManual,
        };

    public static ChartColor FromSystemEvent(SystemEventType type) =>
        type switch
        {
            SystemEventType.Alarm => ChartColor.SystemEventAlarm,
            SystemEventType.Hazard => ChartColor.SystemEventHazard,
            SystemEventType.Warning => ChartColor.SystemEventWarning,
            SystemEventType.Info => ChartColor.SystemEventInfo,
            _ => ChartColor.SystemEventInfo,
        };

    public static ChartColor FromDeviceEvent(DeviceEventType type) =>
        type == DeviceEventType.SensorStop ? ChartColor.GlucoseLow
        : DeviceRenewals.KindOf(type) switch
        {
            LegacyConsumableKind.Sensor => ChartColor.GlucoseInRange,
            LegacyConsumableKind.Site => ChartColor.InsulinBolus,
            LegacyConsumableKind.Reservoir => ChartColor.InsulinBasal,
            LegacyConsumableKind.PumpBattery => ChartColor.Carbs,
            _ => ChartColor.MutedForeground,
        };

    public static ChartColor FromTracker(TrackerCategory category) =>
        category switch
        {
            TrackerCategory.Sensor => ChartColor.TrackerSensor,
            TrackerCategory.Cannula => ChartColor.TrackerCannula,
            TrackerCategory.Pod => ChartColor.TrackerPod,
            TrackerCategory.Reservoir => ChartColor.TrackerReservoir,
            TrackerCategory.Battery => ChartColor.TrackerBattery,
            TrackerCategory.Consumable => ChartColor.TrackerConsumable,
            TrackerCategory.Appointment => ChartColor.TrackerAppointment,
            TrackerCategory.Reminder => ChartColor.TrackerReminder,
            TrackerCategory.Custom => ChartColor.TrackerCustom,
            _ => ChartColor.MutedForeground,
        };

    public static ChartColor FromActivity(StateSpanCategory category) =>
        category switch
        {
            StateSpanCategory.Exercise => ChartColor.ActivityExercise,
            StateSpanCategory.Illness => ChartColor.ActivityIllness,
            StateSpanCategory.Travel => ChartColor.ActivityTravel,
            _ => ChartColor.MutedForeground,
        };

    public static ChartColor FromOverride(string state) =>
        EnumNames.TryParseDefined<PumpModeState>(state, out var mode)
            ? mode switch
            {
                PumpModeState.Boost => ChartColor.PumpModeBoost,
                PumpModeState.Exercise => ChartColor.PumpModeExercise,
                PumpModeState.Sleep => ChartColor.PumpModeSleep,
                PumpModeState.EaseOff => ChartColor.PumpModeEaseOff,
                _ => ChartColor.Override,
            }
            : ChartColor.Override;

    public static ChartColor FillFromBasalOrigin(BasalDeliveryOrigin origin) =>
        origin switch
        {
            BasalDeliveryOrigin.Algorithm => ChartColor.InsulinTempBasal,
            BasalDeliveryOrigin.Manual => ChartColor.InsulinTempBasal,
            BasalDeliveryOrigin.ExtendedBolus => ChartColor.InsulinExtendedBolus,
            BasalDeliveryOrigin.Suspended => ChartColor.PumpModeSuspended,
            BasalDeliveryOrigin.Inferred => ChartColor.InsulinBasal,
            BasalDeliveryOrigin.Unknown => ChartColor.InsulinBasalUnknown,
            _ => ChartColor.InsulinBasal,
        };

    public static ChartColor StrokeFromBasalOrigin(BasalDeliveryOrigin origin) =>
        origin switch
        {
            BasalDeliveryOrigin.Algorithm => ChartColor.InsulinBolus,
            BasalDeliveryOrigin.Manual => ChartColor.InsulinBolus,
            BasalDeliveryOrigin.ExtendedBolus => ChartColor.InsulinExtendedBolus,
            BasalDeliveryOrigin.Suspended => ChartColor.PumpModeSuspended,
            BasalDeliveryOrigin.Inferred => ChartColor.InsulinBasal,
            BasalDeliveryOrigin.Unknown => ChartColor.InsulinBasalUnknown,
            _ => ChartColor.InsulinBasal,
        };
}
