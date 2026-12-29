using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Alerts.Conditions;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Snapshot of current sensor state provided to condition evaluators.
/// All glucose values are in mg/dL; rate is mg/dL per minute.
/// </summary>
public record SensorContext
{
    /// <summary>
    /// Most recent glucose value in mg/dL, or null if no reading is available.
    /// </summary>
    [ReplayFact("latest_glucose", Scope.GlucoseRead, decimals: 0)]
    public required decimal? LatestValue { get; init; }

    /// <summary>
    /// The side of the sensor's range the most recent reading was past, so <see cref="LatestValue"/> is a stand-in.
    /// The value conditions still compare the stand-in, so a low or high rule fires on it.
    /// </summary>
    public SensorRangeSide? LatestOutsideSensorRange { get; init; }

    /// <summary>
    /// Whether <see cref="LatestValue"/> stands in for LOW. Null without a value, so a replay fact keeps its last state
    /// as that of the value does.
    /// </summary>
    [ReplayFact("latest_glucose_is_below_sensor_range", Scope.GlucoseRead, decimals: 0)]
    public bool? LatestIsBelowSensorRange => LatestIsPast(SensorRangeSide.Below);

    /// <summary><see cref="LatestIsBelowSensorRange"/> for HIGH.</summary>
    [ReplayFact("latest_glucose_is_above_sensor_range", Scope.GlucoseRead, decimals: 0)]
    public bool? LatestIsAboveSensorRange => LatestIsPast(SensorRangeSide.Above);

    private bool? LatestIsPast(SensorRangeSide side) => LatestValue is null ? null : LatestOutsideSensorRange == side;

    /// <summary>
    /// Timestamp of the most recent glucose reading.
    /// </summary>
    public required DateTime? LatestTimestamp { get; init; }

    /// <summary>
    /// When the host stored the most recent reading. Its glucose facts' age runs from here
    /// (docs/alerts/engine-semantics.md §3); null runs it from <see cref="LatestTimestamp"/>.
    /// </summary>
    public DateTime? LatestReceivedAt { get; init; }

    /// <summary>
    /// Rate of glucose change in mg/dL per minute. Positive = rising, negative = falling.
    /// </summary>
    [ReplayFact("trend_rate", Scope.GlucoseRead, decimals: 2)]
    public required decimal? TrendRate { get; init; }

    /// <summary>
    /// Timestamp of the last reading received from the CGM, used for signal loss detection.
    /// </summary>
    [ReplayFact("staleness_minutes", Scope.GlucoseRead, decimals: 0, conversion: ReplayFactConversion.MinutesSinceNow)]
    public required DateTime? LastReadingAt { get; init; }

    /// <summary>
    /// Coarse trend bucket of <see cref="TrendRate"/>, or of the reading's arrow when no rate is
    /// known. Used by the trend condition.
    /// </summary>
    public TrendBucket? TrendBucket { get; init; }

    /// <summary>
    /// Insulin on board in units, when available from the loop/pump integration.
    /// </summary>
    [ReplayFact("iob", Scope.TreatmentsRead, decimals: 2)]
    public decimal? IobUnits { get; init; }

    /// <summary>
    /// Carbohydrates on board in grams, when available from the loop integration.
    /// </summary>
    [ReplayFact("cob", Scope.TreatmentsRead, decimals: 1)]
    public decimal? CobGrams { get; init; }

    /// <summary>
    /// Pump reservoir level in units, when available.
    /// </summary>
    [ReplayFact("reservoir", Scope.DevicesRead, decimals: 1)]
    public decimal? ReservoirUnits { get; init; }

    /// <summary>
    /// True when <see cref="ReservoirUnits"/> is a lower bound rather than an exact reading
    /// (e.g. an Omnipod reports "50+" while the reservoir holds at least 50 units).
    /// Replay emits this fact as 0/1.
    /// </summary>
    [ReplayFact("reservoir_is_lower_bound", Scope.DevicesRead, decimals: 0)]
    public bool ReservoirIsLowerBound { get; init; }

    /// <summary>
    /// True when <see cref="ReservoirUnits"/> is an upper bound: time with no basal schedule
    /// depleted nothing, so the reservoir holds at most this much.
    /// Replay emits this fact as 0/1.
    /// </summary>
    [ReplayFact("reservoir_is_upper_bound", Scope.DevicesRead, decimals: 0)]
    public bool ReservoirIsUpperBound { get; init; }

    /// <summary>
    /// With <see cref="ReservoirIsUpperBound"/>, the least the reservoir can hold: the estimate less the most basal the
    /// uncounted time could have run. Null when no basal rate is known, and the reservoir may hold any amount down to zero.
    /// </summary>
    [ReplayFact("reservoir_floor", Scope.DevicesRead, decimals: 1)]
    public decimal? ReservoirFloor { get; init; }

    /// <summary>
    /// Timestamp of the most recent infusion site change. Used by the site-age condition.
    /// </summary>
    [ReplayFact("site_age_hours", Scope.DevicesRead, decimals: 1, conversion: ReplayFactConversion.HoursSinceNow)]
    public DateTime? LastSiteChangeAt { get; init; }

    /// <summary>
    /// Timestamp of the most recent CGM sensor start. Used by the sensor-age condition.
    /// </summary>
    [ReplayFact("sensor_age_days", Scope.DevicesRead, decimals: 2, conversion: ReplayFactConversion.DaysSinceNow)]
    public DateTime? LastSensorStartAt { get; init; }

    /// <summary>
    /// The <see cref="ForecastCurve.Default"/> forecast series: whatever series the prediction
    /// source has always returned as its main curve.
    /// </summary>
    public IReadOnlyList<PredictedGlucosePoint> Predictions { get; init; } = Array.Empty<PredictedGlucosePoint>();

    /// <summary>
    /// The named forecast curves other than <see cref="ForecastCurve.Default"/>, each as the
    /// source returned it; a curve the source has none of is absent.
    /// </summary>
    public IReadOnlyDictionary<ForecastCurve, IReadOnlyList<PredictedGlucosePoint>> PredictionCurves { get; init; }
        = new Dictionary<ForecastCurve, IReadOnlyList<PredictedGlucosePoint>>();

    /// <summary>
    /// The loop's newest determination, or null with none. Read by the <c>eventual_glucose</c> and
    /// <c>carbs_required</c> conditions.
    /// </summary>
    public ApsDetermination? ApsDetermination { get; init; }

    /// <summary>
    /// The recent readings the <c>glucose_change</c>, <c>glucose_count</c> and <c>glucose_extreme</c>
    /// conditions read, oldest first (docs/alerts/engine-semantics.md §4, recent readings). Empty
    /// unless a rule reads them.
    /// </summary>
    public IReadOnlyList<GlucoseSeriesPoint> GlucoseSeries { get; init; } = [];

    /// <summary>
    /// Live state of other alerts for this tenant, keyed by alert (rule) id. Used by the alert-state condition.
    /// </summary>
    public IReadOnlyDictionary<Guid, ActiveAlertSnapshot> ActiveAlerts { get; init; } =
        new Dictionary<Guid, ActiveAlertSnapshot>();

    /// <summary>As <see cref="ActiveOverrideUnknown"/>, for every alert not in <see cref="ActiveAlerts"/>.</summary>
    public bool ActiveAlertsUnknown { get; init; }

    /// <summary>
    /// The rules an alert-state condition of the evaluated rules names that do not exist. It is not sent to
    /// the engine, which reads each as not firing: the host does not use an auto-resolve or smart-snooze
    /// tree that names one (docs/alerts/engine-semantics.md §1.4).
    /// </summary>
    public IReadOnlySet<Guid> DeletedAlertRules { get; init; } = new HashSet<Guid>();

    /// <summary>Whether <see cref="DeletedAlertRules"/> could not be read, and so holds every rule named.</summary>
    public bool DeletedAlertRulesUnread { get; init; }

    // ----- Looping facts -----

    /// <summary>Timestamp of the latest APS cycle (suggested or enacted), or null when none observed.</summary>
    [ReplayFact("loop_stale_minutes", Scope.DevicesRead, decimals: 0, conversion: ReplayFactConversion.MinutesSinceNow)]
    public DateTime? LastApsCycleAt { get; init; }

    /// <summary>Timestamp of the latest enacted APS cycle, or null when none observed.</summary>
    [ReplayFact("loop_enaction_stale_minutes", Scope.DevicesRead, decimals: 0, conversion: ReplayFactConversion.MinutesSinceNow)]
    public DateTime? LastApsEnactedAt { get; init; }

    /// <summary>Latest pump battery level in percent, when available.</summary>
    [ReplayFact("pump_battery_percent", Scope.DevicesRead, decimals: 0)]
    public decimal? PumpBatteryPercent { get; init; }

    /// <summary>Currently active temp basal projection, or null when no temp is active.</summary>
    public TempBasalSnapshot? ActiveTempBasal { get; init; }

    /// <summary>
    /// With no <see cref="ActiveTempBasal"/>, whether that is because what runs is not known, rather than because
    /// no temp basal runs. The engine reads the first as unknown and the second as an answer.
    /// </summary>
    public bool ActiveTempBasalUnknown { get; init; }

    /// <summary>
    /// Currently-active temp basal rate in U/hr, projected from <see cref="ActiveTempBasal"/>.
    /// Lives as a separate property purely so it can carry a <see cref="ReplayFactAttribute"/>;
    /// evaluators read <see cref="ActiveTempBasal"/> directly.
    /// </summary>
    [ReplayFact("temp_basal_rate", Scope.TreatmentsRead, decimals: 2)]
    public decimal? TempBasalRate => ActiveTempBasal?.Rate;

    /// <summary>
    /// The lowest of the newest battery level (percent) of each uploader (phone) that reported one within
    /// <see cref="Battery.UploaderBatterySelection.RecentWindowMinutes"/>, null when none did.
    /// </summary>
    [ReplayFact("uploader_battery_percent", Scope.DevicesRead, decimals: 0)]
    public decimal? UploaderBatteryPercent { get; init; }

    /// <summary>
    /// The CGM transmitter's latest reported battery readings (<see cref="V4.TransmitterStatus"/>), each
    /// null until an uploader reports it.
    /// </summary>
    [ReplayFact("transmitter_voltage_a", Scope.DevicesRead, decimals: 0)]
    public decimal? TransmitterVoltageA { get; init; }

    /// <inheritdoc cref="TransmitterVoltageA"/>
    [ReplayFact("transmitter_voltage_b", Scope.DevicesRead, decimals: 0)]
    public decimal? TransmitterVoltageB { get; init; }

    /// <inheritdoc cref="TransmitterVoltageA"/>
    [ReplayFact("transmitter_resistance", Scope.DevicesRead, decimals: 0)]
    public decimal? TransmitterResistance { get; init; }

    /// <inheritdoc cref="TransmitterVoltageA"/>
    [ReplayFact("transmitter_days", Scope.DevicesRead, decimals: 0)]
    public decimal? TransmitterDays { get; init; }

    /// <summary>Currently active override projection, or null when no override is active.</summary>
    public OverrideSnapshot? ActiveOverride { get; init; }

    /// <summary>
    /// With no <see cref="ActiveOverride"/>, whether that is because the read failed, rather than because
    /// none runs. The engine reads the first as unknown and the second as an answer
    /// (docs/alerts/engine-semantics.md §4, unread facts).
    /// </summary>
    public bool ActiveOverrideUnknown { get; init; }

    /// <summary>
    /// Currently active pump-suspension projection, or null when not suspended OR when the
    /// latest pump snapshot is itself stale (preventing latched suspension on offline uploaders).
    /// </summary>
    public PumpSuspensionSnapshot? ActivePumpSuspension { get; init; }

    /// <summary>As <see cref="ActiveOverrideUnknown"/>, for <see cref="ActivePumpSuspension"/>.</summary>
    public bool ActivePumpSuspensionUnknown { get; init; }

    /// <summary>Latest non-null APS sensitivity ratio (autosens), when available.</summary>
    [ReplayFact("sensitivity_ratio", Scope.DevicesRead, decimals: 2)]
    public decimal? SensitivityRatio { get; init; }

    /// <summary>
    /// Currently active Do Not Disturb projection, or null when DND is off. Drives the
    /// <c>do_not_disturb</c> condition leaf and the tenant-wide notion of DND. Re-sourced by
    /// the enricher from the active <c>scope=all</c> DND window and scheduled DND (ADR 0004 D5):
    /// <c>lows</c>/<c>highs</c> windows feed <see cref="ActiveDndScopes"/> only and never trip
    /// this. Non-null exactly when <see cref="ActiveDndScopes"/> contains <see cref="DndScope.All"/>,
    /// unless <see cref="ActiveDoNotDisturbUnknown"/>.
    /// </summary>
    public DoNotDisturbSnapshot? ActiveDoNotDisturb { get; init; }

    /// <summary>
    /// As <see cref="ActiveOverrideUnknown"/>, for <see cref="ActiveDoNotDisturb"/>: the schedule was read in
    /// a guessed time zone. It concerns the condition leaf only; <see cref="ActiveDndScopes"/> still gates
    /// delivery by the guess.
    /// </summary>
    public bool ActiveDoNotDisturbUnknown { get; init; }

    /// <summary>
    /// The set of DND scopes active as of this context's evaluation instant (resolved on read
    /// from the tenant's <c>dnd_windows</c> plus scheduled DND), for scoped Do Not Disturb
    /// suppression (ADR 0004 D5). The shared <c>DndSuppressionGate</c> silences a rule when one
    /// of these scopes covers the rule's <see cref="AlertRuleSnapshot.ScopeClass"/>. Empty when
    /// no DND is active. Assembled live (<c>IsActiveAt(now)</c>) or, in replay, receipt-gated
    /// (<c>WasActiveAt(T)</c>).
    /// </summary>
    public IReadOnlySet<DndScope> ActiveDndScopes { get; init; } = new HashSet<DndScope>();

    // ----- Cold-start null-suppression flags -----
    // These exist for facts where "no data yet" must be distinguished from "data is just
    // very old" — i.e. where a missing/old timestamp would otherwise satisfy a `>=`
    // operator (LoopStale > 15min on a brand-new tenant). Facts whose projection is
    // naturally null when absent (ActiveOverride, ActiveTempBasal) need no such flag.
    // False ⇒ the underlying fact has never been observed for this tenant; the engine
    // returns false rather than treat null as "infinity stale" or similar.

    /// <summary>True when the tenant has at least one ApsSnapshot recorded.</summary>
    public bool HasEverApsCycled { get; init; }

    /// <summary>True when the tenant has at least one PumpSnapshot recorded.</summary>
    public bool HasEverPumpSnapshot { get; init; }

    /// <summary>True when <see cref="UploaderBatteryPercent"/> has a level; the engine reads no level without it.</summary>
    public bool HasEverUploaderSnapshot { get; init; }

    /// <summary>True when the tenant has at least one ApsSnapshot with a non-null sensitivity ratio.</summary>
    public bool HasEverApsSensitivity { get; init; }

    // ----- Phase 2 leaves -----

    /// <summary>
    /// Coarse glucose bucket of <see cref="LatestValue"/>, placed as docs/alerts/engine-semantics.md §4 says.
    /// Null when no glucose reading is available or the target range could not be read, where a
    /// <c>glucose_bucket</c> condition is unknown.
    /// </summary>
    public GlucoseBucket? GlucoseBucket { get; init; }

    /// <summary>
    /// The low end of the profile's target range in effect at the evaluation instant, in mg/dL. Null when the profile has no target range,
    /// where the bucket falls back to its defaults and this never does
    /// (docs/alerts/engine-semantics.md §4).
    /// </summary>
    public decimal? TargetLow { get; init; }

    /// <summary>The high end of the range <see cref="TargetLow"/> is the low end of.</summary>
    public decimal? TargetHigh { get; init; }

    /// <summary>
    /// The first instant at which the target range <see cref="GlucoseBucket"/>, <see cref="TargetLow"/>
    /// and <see cref="TargetHigh"/> are read from can be another with no write: a schedule boundary, or
    /// the end of a temporary profile switch. The range holds until then. Null when the range was not read.
    /// </summary>
    public DateTime? TargetRangeHoldsUntil { get; init; }

    /// <summary>Timestamp of the latest carb-bearing treatment, or null when none observed.</summary>
    [ReplayFact("time_since_last_carb_minutes", Scope.TreatmentsRead, decimals: 0, conversion: ReplayFactConversion.MinutesSinceNow)]
    public DateTime? LastCarbAt { get; init; }

    /// <summary>As <see cref="ActiveOverrideUnknown"/>, for <see cref="LastCarbAt"/>.</summary>
    public bool LastCarbUnknown { get; init; }

    /// <summary>Timestamp of the latest insulin-bearing treatment, or null when none observed.</summary>
    [ReplayFact("time_since_last_bolus_minutes", Scope.TreatmentsRead, decimals: 0, conversion: ReplayFactConversion.MinutesSinceNow)]
    public DateTime? LastBolusAt { get; init; }

    /// <summary>As <see cref="ActiveOverrideUnknown"/>, for <see cref="LastBolusAt"/>.</summary>
    public bool LastBolusUnknown { get; init; }

    /// <summary>Timestamp of the latest fluid intake with a volume, or null when none observed.</summary>
    [ReplayFact("time_since_last_fluid_minutes", Scope.FoodRead, decimals: 0, conversion: ReplayFactConversion.MinutesSinceNow)]
    public DateTime? LastFluidAt { get; init; }

    /// <summary>
    /// IANA timezone id for the tenant (e.g. <c>"Pacific/Auckland"</c>): the patient record's, else
    /// the active profile's. Null when neither names one, where the day-of-week evaluator falls
    /// back to UTC.
    /// </summary>
    public string? TenantTimeZoneId { get; init; }

    /// <summary>
    /// Every active pump-mode StateSpan. Spans of different modes overlap: a Suspended span runs
    /// on top of an Automatic or Manual one. Populated by the enricher when a rule reads
    /// <c>pump_state</c>; empty when no pump-mode span is active.
    /// </summary>
    public IReadOnlyList<PumpModeSnapshot> ActivePumpModes { get; init; } = [];

    /// <summary>As <see cref="ActiveOverrideUnknown"/>, for <see cref="ActivePumpModes"/>.</summary>
    public bool ActivePumpModesUnknown { get; init; }

    /// <summary>
    /// Active state-span snapshots keyed by <c>(Category, State)</c>. Populated by the
    /// enricher for every <c>(category, state)</c> pair referenced by the rules being
    /// evaluated. <c>State</c> may be null in the key meaning "any state of this category".
    /// </summary>
    public IReadOnlyDictionary<(StateSpanCategory Category, string? State), StateSpanSnapshot> ActiveStateSpans { get; init; }
        = new Dictionary<(StateSpanCategory, string?), StateSpanSnapshot>();

    /// <summary>
    /// The <c>(Category, State)</c> keys of <see cref="ActiveStateSpans"/> whose read failed. A null
    /// <c>State</c> covers every state of its category.
    /// </summary>
    public IReadOnlySet<(StateSpanCategory Category, string? State)> ActiveStateSpansUnknown { get; init; }
        = new HashSet<(StateSpanCategory, string?)>();

    /// <summary>
    /// The keys with no entry in <see cref="ActiveStateSpans"/> because an open span is past its
    /// <see cref="StateSpanLongestRun"/>, so it is not known whether it still runs. A leaf reads such a key as
    /// unknown. Unlike an entry of <see cref="ActiveStateSpansUnknown"/>, one covers its own key only, and
    /// deciding again would not answer it, so it is not among <see cref="HasUnreadFacts"/>.
    /// </summary>
    public IReadOnlySet<(StateSpanCategory Category, string? State)> OverrunStateSpans { get; init; }
        = new HashSet<(StateSpanCategory, string?)>();

    /// <summary>
    /// True when a sleep session (from the sleep_sessions tables) has
    /// <c>StartTime &lt;= now &lt;= EndTime</c> for the tenant. Populated by the enricher only
    /// when a rule references the <c>sleep_session_active</c> condition; false otherwise.
    /// </summary>
    public bool SleepSessionActive { get; init; }

    /// <summary>As <see cref="ActiveOverrideUnknown"/>, for <see cref="SleepSessionActive"/>.</summary>
    public bool SleepSessionUnknown { get; init; }

    /// <summary>
    /// Whether the read of a fact failed that the engine reads as unknown whenever it is absent, so that the
    /// fact needs no mark of its own (docs/alerts/engine-semantics.md §4 names the facts left out). It is not sent to the
    /// engine.
    /// </summary>
    public bool AbsentFactUnread { get; init; }

    /// <summary>
    /// Whether a fact could not be read, so a rule that reads it is decided without it and is worth deciding
    /// again. It is not sent to the engine.
    /// </summary>
    public bool HasUnreadFacts =>
        ActiveOverrideUnknown || ActivePumpSuspensionUnknown || ActiveDoNotDisturbUnknown
        || ActivePumpModesUnknown || ActiveStateSpansUnknown.Count > 0 || SleepSessionUnknown
        || ActiveAlertsUnknown || ActiveTrackersUnknown || LastCarbUnknown || LastBolusUnknown || AbsentFactUnread;

    /// <summary>
    /// The active tracker instance per tracker definition. Populated by the enricher for every
    /// definition referenced by a <c>tracker_age</c> leaf in the rules being evaluated. An
    /// absent key means no active instance, so the leaf evaluates false, unless
    /// <see cref="ActiveTrackersUnknown"/>.
    /// </summary>
    public IReadOnlyDictionary<Guid, ActiveTrackerReference> ActiveTrackers { get; init; }
        = new Dictionary<Guid, ActiveTrackerReference>();

    /// <summary>As <see cref="ActiveOverrideUnknown"/>, for every tracker not in <see cref="ActiveTrackers"/>.</summary>
    public bool ActiveTrackersUnknown { get; init; }

    /// <summary>
    /// The sensor's state, or null when nothing is known of it, which the glucose leaves read as
    /// they would without it. <see cref="Alerts.SensorState.NoValue"/> when the newest reading has
    /// no glucose value and no source reports a state other than ok.
    /// </summary>
    public SensorStateSnapshot? SensorState { get; init; }

    /// <summary>
    /// Where the newest reading came from, which a reported sensor state must match to describe it.
    /// The host reads it; it is not sent to the engine.
    /// </summary>
    public ReadingSource? LatestSource { get; init; }

    /// <summary>
    /// What a live pass saw of the stored pump-mode spans, or null when it read none. The host
    /// reports a clock anomaly from it; it is not sent to the engine.
    /// </summary>
    public SpansRead? PumpModesRead { get; init; }

    /// <summary>
    /// What a live pass saw of the overrides a device status wrote, or null when it read none. Only
    /// those date an override by a device's clock; any other is a plan. The host reports a clock
    /// anomaly from it; it is not sent to the engine.
    /// </summary>
    public SpansRead? OverridesRead { get; init; }
}

/// <summary>
/// The device and data source a reading was written under, and the registered device it is
/// attributed to, which with them names its stream (<see cref="V4.CanonicalGlucoseStream.StreamKey"/>).
/// <paramref name="ReadingId"/> is the reading itself, whose duplicate copies its recent readings
/// leave out.
/// </summary>
public sealed record ReadingSource(
    string? DataSource, string? Device, Guid? PatientDeviceId = null, Guid? ReadingId = null)
{
    /// <summary>Where <paramref name="reading"/> came from.</summary>
    public static ReadingSource Of(V4.SensorGlucose reading) =>
        new(reading.DataSource, reading.Device, reading.PatientDeviceId, reading.Id);
}

/// <summary>What a live pass saw of the stored spans of one context fact.</summary>
/// <param name="At">The instant the pass chose the spans to send at, which the host judges them against.</param>
/// <param name="NewestStart">
/// The latest start among the spans not ended before <paramref name="At"/>, open or closed, sent or not, or null
/// when there is none.
/// </param>
public sealed record SpansRead(DateTime At, DateTime? NewestStart);

/// <summary>A tracker definition's active instance, as the <c>tracker_age</c> leaf reads it.</summary>
/// <param name="ReferenceAt">Start time for a Duration tracker, scheduled time for an Event tracker.</param>
/// <param name="RecordedAt">
/// When the instance was recorded. A threshold that already held then does not fire for a Duration
/// instance (docs/alerts/engine-semantics.md §3). Null holds nothing back.
/// </param>
/// <param name="IsScheduled">An Event tracker's instance, which is never held back.</param>
public sealed record ActiveTrackerReference(DateTime ReferenceAt, DateTime? RecordedAt, bool IsScheduled = false);

/// <summary>
/// A single predicted glucose value.
/// </summary>
/// <param name="OffsetMinutes">Minutes from now; 0 is the current minute.</param>
/// <param name="Mgdl">Predicted glucose in mg/dL.</param>
public record PredictedGlucosePoint(int OffsetMinutes, decimal Mgdl);

/// <summary>A reading of <see cref="SensorContext.GlucoseSeries"/>.</summary>
/// <param name="At">When the reading was taken.</param>
/// <param name="Mgdl">Its glucose value in mg/dL.</param>
public sealed record GlucoseSeriesPoint(DateTime At, decimal Mgdl);

/// <summary>
/// Coarse trend bucket of the rate of change, or of the reading's arrow when no rate is known.
/// </summary>
public enum TrendBucket
{
    /// <summary>Trend cannot be determined (e.g. insufficient data).</summary>
    [EnumMember(Value = "unknown"), JsonStringEnumMemberName("unknown")] Unknown,
    /// <summary>Glucose rising rapidly.</summary>
    [EnumMember(Value = "rising_fast"), JsonStringEnumMemberName("rising_fast")] RisingFast,
    [EnumMember(Value = "rising"), JsonStringEnumMemberName("rising")] Rising,
    [EnumMember(Value = "flat"), JsonStringEnumMemberName("flat")] Flat,
    [EnumMember(Value = "falling"), JsonStringEnumMemberName("falling")] Falling,
    /// <summary>Glucose falling rapidly.</summary>
    [EnumMember(Value = "falling_fast"), JsonStringEnumMemberName("falling_fast")] FallingFast,
}

/// <summary>
/// Snapshot of another live alert's state, used for cross-alert evaluation.
/// </summary>
/// <param name="State">"firing" while the alert is open.</param>
/// <param name="TriggeredAt">When the referenced alert first fired.</param>
/// <param name="AcknowledgedAt">When the referenced alert was acknowledged, or null.</param>
/// <param name="UnacknowledgedSince">
/// When a long gap ended its last acknowledgement (docs/alerts/engine-semantics.md §6.5.8), or null.
/// </param>
/// <param name="DeliveredAt">
/// Since when somebody knows of it: it reached somebody outside the app
/// (<see cref="ChannelDestinations.ReachesOutsideApp"/>), or a person acknowledged it. Null while neither.
/// </param>
public record ActiveAlertSnapshot(
    string State, DateTime TriggeredAt, DateTime? AcknowledgedAt, DateTime? UnacknowledgedSince = null,
    DateTime? DeliveredAt = null);

// ----- Condition parameter records (deserialized from JSONB) -----

/// <summary>
/// Threshold-based alert condition: the latest glucose compared with its limit.
/// </summary>
/// <param name="Operator">Comparison operator: "&lt;", "&lt;=", "&gt;", "&gt;=", or "==".</param>
/// <param name="Value">Glucose threshold in mg/dL; exactly one of it and <paramref name="ValueFrom"/>.</param>
/// <param name="ClearMargin">How far past its limit the condition stays true while the rule's alert
/// is open, in the unit of its value; absent or 0 for none (docs/alerts/engine-semantics.md §3).</param>
/// <param name="ValueFrom">The fact whose value, plus its offset, is the limit (docs/alerts/engine-semantics.md
/// §3, a limit from a fact). Never <see cref="AlertLimitFact.LatestGlucose"/>, which would compare the
/// reading with itself.</param>
public record ThresholdCondition(
    string Operator,
    decimal? Value,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null,
    [property: JsonPropertyName("value_from")] AlertLimitReference? ValueFrom = null);

/// <summary>
/// Rate-of-change alert condition: the glucose trend rate compared with <paramref name="Value"/>.
/// </summary>
/// <param name="Operator">Comparison operator: "&lt;", "&lt;=", "&gt;", "&gt;=", or "==".</param>
/// <param name="Value">Rate in mg/dL per minute, signed: a fall is negative.</param>
/// <param name="ClearMargin">As <see cref="ThresholdCondition.ClearMargin"/>, in mg/dL per minute; at most
/// the size of <paramref name="Value"/>.</param>
public record RateOfChangeCondition(
    string Operator,
    decimal Value,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null);

/// <summary>
/// Signal loss alert condition. Triggers when no CGM reading is received for <paramref name="TimeoutMinutes"/>.
/// </summary>
/// <param name="TimeoutMinutes">Minutes without a reading before triggering.</param>
public record SignalLossCondition([property: JsonPropertyName("timeout_minutes")] int TimeoutMinutes);

/// <summary>
/// Composite alert condition combining multiple child conditions with a logical operator.
/// </summary>
/// <param name="Operator">Logical operator: "and" or "or".</param>
/// <param name="Conditions">Child condition nodes to evaluate.</param>
public record CompositeCondition(string Operator, List<ConditionNode> Conditions);

/// <summary>
/// Logical-NOT wrapper that inverts its child.
/// </summary>
/// <param name="Child">Child node whose evaluation is negated.</param>
public record NotCondition(ConditionNode Child);

/// <summary>
/// Wrapper that fires once <paramref name="Child"/> has held continuously for <paramref name="Minutes"/>.
/// </summary>
/// <param name="Minutes">Duration in minutes the child must remain true.</param>
/// <param name="Child">Inner condition whose continuous truth is timed.</param>
public record SustainedCondition(int Minutes, ConditionNode Child);

/// <summary>
/// Generalised signal-loss condition. Compares the time since the last reading against <paramref name="Minutes"/>.
/// </summary>
/// <param name="Operator">Comparison operator: "&lt;", "&lt;=", "&gt;", "&gt;=", or "==".</param>
/// <param name="Minutes">Whole minutes since the last reading to compare against.</param>
public record StalenessCondition(string Operator, int Minutes);

/// <summary>
/// Predicted glucose comparison within a forecast horizon, over the series at most one of
/// <paramref name="Curve"/>, <paramref name="MinOf"/> and <paramref name="MaxOf"/> selects; none reads
/// <see cref="ForecastCurve.Default"/> (docs/alerts/engine-semantics.md §3, forecast curves).
/// </summary>
/// <param name="Operator">Comparison operator: "&lt;", "&lt;=", "&gt;", "&gt;=", or "==".</param>
/// <param name="Value">Glucose value in mg/dL to compare against; exactly one of it and <paramref name="ValueFrom"/>.</param>
/// <param name="WithinMinutes">Forecast horizon in minutes.</param>
/// <param name="ClearMargin">As <see cref="ThresholdCondition.ClearMargin"/>, for every point.</param>
/// <param name="Curve">One named series.</param>
/// <param name="MinOf">The lowest of these series at each offset they all have.</param>
/// <param name="MaxOf">The highest of these series at each offset they all have.</param>
/// <param name="ValueFrom">As <see cref="ThresholdCondition.ValueFrom"/>; any of the facts.</param>
public record PredictedCondition(
    string Operator,
    decimal? Value,
    [property: JsonPropertyName("within_minutes")] int WithinMinutes,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null,
    [property: JsonPropertyName("curve")] ForecastCurve? Curve = null,
    [property: JsonPropertyName("min_of")] List<ForecastCurve>? MinOf = null,
    [property: JsonPropertyName("max_of")] List<ForecastCurve>? MaxOf = null,
    [property: JsonPropertyName("value_from")] AlertLimitReference? ValueFrom = null);

/// <summary>
/// The glucose the loop's newest determination expected at the end of its forecast, in mg/dL,
/// compared with <paramref name="Value"/>. Unknown with no determination, or one older than the
/// rule's glucose freshness bound.
/// </summary>
/// <param name="ClearMargin">As <see cref="ThresholdCondition.ClearMargin"/>.</param>
/// <param name="ValueFrom">As <see cref="PredictedCondition.ValueFrom"/>.</param>
public record EventualGlucoseCondition(
    string Operator,
    decimal? Value,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null,
    [property: JsonPropertyName("value_from")] AlertLimitReference? ValueFrom = null);

/// <summary>
/// The carbohydrate the loop's newest determination said it needed, in grams, compared with
/// <paramref name="Value"/>. Unknown as <see cref="EventualGlucoseCondition"/> is, and for a loop
/// that does not report it.
/// </summary>
/// <param name="ClearMargin">As <see cref="ThresholdCondition.ClearMargin"/>.</param>
public record CarbsRequiredCondition(
    string Operator,
    decimal Value,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null);

/// <summary>
/// The newest reading less the oldest reading in the window that ends at it, in mg/dL, signed
/// (docs/alerts/engine-semantics.md §3, windows): <c>&lt;= -30</c> over 15 minutes is a fall of at
/// least 30 in 15 minutes.
/// </summary>
/// <param name="Operator">Comparison operator: "&lt;", "&lt;=", "&gt;", "&gt;=", or "==".</param>
/// <param name="Value">The change in mg/dL to compare against; negative for a fall.</param>
/// <param name="WindowMinutes">How far back from the newest reading the window reaches, 5 to 180.</param>
/// <param name="ClearMargin">As <see cref="ThresholdCondition.ClearMargin"/>.</param>
public record GlucoseChangeCondition(
    string Operator,
    decimal Value,
    [property: JsonPropertyName("window_minutes")] int WindowMinutes,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null);

/// <summary>
/// The lowest or highest reading in the window that ends at the newest reading, in mg/dL
/// (docs/alerts/engine-semantics.md §3, windows).
/// </summary>
/// <param name="Of">Which end of the window's readings is compared.</param>
/// <param name="Operator">Comparison operator: "&lt;", "&lt;=", "&gt;", "&gt;=", or "==".</param>
/// <param name="Value">Glucose value in mg/dL to compare against.</param>
/// <param name="WindowMinutes">As <see cref="GlucoseChangeCondition.WindowMinutes"/>.</param>
/// <param name="ClearMargin">As <see cref="ThresholdCondition.ClearMargin"/>.</param>
public record GlucoseExtremeCondition(
    AlertWindowExtreme Of,
    string Operator,
    decimal Value,
    [property: JsonPropertyName("window_minutes")] int WindowMinutes,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null);

/// <summary>
/// How many readings in the window that ends at the newest reading meet <paramref name="Reading"/>,
/// compared with <paramref name="Count"/>, or what percent of them do, compared with
/// <paramref name="Percent"/>; exactly one of the two (docs/alerts/engine-semantics.md §3, windows).
/// It takes no clear margin: its tally is not a value in the unit of a reading.
/// </summary>
/// <param name="Reading">The comparison a reading meets, in mg/dL.</param>
/// <param name="WindowMinutes">As <see cref="GlucoseChangeCondition.WindowMinutes"/>.</param>
/// <param name="Count">The comparison of the number of readings that meet it, a whole number from 0.</param>
/// <param name="Percent">The comparison of the percent of readings that meet it, 0 to 100.</param>
public record GlucoseCountCondition(
    WindowComparison Reading,
    [property: JsonPropertyName("window_minutes")] int WindowMinutes,
    WindowComparison? Count = null,
    WindowComparison? Percent = null);

/// <summary>A comparison inside a <see cref="GlucoseCountCondition"/>.</summary>
/// <param name="Operator">Comparison operator: "&lt;", "&lt;=", "&gt;", "&gt;=", or "==".</param>
/// <param name="Value">The value compared against.</param>
public record WindowComparison(string Operator, decimal Value);

/// <summary>
/// Trend condition matching a coarse direction bucket.
/// </summary>
/// <param name="Bucket">One of "rising_fast", "rising", "flat", "falling", "falling_fast".</param>
public record TrendCondition(string Bucket);

/// <summary>
/// Time-of-day condition. True when the current local time falls within [<paramref name="From"/>, <paramref name="To"/>).
/// </summary>
/// <param name="From">Window start as "HH:mm".</param>
/// <param name="To">Window end as "HH:mm".</param>
/// <param name="Timezone">IANA timezone id (e.g. "Europe/London"). Null means UTC.</param>
public record TimeOfDayCondition(string From, string To, string? Timezone);

/// <summary>
/// Insulin-on-board comparison.
/// </summary>
/// <param name="Operator">Comparison operator: "&lt;", "&lt;=", "&gt;", "&gt;=", or "==".</param>
/// <param name="Value">IOB in units to compare against.</param>
/// <param name="ClearMargin">As <see cref="ThresholdCondition.ClearMargin"/>.</param>
public record IobCondition(
    string Operator,
    decimal Value,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null);

/// <summary>
/// Carbs-on-board comparison.
/// </summary>
/// <param name="Operator">Comparison operator: "&lt;", "&lt;=", "&gt;", "&gt;=", or "==".</param>
/// <param name="Value">COB in grams to compare against.</param>
/// <param name="ClearMargin">As <see cref="ThresholdCondition.ClearMargin"/>.</param>
public record CobCondition(
    string Operator,
    decimal Value,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null);

/// <summary>
/// Pump-reservoir comparison.
/// </summary>
/// <param name="Operator">Comparison operator: "&lt;", "&lt;=", "&gt;", "&gt;=", or "==".</param>
/// <param name="Value">Reservoir level in units to compare against.</param>
/// <param name="ClearMargin">As <see cref="ThresholdCondition.ClearMargin"/>.</param>
public record ReservoirCondition(
    string Operator,
    decimal Value,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null);

/// <summary>
/// Infusion-site age comparison.
/// </summary>
/// <param name="Operator">Comparison operator: "&lt;", "&lt;=", "&gt;", "&gt;=", or "==".</param>
/// <param name="Minutes">Site age in whole minutes to compare against.</param>
public record SiteAgeCondition(string Operator, int Minutes);

/// <summary>
/// CGM sensor age comparison.
/// </summary>
/// <param name="Operator">Comparison operator: "&lt;", "&lt;=", "&gt;", "&gt;=", or "==".</param>
/// <param name="Minutes">Sensor age in whole minutes to compare against.</param>
public record SensorAgeCondition(string Operator, int Minutes);

/// <summary>
/// Cross-alert state condition. True when the referenced alert is in the given state, optionally for at least <paramref name="ForMinutes"/>.
/// </summary>
/// <param name="AlertId">The alert (rule) id to inspect.</param>
/// <param name="State">One of "firing", "delivered", "unacknowledged", "acknowledged".</param>
/// <param name="ForMinutes">When non-null, the condition is true only if the referenced alert has been in the matching state for at least this many minutes — i.e. now - TriggeredAt &gt;= ForMinutes for "firing"/"unacknowledged", now - DeliveredAt &gt;= ForMinutes for "delivered", or now - AcknowledgedAt &gt;= ForMinutes for "acknowledged".</param>
public record AlertStateCondition(
    [property: JsonPropertyName("alert_id")] Guid AlertId,
    string State,
    [property: JsonPropertyName("for_minutes")] int? ForMinutes);

/// <summary>Loop liveness — minutes since the latest APS cycle (suggested or enacted).</summary>
public record LoopStaleCondition(string Operator, int Minutes);

/// <summary>Loop enaction liveness — minutes since the latest enacted APS cycle.
/// Open-loop users should not enable this; it would be permanently true.</summary>
public record LoopEnactionStaleCondition(string Operator, int Minutes);

/// <summary>Pump suspension state. Optional ForMinutes measures from the StateSpan start.</summary>
public record PumpSuspendedCondition(
    [property: JsonPropertyName("is_active")] bool IsActive,
    [property: JsonPropertyName("for_minutes")] int? ForMinutes);

/// <summary>Pump battery comparison (percent). <c>ClearMargin</c> as <see cref="ThresholdCondition.ClearMargin"/>.</summary>
public record PumpBatteryCondition(
    string Operator,
    decimal Value,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null);

/// <summary>Active temp basal comparison. Metric selects rate (U/hr) or percent of scheduled.
/// Returns false when no temp basal is active — the condition concerns active temps only.
/// <c>ClearMargin</c> as <see cref="ThresholdCondition.ClearMargin"/>.</summary>
public record TempBasalCondition(
    TempBasalMetric Metric,
    string Operator,
    decimal Value,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null);

/// <summary>Uploader (phone) battery comparison (percent). <c>ClearMargin</c> as
/// <see cref="ThresholdCondition.ClearMargin"/>.</summary>
public record UploaderBatteryCondition(
    string Operator,
    decimal Value,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null);

/// <summary>CGM transmitter battery comparison. Metric selects the reading; a reading no uploader
/// has reported is false. <c>ClearMargin</c> as <see cref="ThresholdCondition.ClearMargin"/>.</summary>
public record TransmitterBatteryCondition(
    TransmitterBatteryMetric Metric,
    string Operator,
    decimal Value,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null);

/// <summary>Active override state. Optional ForMinutes measures from the StateSpan start.</summary>
public record OverrideActiveCondition(
    [property: JsonPropertyName("is_active")] bool IsActive,
    [property: JsonPropertyName("for_minutes")] int? ForMinutes);

/// <summary>OpenAPS sensitivity ratio (autosens) comparison. AAPS/Trio only;
/// silently false on Loop iOS via null-suppression. <c>ClearMargin</c> as
/// <see cref="ThresholdCondition.ClearMargin"/>.</summary>
public record SensitivityRatioCondition(
    string Operator,
    decimal Value,
    [property: JsonPropertyName("clear_margin")] decimal? ClearMargin = null);

/// <summary>Tenant Do Not Disturb state. Active when DND is on by manual toggle
/// (with optional auto-expire) or by scheduled window. Optional ForMinutes
/// measures from <see cref="DoNotDisturbSnapshot.StartedAt"/>.</summary>
public record DoNotDisturbCondition(
    [property: JsonPropertyName("is_active")] bool IsActive,
    [property: JsonPropertyName("for_minutes")] int? ForMinutes);

/// <summary>Comparison operator for time-since-last-event leaves. Single-character forms
/// match the operator wire format the other comparison leaves use.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertComparisonOperator>))]
public enum AlertComparisonOperator
{
    /// <summary>Strictly greater than.</summary>
    [EnumMember(Value = ">"), JsonStringEnumMemberName(">")] Gt,
    /// <summary>Greater than or equal.</summary>
    [EnumMember(Value = ">="), JsonStringEnumMemberName(">=")] Gte,
    /// <summary>Strictly less than.</summary>
    [EnumMember(Value = "<"), JsonStringEnumMemberName("<")] Lt,
    /// <summary>Less than or equal.</summary>
    [EnumMember(Value = "<="), JsonStringEnumMemberName("<=")] Lte,
    [EnumMember(Value = "=="), JsonStringEnumMemberName("==")] Eq,
}

/// <summary>Time-since-last-carb comparison, in minutes. A tenant with no carb record observed
/// is treated as <c>+∞</c> minutes elapsed — predicates like "no carbs in 30 min" fire on cold
/// start (matching the audit-trail expectation that absence of evidence is informative).</summary>
public record TimeSinceLastCarbCondition(AlertComparisonOperator Operator, int Minutes);

/// <summary>Time-since-last-bolus comparison, in minutes. Same cold-start semantics as
/// <see cref="TimeSinceLastCarbCondition"/>.</summary>
public record TimeSinceLastBolusCondition(AlertComparisonOperator Operator, int Minutes);

/// <summary>Time-since-last-fluid-intake comparison, in minutes. Same cold-start semantics as
/// <see cref="TimeSinceLastCarbCondition"/>.</summary>
public record TimeSinceLastFluidCondition(AlertComparisonOperator Operator, int Minutes);

/// <summary>Day-of-week condition. True when the current local day (in the tenant's timezone)
/// falls into <see cref="Days"/>.</summary>
public record DayOfWeekCondition(List<AlertWeekday> Days);

/// <summary>A day a <see cref="DayOfWeekCondition"/> names.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertWeekday>))]
public enum AlertWeekday
{
    [EnumMember(Value = "sunday"), JsonStringEnumMemberName("sunday")] Sunday,
    [EnumMember(Value = "monday"), JsonStringEnumMemberName("monday")] Monday,
    [EnumMember(Value = "tuesday"), JsonStringEnumMemberName("tuesday")] Tuesday,
    [EnumMember(Value = "wednesday"), JsonStringEnumMemberName("wednesday")] Wednesday,
    [EnumMember(Value = "thursday"), JsonStringEnumMemberName("thursday")] Thursday,
    [EnumMember(Value = "friday"), JsonStringEnumMemberName("friday")] Friday,
    [EnumMember(Value = "saturday"), JsonStringEnumMemberName("saturday")] Saturday,
}

/// <summary>Pump-mode state condition. <see cref="PumpStateCondition.IsActive"/> selects which
/// side of the state is asserted; <see cref="PumpStateCondition.ForMinutes"/> only applies on
/// the IsActive=true side (no anchor exists for "not in mode X for N minutes").</summary>
public record PumpStateCondition(
    PumpModeState Mode,
    [property: JsonPropertyName("is_active")] bool IsActive,
    [property: JsonPropertyName("for_minutes")] int? ForMinutes);

/// <summary>Generic state-span-active condition. <see cref="State"/> may be null meaning
/// "any state of this category". The <see cref="StateSpanCategory.PumpMode"/> category is
/// rejected at validation time — use <see cref="PumpStateCondition"/> for pump-mode rules.</summary>
public record StateSpanActiveCondition(
    StateSpanCategory Category,
    string? State,
    [property: JsonPropertyName("is_active")] bool IsActive,
    [property: JsonPropertyName("for_minutes")] int? ForMinutes);

/// <summary>Sleep-session-active condition. True when a sleep session (from the sleep_sessions
/// tables) has <c>StartTime &lt;= now &lt;= EndTime</c> for the tenant. <see cref="IsActive"/>
/// selects which side of the boolean is asserted: <c>true</c> matches while a session is active,
/// <c>false</c> matches when none is.</summary>
public record SleepSessionActiveCondition(
    [property: JsonPropertyName("is_active")] bool IsActive);

/// <summary>Tracker-age condition: minutes since the active tracker instance's reference
/// timestamp (start for Duration trackers, scheduled time for Event trackers) compared
/// against <see cref="Minutes"/>. Elapsed time is negative before a scheduled event, so a
/// negative <see cref="Minutes"/> with <c>&gt;=</c> expresses "within N minutes before the
/// event". No active instance for the definition evaluates false — a tracker that isn't
/// running has no age (deliberately opposite to the time_since_last_* cold-start infinity).</summary>
public record TrackerAgeCondition(
    [property: JsonPropertyName("tracker_definition_id")] Guid TrackerDefinitionId,
    string Operator,
    int Minutes);

/// <summary>Selects which TempBasal field a TempBasalCondition compares.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TempBasalMetric>))]
public enum TempBasalMetric
{
    /// <summary>Compare absolute rate in U/hr.</summary>
    [EnumMember(Value = "rate"), JsonStringEnumMemberName("rate")] Rate,
    /// <summary>Compare percent of scheduled basal (100 = at schedule).</summary>
    [EnumMember(Value = "percent_of_scheduled"), JsonStringEnumMemberName("percent_of_scheduled")] PercentOfScheduled,
}

/// <summary>Selects which <see cref="V4.TransmitterStatus"/> reading a TransmitterBatteryCondition compares.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransmitterBatteryMetric>))]
public enum TransmitterBatteryMetric
{
    [EnumMember(Value = "voltage_a"), JsonStringEnumMemberName("voltage_a")] VoltageA,
    [EnumMember(Value = "voltage_b"), JsonStringEnumMemberName("voltage_b")] VoltageB,
    [EnumMember(Value = "resistance"), JsonStringEnumMemberName("resistance")] Resistance,
    /// <summary>Days since the transmitter was activated.</summary>
    [EnumMember(Value = "days"), JsonStringEnumMemberName("days")] Days,
}

/// <summary>
/// A polymorphic condition node in the alert rule condition tree.
/// <paramref name="Type"/> is the discriminator: one of
/// <c>threshold | rate_of_change | signal_loss | composite | not | sustained | staleness | predicted | trend | time_of_day | iob | cob | reservoir | site_age | sensor_age | alert_state | loop_stale | loop_enaction_stale | pump_suspended | pump_battery | temp_basal | uploader_battery | override_active | sensitivity_ratio | do_not_disturb | transmitter_battery | sensor_state | eventual_glucose | carbs_required | glucose_change | glucose_count | glucose_extreme</c>.
/// Exactly one of the optional payload parameters is populated based on <paramref name="Type"/>.
/// </summary>
public record ConditionNode(
    string Type,
    ThresholdCondition? Threshold = null,
    [property: JsonPropertyName("rate_of_change")] RateOfChangeCondition? RateOfChange = null,
    [property: JsonPropertyName("signal_loss")] SignalLossCondition? SignalLoss = null,
    CompositeCondition? Composite = null,
    NotCondition? Not = null,
    SustainedCondition? Sustained = null,
    StalenessCondition? Staleness = null,
    PredictedCondition? Predicted = null,
    TrendCondition? Trend = null,
    [property: JsonPropertyName("time_of_day")] TimeOfDayCondition? TimeOfDay = null,
    IobCondition? Iob = null,
    CobCondition? Cob = null,
    ReservoirCondition? Reservoir = null,
    [property: JsonPropertyName("site_age")] SiteAgeCondition? SiteAge = null,
    [property: JsonPropertyName("sensor_age")] SensorAgeCondition? SensorAge = null,
    [property: JsonPropertyName("alert_state")] AlertStateCondition? AlertState = null,
    [property: JsonPropertyName("loop_stale")] LoopStaleCondition? LoopStale = null,
    [property: JsonPropertyName("loop_enaction_stale")] LoopEnactionStaleCondition? LoopEnactionStale = null,
    [property: JsonPropertyName("pump_suspended")] PumpSuspendedCondition? PumpSuspended = null,
    [property: JsonPropertyName("pump_battery")] PumpBatteryCondition? PumpBattery = null,
    [property: JsonPropertyName("temp_basal")] TempBasalCondition? TempBasal = null,
    [property: JsonPropertyName("uploader_battery")] UploaderBatteryCondition? UploaderBattery = null,
    [property: JsonPropertyName("override_active")] OverrideActiveCondition? OverrideActive = null,
    [property: JsonPropertyName("sensitivity_ratio")] SensitivityRatioCondition? SensitivityRatio = null,
    [property: JsonPropertyName("do_not_disturb")] DoNotDisturbCondition? DoNotDisturb = null,
    [property: JsonPropertyName("glucose_bucket")] GlucoseBucketCondition? GlucoseBucket = null,
    [property: JsonPropertyName("time_since_last_carb")] TimeSinceLastCarbCondition? TimeSinceLastCarb = null,
    [property: JsonPropertyName("time_since_last_bolus")] TimeSinceLastBolusCondition? TimeSinceLastBolus = null,
    [property: JsonPropertyName("day_of_week")] DayOfWeekCondition? DayOfWeek = null,
    [property: JsonPropertyName("pump_state")] PumpStateCondition? PumpState = null,
    [property: JsonPropertyName("state_span_active")] StateSpanActiveCondition? StateSpanActive = null,
    [property: JsonPropertyName("sleep_session_active")] SleepSessionActiveCondition? SleepSessionActive = null,
    [property: JsonPropertyName("tracker_age")] TrackerAgeCondition? TrackerAge = null,
    [property: JsonPropertyName("transmitter_battery")] TransmitterBatteryCondition? TransmitterBattery = null,
    [property: JsonPropertyName("sensor_state")] SensorStateCondition? SensorState = null,
    [property: JsonPropertyName("eventual_glucose")] EventualGlucoseCondition? EventualGlucose = null,
    [property: JsonPropertyName("carbs_required")] CarbsRequiredCondition? CarbsRequired = null,
    [property: JsonPropertyName("glucose_change")] GlucoseChangeCondition? GlucoseChange = null,
    [property: JsonPropertyName("glucose_count")] GlucoseCountCondition? GlucoseCount = null,
    [property: JsonPropertyName("glucose_extreme")] GlucoseExtremeCondition? GlucoseExtreme = null,
    [property: JsonPropertyName("time_since_last_fluid")] TimeSinceLastFluidCondition? TimeSinceLastFluid = null
);

/// <summary>
/// State machine states for excursion tracking within an <see cref="AlertTrackerState"/>.
/// </summary>
public enum TrackerState { Idle, Active, Hysteresis }

// ----- Domain models for alert tracker persistence -----

/// <summary>
/// Per-rule state machine tracker. Maps 1:1 with an <see cref="AlertRule"/>.
/// States: idle -> active -> hysteresis -> idle.
/// </summary>
/// <seealso cref="AlertRule"/>
/// <seealso cref="AlertExcursion"/>
public class AlertTrackerState
{
    /// <summary>
    /// The <see cref="AlertRule"/> this tracker monitors.
    /// </summary>
    public Guid AlertRuleId { get; set; }

    /// <summary>
    /// Current state machine state. One of: "idle", "active", "hysteresis".
    /// </summary>
    /// <seealso cref="TrackerState"/>
    public string State { get; set; } = "idle";

    /// <summary>
    /// The currently active <see cref="AlertExcursion"/> ID, set when state transitions to "active".
    /// </summary>
    public Guid? ActiveExcursionId { get; set; }

    /// <summary>
    /// Timestamp of the last evaluation.
    /// </summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// When the active excursion entered hysteresis; set only in the "hysteresis" state.
    /// </summary>
    public DateTime? HysteresisStartedAt { get; set; }

    /// <summary>
    /// Idle after an auto-resolve closed an excursion whose condition still held: the rule opens
    /// nothing until an evaluation finds its condition false (docs/alerts/engine-semantics.md §6.3).
    /// </summary>
    public bool AwaitingRearm { get; set; }

    /// <summary>
    /// The next change (docs/alerts/engine-semantics.md §5.3) the rule's last full evaluation
    /// reported, null when it reported none. Read only while <see cref="NextChangeKnown"/>.
    /// </summary>
    public DateTime? NextChangeAt { get; set; }

    /// <summary>
    /// Whether <see cref="NextChangeAt"/> was recorded by a full evaluation of the rule as it now
    /// stands, with nothing but such an evaluation writing the state since.
    /// </summary>
    public bool NextChangeKnown { get; set; }

    /// <summary>
    /// The glucose facts of the context <see cref="NextChangeAt"/> was computed from: it holds
    /// only while a context carries the same ones.
    /// </summary>
    public string? NextChangeGlucose { get; set; }

    /// <summary>
    /// When the rule's current hold began: the first of an unbroken run of evaluations whose
    /// unknown root it holds (docs/alerts/engine-semantics.md §6.4). Null while it is not held.
    /// </summary>
    public DateTime? HeldSince { get; set; }

    /// <summary>
    /// The facts the hold is waiting for, as <see cref="Alerts.HeldFacts.Format"/> writes them; set
    /// only with <see cref="HeldSince"/>.
    /// </summary>
    public string? HeldFacts { get; set; }

    /// <summary>
    /// The rules whose alerts held this one back at its last evaluation
    /// (docs/alerts/engine-semantics.md §7.1), read from its open hold-backs.
    /// </summary>
    public IReadOnlyList<Guid> HeldBackBy { get; set; } = [];

    /// <summary>
    /// The active excursion's repeat clock (docs/alerts/engine-semantics.md §6.5.7), read from the
    /// excursion so the engine can move it on a resume from hysteresis; null without one.
    /// </summary>
    public DateTime? RenotifyFrom { get; set; }

    /// <summary>How the active excursion was answered, read from its rows; null while nobody did.</summary>
    public ExcursionAnswer? Answer { get; set; }
}

/// <summary>
/// An open excursion's acknowledgement as an evaluation reads it, to end it after a long gap
/// (docs/alerts/engine-semantics.md §6.5.8).
/// </summary>
/// <param name="At">
/// When it was acknowledged for everyone, else the first member's mute, which is that member's
/// acknowledgement.
/// </param>
/// <param name="ForEveryone">Whether <paramref name="At"/> is an acknowledgement for everyone.</param>
/// <param name="WatchedUntil">The engine's start of the gap, as it last returned it; null before it returned one.</param>
/// <param name="SnoozedUntil">The excursion's snooze, lapsed or not; null without one.</param>
/// <param name="SilencedSince">Since when a rule that supersedes its rule has silenced it; null while none does.</param>
/// <param name="GivenAt">
/// When the person gave an acknowledgement for everyone that arrived later, or null. Null as well without
/// <paramref name="WatchedUntil"/>: the engine then measures the gap from the answer, and an earlier instant would
/// make a gap of the answer's own delay.
/// </param>
public sealed record ExcursionAnswer(
    DateTime At, bool ForEveryone, DateTime? WatchedUntil, DateTime? SnoozedUntil, DateTime? SilencedSince,
    DateTime? GivenAt = null);

/// <summary>
/// A composable alert rule with condition tree and hysteresis settings.
/// </summary>
/// <seealso cref="AlertTrackerState"/>
/// <seealso cref="AlertExcursion"/>
/// <seealso cref="Alerts.AlertConditionType"/>
/// <seealso cref="Alerts.AlertRuleSeverity"/>
public class AlertRule
{
    public Guid Id { get; set; }

    /// <summary>Human-readable rule name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Optional description of what this rule monitors.</summary>
    public string? Description { get; set; }

    /// <seealso cref="Alerts.AlertConditionType"/>
    public AlertConditionType ConditionType { get; set; } = AlertConditionType.Threshold;

    /// <summary>JSON-serialized condition parameters (deserialized into <see cref="ConditionNode"/>).</summary>
    public string ConditionParams { get; set; } = "{}";

    /// <summary>Severity level of alerts generated by this rule.</summary>
    /// <seealso cref="Alerts.AlertRuleSeverity"/>
    public AlertRuleSeverity Severity { get; set; } = AlertRuleSeverity.Warning;

    /// <summary>JSON-serialized client configuration (sound, vibration, display preferences).</summary>
    public string ClientConfiguration { get; set; } = "{}";

    /// <summary>Whether this rule is actively being evaluated.</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>When the rule was last enabled; null when not recorded.</summary>
    public DateTime? EnabledAt { get; set; }

    /// <summary>Display order among rules.</summary>
    public int SortOrder { get; set; }

    /// <summary>Whether this rule auto-resolves (clears) when its condition no longer holds.</summary>
    public bool AutoResolveEnabled { get; set; }

    /// <summary>JSON-serialized auto-resolve parameters (e.g. delay, mode), or null if unused.</summary>
    public string? AutoResolveParams { get; set; }

    /// <summary>What an unknown root means to the tracker: one of <see cref="AlertRuleOnUnknown"/>.</summary>
    public string OnUnknown { get; set; } = AlertRuleOnUnknown.Hold;

    /// <summary>
    /// How many minutes old a reading may be before the rule's reading-driven leaves read it
    /// unknown; null is the engine's default (docs/alerts/engine-semantics.md §3).
    /// </summary>
    public int? GlucoseFreshnessMinutes { get; set; }

    /// <summary>The rule's repeat policy (docs/alerts/engine-semantics.md §6.5.7), or null for none.</summary>
    public Alerts.AlertRenotify? Renotify { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>When this rule was last modified.</summary>
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// A single continuous excursion (out-of-range episode) for an <see cref="AlertRule"/>.
/// </summary>
/// <seealso cref="AlertRule"/>
/// <seealso cref="AlertTrackerState"/>
public class AlertExcursion
{
    /// <summary>
    /// Who acknowledged an info alert that was acknowledged as it was sent. No person answered it.
    /// </summary>
    public const string AutoAcknowledgedBy = "system:auto-ack-on-trigger";

    public Guid Id { get; set; }

    /// <summary>The <see cref="AlertRule"/> that triggered this excursion.</summary>
    public Guid AlertRuleId { get; set; }

    public DateTime StartedAt { get; set; }

    /// <summary>When the excursion ended. Null if still active.</summary>
    public DateTime? EndedAt { get; set; }

    public DateTime? AcknowledgedAt { get; set; }

    /// <summary>Identifier of the user who acknowledged this excursion.</summary>
    public string? AcknowledgedBy { get; set; }

    /// <summary>When the hysteresis cooldown period began after the condition cleared.</summary>
    public DateTime? HysteresisStartedAt { get; set; }
}

/// <summary>
/// Structured alert payload delivered to notification providers (push, email, etc.).
/// Contains all data needed to render an alert message; no pre-rendered text.
/// </summary>
/// <seealso cref="AlertRule"/>
/// <seealso cref="AlertExcursion"/>
public record AlertPayload
{
    /// <summary>
    /// What the payload tells its recipients, so a webhook or other consumer can tell a notice
    /// that the rule cannot run from an excursion. Serialised as <c>"excursion"</c>,
    /// <c>"unevaluable"</c> and so on; a notice (<see cref="Alerts.AlertPayloadKinds.IsNotice"/>) has no
    /// <see cref="GlucoseValue"/>, <see cref="Trend"/> or <see cref="TrendRate"/>, and its
    /// <see cref="ReadingTimestamp"/> is the time of the notice. Documented for webhook receivers
    /// in the portal's alert rule docs (docs/alerts/building-rules).
    /// </summary>
    public Alerts.AlertPayloadKind Kind { get; init; } = Alerts.AlertPayloadKind.Excursion;

    /// <summary>
    /// On a <see cref="Alerts.AlertPayloadKind.Held"/> or <see cref="Alerts.AlertPayloadKind.HeldClosed"/>
    /// notice, the facts the rule is waiting for; absent on every other kind.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Alerts.HeldFact>? HeldFacts { get; init; }

    /// <summary>
    /// On a <see cref="Alerts.AlertPayloadKind.ForecastOff"/> notice, the setting whose absence turns
    /// the forecast off; absent on every other kind.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MissingTherapySetting? MissingSetting { get; init; }

    /// <summary>
    /// On an <see cref="Alerts.AlertPayloadKind.OpenState"/> notice, the state with no recorded end and what it
    /// does to the rule; absent on every other kind.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Alerts.AlertOpenState? OpenState { get; init; }

    /// <summary>
    /// What each true <c>predicted</c>, <c>eventual_glucose</c> and <c>carbs_required</c> condition of
    /// the rule, and each true <c>threshold</c> whose limit names a fact, met its comparison with on the
    /// evaluation that opened the alert: the forecast curve and point, or the value. Every send of the alert carries it, a late or repeated one too, as its
    /// instance stores it. Absent when there is none.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Alerts.AlertMetPoint>? MetBy { get; init; }

    /// <summary>
    /// The rule's condition type; null in the notice for a rule whose stored condition type is not
    /// one the engine knows.
    /// </summary>
    public required AlertConditionType? AlertType { get; init; }

    /// <summary>The firing rule's glucose direction. Not part of the payload a channel receives.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Alerts.RuleScopeClass ScopeClass { get; init; } = Alerts.RuleScopeClass.Undirected;

    /// <summary>Human-readable name of the <see cref="AlertRule"/> that fired.</summary>
    public required string RuleName { get; init; }

    /// <summary>Current glucose value in mg/dL at the time of the alert.</summary>
    public required decimal? GlucoseValue { get; init; }

    /// <summary>
    /// Set when glucose was past what the sensor can measure: <see cref="GlucoseValue"/> is then a stand-in, and a
    /// message says LOW or HIGH in its place. Absent otherwise.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SensorRangeSide? OutsideSensorRange { get; init; }

    /// <summary>
    /// <see cref="GlucoseValue"/> as text with its unit (<see cref="V4.GlucoseUnits.ToText"/>), or LOW or HIGH when
    /// <see cref="OutsideSensorRange"/> is set. Only a webhook gets it, in the units its channel is read in; absent
    /// on every other channel and without a value.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GlucoseText { get; init; }

    /// <summary>Glucose trend direction string (e.g., "Flat", "SingleUp").</summary>
    public required string? Trend { get; init; }

    /// <summary>Rate of glucose change in mg/dL per minute.</summary>
    public required decimal? TrendRate { get; init; }

    /// <summary>Timestamp of the glucose reading that triggered the alert.</summary>
    public required DateTime ReadingTimestamp { get; init; }

    /// <summary>The <see cref="AlertExcursion"/> that this alert belongs to.</summary>
    public required Guid ExcursionId { get; init; }

    /// <summary>The alert instance ID for delivery tracking.</summary>
    public required Guid InstanceId { get; init; }

    /// <summary>Tenant (user) this alert belongs to.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>Display name of the subject (person being monitored).</summary>
    public required string SubjectName { get; init; }

    /// <summary>Total number of active excursions across all rules for this tenant.</summary>
    public required int ActiveExcursionCount { get; init; }

    /// <summary>
    /// The firing rule's severity. Drives downstream rendering: <see cref="Alerts.AlertRuleSeverity.Critical"/>
    /// rules bypass quiet hours and render with urgent visual treatment in InApp/push channels.
    /// </summary>
    public required Alerts.AlertRuleSeverity Severity { get; init; }

    /// <summary>
    /// The escalation level of the send (docs/alerts/engine-semantics.md §6.5.7): 0 for the opening
    /// and for an alert whose rule has no escalation steps, and up to 9. It reaches the channels whose
    /// <see cref="AlertRuleChannelSnapshot.FromLevel"/> is at or below it, unless none of those
    /// delivers: then it reaches the channels at or below the lowest level above it with one that
    /// does, and keeps this level. A receiver must not drop a send whose level is below its channel's
    /// <see cref="AlertRuleChannelSnapshot.FromLevel"/>.
    /// </summary>
    public int Level { get; init; }

    /// <summary>Why the alert was sent again; absent on the opening's send.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Alerts.AlertRenotifyCause? Cause { get; init; }

    /// <summary>On a <see cref="Alerts.AlertPayloadKind.Resolved"/> message, when the alert ended; absent on every other kind.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ResolvedAt { get; init; }

    /// <summary>On a <see cref="Alerts.AlertPayloadKind.Resolved"/> message, why the alert ended, when that is stored.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Alerts.ExcursionCloseReason? Reason { get; init; }

    /// <summary>On an <see cref="Alerts.AlertPayloadKind.Acknowledged"/> message, when the alert was acknowledged; absent on every other kind.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? AcknowledgedAt { get; init; }

    /// <summary>
    /// On an <see cref="Alerts.AlertPayloadKind.Acknowledged"/> message, who acknowledged the alert, as
    /// <c>alert_acknowledged</c> names them: usually a name, but it can be an id or the name of a clock.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AcknowledgedBy { get; init; }
}
