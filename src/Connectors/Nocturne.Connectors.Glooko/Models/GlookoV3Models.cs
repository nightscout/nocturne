using Nocturne.Connectors.Core.Utilities;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.Connectors.Glooko.Models;

/// <summary>
///     Response from /api/v3/graph/data endpoint
/// </summary>
public class GlookoV3GraphResponse
{
    [JsonPropertyName("series")] public GlookoV3Series? Series { get; set; }
}

/// <summary>
///     All series returned by the v3 graph/data endpoint
/// </summary>
public class GlookoV3Series
{
    // CGM readings (pre-categorized by threshold)
    [JsonPropertyName("cgmHigh")] public GlookoV3GlucoseDataPoint[]? CgmHigh { get; set; }

    [JsonPropertyName("cgmNormal")] public GlookoV3GlucoseDataPoint[]? CgmNormal { get; set; }

    [JsonPropertyName("cgmLow")] public GlookoV3GlucoseDataPoint[]? CgmLow { get; set; }

    // CGM Calibrations
    [JsonPropertyName("cgmCalibrationHigh")]
    public GlookoV3GlucoseDataPoint[]? CgmCalibrationHigh { get; set; }

    [JsonPropertyName("cgmCalibrationNormal")]
    public GlookoV3GlucoseDataPoint[]? CgmCalibrationNormal { get; set; }

    [JsonPropertyName("cgmCalibrationLow")]
    public GlookoV3GlucoseDataPoint[]? CgmCalibrationLow { get; set; }

    // BGM readings
    [JsonPropertyName("bgHigh")] public GlookoV3GlucoseDataPoint[]? BgHigh { get; set; }

    [JsonPropertyName("bgNormal")] public GlookoV3GlucoseDataPoint[]? BgNormal { get; set; }

    [JsonPropertyName("bgLow")] public GlookoV3GlucoseDataPoint[]? BgLow { get; set; }

    [JsonPropertyName("bgAbove400")] public GlookoV3GlucoseDataPoint[]? BgAbove400 { get; set; }

    // Boluses
    [JsonPropertyName("automaticBolus")] public GlookoV3BolusDataPoint[]? AutomaticBolus { get; set; }

    [JsonPropertyName("deliveredBolus")] public GlookoV3BolusDataPoint[]? DeliveredBolus { get; set; }

    [JsonPropertyName("injectionBolus")] public GlookoV3BolusDataPoint[]? InjectionBolus { get; set; }

    [JsonPropertyName("extendedBolusStep")]
    public GlookoV3BolusDataPoint[]? ExtendedBolusStep { get; set; }

    // Insulin by type
    [JsonPropertyName("gkInsulinBasal")] public GlookoV3InsulinDataPoint[]? GkInsulinBasal { get; set; }

    [JsonPropertyName("gkInsulinBolus")] public GlookoV3InsulinDataPoint[]? GkInsulinBolus { get; set; }

    [JsonPropertyName("gkInsulinOther")] public GlookoV3InsulinDataPoint[]? GkInsulinOther { get; set; }

    [JsonPropertyName("gkInsulinPremixed")]
    public GlookoV3InsulinDataPoint[]? GkInsulinPremixed { get; set; }

    // Basals
    [JsonPropertyName("scheduledBasal")] public GlookoV3BasalDataPoint[]? ScheduledBasal { get; set; }

    [JsonPropertyName("temporaryBasal")] public GlookoV3BasalDataPoint[]? TemporaryBasal { get; set; }

    [JsonPropertyName("suspendBasal")] public GlookoV3BasalDataPoint[]? SuspendBasal { get; set; }

    // Carbs
    [JsonPropertyName("carbAll")] public GlookoV3CarbDataPoint[]? CarbAll { get; set; }

    // Alarms and Alerts
    [JsonPropertyName("pumpAlarm")] public GlookoV3AlarmDataPoint[]? PumpAlarm { get; set; }

    // Profile Changes
    [JsonPropertyName("profileChange")] public GlookoV3ProfileChangeDataPoint[]? ProfileChange { get; set; }

    // Consumable Changes
    [JsonPropertyName("reservoirChange")] public GlookoV3ConsumableDataPoint[]? ReservoirChange { get; set; }

    [JsonPropertyName("setSiteChange")] public GlookoV3ConsumableDataPoint[]? SetSiteChange { get; set; }

    /// <summary>
    ///     CGM sensor changes. Glooko only carries these for uploaders that report sensor lifecycle;
    ///     a CamAPS FX / Libre 3 account returns the series empty rather than omitting it.
    /// </summary>
    [JsonPropertyName("cgmSensorChange")] public GlookoV3ConsumableDataPoint[]? CgmSensorChange { get; set; }

    // LGS/PLGS events (Low Glucose Suspend / Predictive LGS)
    [JsonPropertyName("lgsPlgs")] public GlookoV3LgsPlgsDataPoint[]? LgsPlgs { get; set; }

    // Target ranges
    [JsonPropertyName("bgTargets")] public GlookoV3TargetDataPoint[]? BgTargets { get; set; }

    // Pump mode series — CamAPS FX
    [JsonPropertyName("pumpCamapsAutomaticMode")] public GlookoV3PumpModeDataPoint[]? PumpCamapsAutomaticMode { get; set; }
    [JsonPropertyName("pumpCamapsManualMode")] public GlookoV3PumpModeDataPoint[]? PumpCamapsManualMode { get; set; }
    [JsonPropertyName("pumpCamapsBoostMode")] public GlookoV3PumpModeDataPoint[]? PumpCamapsBoostMode { get; set; }
    [JsonPropertyName("pumpCamapsEaseOffMode")] public GlookoV3PumpModeDataPoint[]? PumpCamapsEaseOffMode { get; set; }
    [JsonPropertyName("pumpCamapsLibertyMode")] public GlookoV3PumpModeDataPoint[]? PumpCamapsLibertyMode { get; set; }
    [JsonPropertyName("pumpCamapsPumpDeliverySuspendedMode")] public GlookoV3PumpModeDataPoint[]? PumpCamapsPumpDeliverySuspendedMode { get; set; }
    [JsonPropertyName("pumpCamapsNoPumpConnectivityMode")] public GlookoV3PumpModeDataPoint[]? PumpCamapsNoPumpConnectivityMode { get; set; }
    [JsonPropertyName("pumpCamapsBluetoothTurnedOffMode")] public GlookoV3PumpModeDataPoint[]? PumpCamapsBluetoothTurnedOffMode { get; set; }

    // Pump mode series — Control-IQ
    [JsonPropertyName("pumpControliqAutomaticMode")] public GlookoV3PumpModeDataPoint[]? PumpControliqAutomaticMode { get; set; }
    [JsonPropertyName("pumpControliqManualMode")] public GlookoV3PumpModeDataPoint[]? PumpControliqManualMode { get; set; }
    [JsonPropertyName("pumpControliqSleepMode")] public GlookoV3PumpModeDataPoint[]? PumpControliqSleepMode { get; set; }
    [JsonPropertyName("pumpControliqExerciseMode")] public GlookoV3PumpModeDataPoint[]? PumpControliqExerciseMode { get; set; }

    // Pump mode series — Omnipod 5
    [JsonPropertyName("pumpOp5AutomaticMode")] public GlookoV3PumpModeDataPoint[]? PumpOp5AutomaticMode { get; set; }
    [JsonPropertyName("pumpOp5ManualMode")] public GlookoV3PumpModeDataPoint[]? PumpOp5ManualMode { get; set; }
    [JsonPropertyName("pumpOp5LimitedMode")] public GlookoV3PumpModeDataPoint[]? PumpOp5LimitedMode { get; set; }
    [JsonPropertyName("pumpOp5HypoprotectMode")] public GlookoV3PumpModeDataPoint[]? PumpOp5HypoprotectMode { get; set; }

    // Pump mode series — Basal-iQ
    [JsonPropertyName("pumpBasaliqAutomaticMode")] public GlookoV3PumpModeDataPoint[]? PumpBasaliqAutomaticMode { get; set; }
    [JsonPropertyName("pumpBasaliqManualMode")] public GlookoV3PumpModeDataPoint[]? PumpBasaliqManualMode { get; set; }

    // Pump mode series — Generic
    [JsonPropertyName("pumpGenericAutomaticMode")] public GlookoV3PumpModeDataPoint[]? PumpGenericAutomaticMode { get; set; }
    [JsonPropertyName("pumpGenericManualMode")] public GlookoV3PumpModeDataPoint[]? PumpGenericManualMode { get; set; }
}

/// <summary>
///     Base data point with common fields for all v3 series
/// </summary>
public abstract class GlookoV3DataPointBase
{
    /// <summary>
    ///     Unix timestamp in seconds
    /// </summary>
    [JsonPropertyName("x")]
    public long X { get; set; }

    /// <summary>
    ///     ISO 8601 timestamp
    /// </summary>
    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = string.Empty;
}

/// <summary>What the points of the graph that run for a time share.</summary>
public interface IGlookoV3Span
{
    long X { get; }

    int? Duration { get; }

    bool Interpolated => false;
}

/// <summary>
///     Glucose reading data point (CGM or BGM)
/// </summary>
public class GlookoV3GlucoseDataPoint : GlookoV3DataPointBase
{
    /// <summary>
    ///     Glucose value in user's preferred units (check meterUnits in user profile)
    /// </summary>
    [JsonPropertyName("y")]
    public double Y { get; set; }

    /// <summary>
    ///     Meal tag association
    /// </summary>
    [JsonPropertyName("mealTag")]
    public string? MealTag { get; set; }

    /// <summary>
    ///     Internal Glooko value (mg/dL × 100)
    /// </summary>
    [JsonPropertyName("value")]
    public long Value { get; set; }

    /// <summary>
    ///     Whether this value was interpolated/calculated
    /// </summary>
    [JsonPropertyName("calculated")]
    public bool Calculated { get; set; }

    /// <summary>
    ///     Glooko internal record ID (MongoDB ObjectId)
    /// </summary>
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    /// <summary>
    ///     Reading type (e.g., "meter" for BGM)
    /// </summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }
}

/// <summary>
///     Bolus data point
/// </summary>
public class GlookoV3BolusDataPoint : GlookoV3DataPointBase
{
    /// <summary>
    ///     The value Glooko draws for the bolus. No captured answer shows if it is the delivered amount.
    /// </summary>
    [JsonPropertyName("y")]
    public double? Y { get; set; }

    /// <summary>
    ///     Bolus type label
    /// </summary>
    [JsonPropertyName("label")]
    public string? Label { get; set; }

    /// <summary>
    ///     Additional bolus data
    /// </summary>
    [JsonPropertyName("data")]
    public GlookoV3BolusData? Data { get; set; }
}

/// <summary>
///     Additional bolus data
/// </summary>
public class GlookoV3BolusData
{
    [JsonPropertyName("programmedUnits")] public double? ProgrammedUnits { get; set; }

    [JsonPropertyName("deliveredUnits")] public double? DeliveredUnits { get; set; }

    [JsonPropertyName("carbsInput")] public double? CarbsInput { get; set; }

    [JsonPropertyName("bgInput")] public double? BgInput { get; set; }

    [JsonPropertyName("correctionUnits")] public double? CorrectionUnits { get; set; }

    [JsonPropertyName("foodUnits")] public double? FoodUnits { get; set; }
}

/// <summary>
///     Insulin data point (by type)
/// </summary>
public class GlookoV3InsulinDataPoint : GlookoV3DataPointBase
{
    /// <summary>
    ///     Insulin units (graph Y-axis value)
    /// </summary>
    [JsonPropertyName("y")]
    public double? Y { get; set; }

    /// <summary>
    ///     Insulin units (explicit value field, same as Y)
    /// </summary>
    [JsonPropertyName("value")]
    public double? Value { get; set; }

    /// <summary>
    ///     Insulin name (e.g., "Admelog®", "Tresiba®U100")
    /// </summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>
    ///     Label (alternative name field used in some responses)
    /// </summary>
    [JsonPropertyName("label")]
    public string? Label { get; set; }

    /// <summary>
    ///     Unit of measurement (e.g., "units")
    /// </summary>
    [JsonPropertyName("units")]
    public string? Units { get; set; }

    /// <summary>
    ///     Whether the insulin was actually delivered (false for pen/injection records)
    /// </summary>
    [JsonPropertyName("delivered")]
    public bool? Delivered { get; set; }

    /// <summary>
    ///     Gets the insulin dose, preferring Value, then Y. Null when Glooko sent neither.
    /// </summary>
    public double? ActualUnits => Value ?? Y;

    /// <summary>
    ///     Gets the insulin name, preferring Name, then Label.
    /// </summary>
    public string? InsulinName => Name ?? Label;
}

/// <summary>
///     Basal data point
/// </summary>
public class GlookoV3BasalDataPoint : GlookoV3DataPointBase, IGlookoV3Span
{
    /// <summary>
    ///     Basal rate (U/hr)
    /// </summary>
    [JsonPropertyName("y")]
    [JsonConverter(typeof(UnreadableAsNaNConverter))]
    public double? Y { get; set => (field, RateIsUnread) = (ReportedBasalRate.Known(value), value is not null && ReportedBasalRate.Known(value) is null); }

    /// <summary>Whether Glooko sent a rate that cannot be read, and not none.</summary>
    [JsonIgnore]
    public bool RateIsUnread { get; private set; }

    /// <summary>
    ///     Duration in seconds
    /// </summary>
    [JsonPropertyName("duration")]
    public int? Duration { get; set; }

    [JsonPropertyName("label")] public string? Label { get; set; }

    /// <summary>
    ///     Whether this is an interpolated graph point (not a real event)
    /// </summary>
    [JsonPropertyName("interpolated")]
    public bool Interpolated { get; set; }
}

/// <summary>
///     Carb data point
/// </summary>
public class GlookoV3CarbDataPoint : GlookoV3DataPointBase
{
    /// <summary>
    ///     Y value for graphing (normalized to 50, do NOT use for actual carbs)
    /// </summary>
    [JsonPropertyName("y")]
    public double? Y { get; set; }

    /// <summary>
    ///     Original carb value in grams (use this for actual carbs)
    /// </summary>
    [JsonPropertyName("yOrig")]
    public double? YOrig { get; set; }

    /// <summary>
    ///     Alternative carb value field (use as fallback if yOrig is null)
    /// </summary>
    [JsonPropertyName("carbs")]
    public double? Carbs { get; set; }

    /// <summary>
    ///     Gets the actual carb value, preferring yOrig, then carbs
    /// </summary>
    public double? ActualCarbs => YOrig ?? Carbs;

    [JsonPropertyName("mealTag")] public string? MealTag { get; set; }

    /// <summary>
    ///     Name/source of the carb entry
    /// </summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }
}

/// <summary>
///     Pump alarm data point
/// </summary>
public class GlookoV3AlarmDataPoint : GlookoV3DataPointBase
{
    /// <summary>
    ///     Human-readable alarm name Glooko actually populates on the v3 <c>pumpAlarm</c> series
    ///     (e.g. "Occlusion", "Low Battery"). This is the field that carries the alarm identity —
    ///     <see cref="AlarmType"/> and <see cref="Data"/> are absent on the graph payload.
    /// </summary>
    [JsonPropertyName("name")] public string? Name { get; set; }

    /// <summary>
    ///     Severity Glooko reports alongside the alarm ("hazard"/"warning"/"info"). Drives the
    ///     <see cref="Nocturne.Core.Models.SystemEventType"/> directly rather than through a
    ///     keyword heuristic.
    /// </summary>
    [JsonPropertyName("alarmSeverity")] public string? AlarmSeverity { get; set; }

    [JsonPropertyName("label")] public string? Label { get; set; }

    [JsonPropertyName("alarmType")] public string? AlarmType { get; set; }

    [JsonPropertyName("data")] public GlookoV3AlarmData? Data { get; set; }
}

/// <summary>
///     Additional alarm data
/// </summary>
public class GlookoV3AlarmData
{
    [JsonPropertyName("alarmCode")] public string? AlarmCode { get; set; }

    [JsonPropertyName("alarmDescription")] public string? AlarmDescription { get; set; }
}

/// <summary>
///     Profile change data point
/// </summary>
public class GlookoV3ProfileChangeDataPoint : GlookoV3DataPointBase
{
    [JsonPropertyName("label")] public string? Label { get; set; }

    [JsonPropertyName("profileName")] public string? ProfileName { get; set; }
}

/// <summary>
///     Consumable change data point (reservoir, infusion set)
/// </summary>
public class GlookoV3ConsumableDataPoint : GlookoV3DataPointBase
{
    [JsonPropertyName("label")] public string? Label { get; set; }

    [JsonPropertyName("data")] public GlookoV3ConsumableData? Data { get; set; }
}

/// <summary>
///     Additional consumable data
/// </summary>
public class GlookoV3ConsumableData
{
    [JsonPropertyName("primeUnits")] public double? PrimeUnits { get; set; }

    [JsonPropertyName("fillUnits")] public double? FillUnits { get; set; }
}

/// <summary>
///     LGS/PLGS event data point
/// </summary>
public class GlookoV3LgsPlgsDataPoint : GlookoV3DataPointBase, IGlookoV3Span
{
    [JsonPropertyName("label")] public string? Label { get; set; }

    [JsonPropertyName("eventType")] public string? EventType { get; set; }

    [JsonPropertyName("duration")] public int? Duration { get; set; }
}

/// <summary>
///     Target range data point
/// </summary>
public class GlookoV3TargetDataPoint : GlookoV3DataPointBase
{
    [JsonPropertyName("low")] public double? Low { get; set; }

    [JsonPropertyName("high")] public double? High { get; set; }
}

/// <summary>
///     Pump mode data point (CamAPS, Control-IQ, Op5, Basal-iQ, generic)
/// </summary>
public class GlookoV3PumpModeDataPoint : GlookoV3DataPointBase, IGlookoV3Span
{
    /// <summary>
    ///     Mode type string (e.g., "automatic", "ease_off", "boost", "no_pump_connectivity")
    /// </summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    /// <summary>
    ///     Duration in seconds
    /// </summary>
    [JsonPropertyName("duration")]
    public int? Duration { get; set; }

    /// <summary>
    ///     ISO 8601 end timestamp
    /// </summary>
    [JsonPropertyName("endTimestamp")]
    public string? EndTimestamp { get; set; }

    /// <summary>
    ///     Whether this is an interpolated graph point (not a real event)
    /// </summary>
    [JsonPropertyName("interpolated")]
    public bool Interpolated { get; set; }
}