using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.Alerts.Corpus;

/// <summary>
/// Serialization contract for corpus scenario files (<c>*.json</c>) and expected
/// snapshots (<c>*.expected.json</c>). This shape is the interchange format consumed by
/// every parity engine (C# via this generator, Rust via <c>tests/parity.rs</c>, Kotlin
/// via the instrumented corpus test) — changes here are breaking changes to all of them
/// and must bump <see cref="ScenarioFile.SchemaVersion"/>.
/// </summary>
public static class CorpusJson
{
    public static readonly JsonSerializerOptions Options = BuildOptions();

    private static JsonSerializerOptions BuildOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new UtcDateTimeConverter());
        return options;
    }

    /// <summary>
    /// Writes UTC timestamps in the fixed round-trip form <c>yyyy-MM-ddTHH:mm:ssZ</c>
    /// (corpus scenarios are authored at whole-second precision) so regenerated output is
    /// byte-identical and trivially diffable.
    /// </summary>
    private sealed class UtcDateTimeConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var value = reader.GetDateTime();
            return value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
        }

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        {
            if (value.Kind != DateTimeKind.Utc)
                throw new InvalidOperationException(
                    $"Corpus timestamps must be UTC; got Kind={value.Kind} for {value:O}");
            if (value.Ticks % TimeSpan.TicksPerSecond != 0)
                throw new InvalidOperationException(
                    $"Corpus timestamps must be whole-second; got {value:O}");
            writer.WriteStringValue(value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
        }
    }

    /// <summary>
    /// Writes a UTC instant the engine reports on its 100 ns tick grid, such as a next change,
    /// with as many fractional digits as it needs.
    /// </summary>
    public sealed class TickInstantConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetDateTime().ToUniversalTime();

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"));
    }
}

// ---------------------------------------------------------------------------
// Scenario input
// ---------------------------------------------------------------------------

public sealed record ScenarioFile
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = 1;

    public required string Name { get; init; }

    public required string Description { get; init; }

    public required List<ScenarioRule> Rules { get; init; }

    public required List<ScenarioTick> Ticks { get; init; }
}

public sealed record ScenarioRule
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Wire-format condition type discriminator (e.g. <c>"composite"</c>, <c>"threshold"</c>).</summary>
    [JsonPropertyName("condition_type")]
    public required string ConditionType { get; init; }

    /// <summary>
    /// The kind-specific payload object exactly as stored in <c>alert_rules.condition_params</c>
    /// (the payload only, not a full ConditionNode — mirroring the DB column).
    /// </summary>
    [JsonPropertyName("condition_params")]
    public required JsonElement ConditionParams { get; init; }

    [JsonPropertyName("auto_resolve_enabled")]
    public bool AutoResolveEnabled { get; init; }

    /// <summary>A full ConditionNode object (<c>{"type": …, …}</c>), or null.</summary>
    [JsonPropertyName("auto_resolve_params")]
    public JsonElement? AutoResolveParams { get; init; }

    /// <summary><c>hold</c>, <c>met</c> or <c>not_met</c>; absent is <c>hold</c>.</summary>
    [JsonPropertyName("on_unknown")]
    public string? OnUnknown { get; init; }

    /// <summary>A whole number of minutes from 1 to 1440; absent is the engine's default.</summary>
    [JsonPropertyName("glucose_freshness_minutes")]
    public int? GlucoseFreshnessMinutes { get; init; }

    /// <summary>When the rule was last enabled; absent is not recorded.</summary>
    [JsonPropertyName("enabled_at")]
    public DateTime? EnabledAt { get; init; }

    /// <summary>The rules it silences while open; replay reads it (engine-semantics.md §6.5.6).</summary>
    public List<Guid>? Supersedes { get; init; }

    /// <summary>What <see cref="Supersedes"/> compares; replay reads it, and absent is compared with none.</summary>
    public AlertRuleSeverity? Severity { get; init; }

    /// <summary>Its repeat policy in the engine's wire shape (engine-semantics.md §6.5.7); absent repeats nothing.</summary>
    public JsonElement? Renotify { get; init; }
}

public sealed record ScenarioTick
{
    /// <summary>The evaluation instant ("now") for this tick, UTC.</summary>
    public required DateTime At { get; init; }

    public required ScenarioContext Context { get; init; }

    /// <summary>The relation and the open set every rule's evaluation on the tick reads; absent finds no rule silent.</summary>
    public ScenarioSupersession? Supersession { get; init; }
}

/// <summary>The evaluate envelope's <c>supersession</c> (engine-semantics.md §6.5.6).</summary>
public sealed record ScenarioSupersession
{
    public Dictionary<Guid, List<Guid>> Supersedes { get; init; } = [];

    public Dictionary<Guid, AlertRuleSeverity> Severities { get; init; } = [];

    public List<Guid> Open { get; init; } = [];

    public List<Guid> Muted { get; init; } = [];
}

/// <summary>
/// JSON-friendly projection of <c>SensorContext</c>. Field names define the cross-engine
/// context wire format. Absent/null fields map to null on the SensorContext (and
/// <c>has_ever_*</c> flags default false).
/// </summary>
public sealed record ScenarioContext
{
    [JsonPropertyName("latest_value")] public decimal? LatestValue { get; init; }
    [JsonPropertyName("latest_timestamp")] public DateTime? LatestTimestamp { get; init; }
    [JsonPropertyName("latest_received_at")] public DateTime? LatestReceivedAt { get; init; }
    [JsonPropertyName("trend_rate")] public decimal? TrendRate { get; init; }
    [JsonPropertyName("last_reading_at")] public DateTime? LastReadingAt { get; init; }
    /// <summary>Wire form of TrendBucket (<c>rising_fast</c> … <c>unknown</c>).</summary>
    [JsonPropertyName("trend_bucket")] public string? TrendBucket { get; init; }
    [JsonPropertyName("iob_units")] public decimal? IobUnits { get; init; }
    [JsonPropertyName("cob_grams")] public decimal? CobGrams { get; init; }
    [JsonPropertyName("reservoir_units")] public decimal? ReservoirUnits { get; init; }
    [JsonPropertyName("reservoir_is_lower_bound")] public bool? ReservoirIsLowerBound { get; init; }
    [JsonPropertyName("reservoir_is_upper_bound")] public bool? ReservoirIsUpperBound { get; init; }
    [JsonPropertyName("reservoir_floor")] public decimal? ReservoirFloor { get; init; }
    [JsonPropertyName("last_site_change_at")] public DateTime? LastSiteChangeAt { get; init; }
    [JsonPropertyName("last_sensor_start_at")] public DateTime? LastSensorStartAt { get; init; }
    public List<ScenarioPrediction>? Predictions { get; init; }
    /// <summary>Named curves by wire name; a name the host has no member for is not read.</summary>
    [JsonPropertyName("prediction_curves")] public Dictionary<string, List<ScenarioPrediction>>? PredictionCurves { get; init; }
    [JsonPropertyName("aps_determination")] public ScenarioApsDetermination? ApsDetermination { get; init; }
    [JsonPropertyName("glucose_series")] public List<ScenarioSeriesPoint>? GlucoseSeries { get; init; }
    [JsonPropertyName("active_alerts")] public List<ScenarioActiveAlert>? ActiveAlerts { get; init; }
    [JsonPropertyName("active_alerts_unknown")] public bool? ActiveAlertsUnknown { get; init; }
    [JsonPropertyName("last_aps_cycle_at")] public DateTime? LastApsCycleAt { get; init; }
    [JsonPropertyName("last_aps_enacted_at")] public DateTime? LastApsEnactedAt { get; init; }
    [JsonPropertyName("pump_battery_percent")] public decimal? PumpBatteryPercent { get; init; }
    [JsonPropertyName("active_temp_basal")] public ScenarioTempBasal? ActiveTempBasal { get; init; }
    [JsonPropertyName("active_temp_basal_unknown")] public bool? ActiveTempBasalUnknown { get; init; }
    [JsonPropertyName("uploader_battery_percent")] public decimal? UploaderBatteryPercent { get; init; }
    [JsonPropertyName("transmitter_voltage_a")] public decimal? TransmitterVoltageA { get; init; }
    [JsonPropertyName("transmitter_voltage_b")] public decimal? TransmitterVoltageB { get; init; }
    [JsonPropertyName("transmitter_resistance")] public decimal? TransmitterResistance { get; init; }
    [JsonPropertyName("transmitter_days")] public decimal? TransmitterDays { get; init; }
    [JsonPropertyName("active_override")] public ScenarioStartedSpan? ActiveOverride { get; init; }
    [JsonPropertyName("active_override_unknown")] public bool? ActiveOverrideUnknown { get; init; }
    [JsonPropertyName("active_pump_suspension")] public ScenarioStartedSpan? ActivePumpSuspension { get; init; }
    [JsonPropertyName("active_pump_suspension_unknown")] public bool? ActivePumpSuspensionUnknown { get; init; }
    [JsonPropertyName("sensitivity_ratio")] public decimal? SensitivityRatio { get; init; }
    [JsonPropertyName("active_do_not_disturb")] public ScenarioDoNotDisturb? ActiveDoNotDisturb { get; init; }
    [JsonPropertyName("active_do_not_disturb_unknown")] public bool? ActiveDoNotDisturbUnknown { get; init; }
    [JsonPropertyName("has_ever_aps_cycled")] public bool HasEverApsCycled { get; init; }
    [JsonPropertyName("has_ever_pump_snapshot")] public bool HasEverPumpSnapshot { get; init; }
    [JsonPropertyName("has_ever_uploader_snapshot")] public bool HasEverUploaderSnapshot { get; init; }
    [JsonPropertyName("has_ever_aps_sensitivity")] public bool HasEverApsSensitivity { get; init; }
    /// <summary>Wire form of GlucoseBucket (<c>very_low</c> … <c>very_high</c>).</summary>
    [JsonPropertyName("glucose_bucket")] public string? GlucoseBucket { get; init; }
    [JsonPropertyName("target_low")] public decimal? TargetLow { get; init; }
    [JsonPropertyName("target_high")] public decimal? TargetHigh { get; init; }
    [JsonPropertyName("target_range_holds_until")] public DateTime? TargetRangeHoldsUntil { get; init; }
    [JsonPropertyName("last_carb_at")] public DateTime? LastCarbAt { get; init; }
    [JsonPropertyName("last_carb_unknown")] public bool? LastCarbUnknown { get; init; }
    [JsonPropertyName("last_fluid_at")] public DateTime? LastFluidAt { get; init; }
    [JsonPropertyName("last_bolus_at")] public DateTime? LastBolusAt { get; init; }
    [JsonPropertyName("last_bolus_unknown")] public bool? LastBolusUnknown { get; init; }
    [JsonPropertyName("tenant_time_zone_id")] public string? TenantTimeZoneId { get; init; }
    [JsonPropertyName("active_pump_modes")] public List<ScenarioPumpMode>? ActivePumpModes { get; init; }
    [JsonPropertyName("active_pump_modes_unknown")] public bool? ActivePumpModesUnknown { get; init; }
    [JsonPropertyName("active_state_spans")] public List<ScenarioStateSpan>? ActiveStateSpans { get; init; }
    [JsonPropertyName("active_state_spans_unknown")] public List<ScenarioStateSpanKey>? ActiveStateSpansUnknown { get; init; }
    [JsonPropertyName("overrun_state_spans")] public List<ScenarioStateSpanKey>? OverrunStateSpans { get; init; }
    [JsonPropertyName("active_trackers")] public List<ScenarioTrackerReference>? ActiveTrackers { get; init; }
    [JsonPropertyName("active_trackers_unknown")] public bool? ActiveTrackersUnknown { get; init; }
    [JsonPropertyName("sleep_session_active")] public bool SleepSessionActive { get; init; }
    [JsonPropertyName("sleep_session_unknown")] public bool? SleepSessionUnknown { get; init; }
    [JsonPropertyName("sensor_state")] public ScenarioSensorState? SensorState { get; init; }
}

/// <summary>State uses the snake_case wire form of SensorState (<c>"warming_up"</c>, <c>"no_value"</c>, …).</summary>
public sealed record ScenarioSensorState(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("since")] DateTime? Since,
    [property: JsonPropertyName("until")] DateTime? Until = null,
    [property: JsonPropertyName("once_lapsed")] ScenarioLapsedSensorState? OnceLapsed = null);

public sealed record ScenarioLapsedSensorState(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("since")] DateTime? Since);

public sealed record ScenarioApsDetermination(
    [property: JsonPropertyName("at")] DateTime At,
    [property: JsonPropertyName("eventual_mgdl")] decimal? EventualMgdl,
    [property: JsonPropertyName("carbs_required_grams")] decimal? CarbsRequiredGrams);

public sealed record ScenarioSeriesPoint(
    [property: JsonPropertyName("at")] DateTime At,
    [property: JsonPropertyName("mgdl")] decimal Mgdl);

public sealed record ScenarioPrediction(
    [property: JsonPropertyName("offset_minutes")] int OffsetMinutes,
    [property: JsonPropertyName("mgdl")] decimal Mgdl);

public sealed record ScenarioActiveAlert(
    [property: JsonPropertyName("alert_id")] Guid AlertId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("triggered_at")] DateTime TriggeredAt,
    [property: JsonPropertyName("acknowledged_at")] DateTime? AcknowledgedAt,
    [property: JsonPropertyName("unacknowledged_since")] DateTime? UnacknowledgedSince = null,
    [property: JsonPropertyName("delivered_at")] DateTime? DeliveredAt = null);

public sealed record ScenarioTempBasal(
    [property: JsonPropertyName("rate")] decimal Rate,
    [property: JsonPropertyName("scheduled_rate")] decimal? ScheduledRate,
    [property: JsonPropertyName("started_at")] DateTime StartedAt);

public sealed record ScenarioStartedSpan(
    [property: JsonPropertyName("started_at")] DateTime StartedAt);

public sealed record ScenarioDoNotDisturb(
    [property: JsonPropertyName("started_at")] DateTime StartedAt,
    [property: JsonPropertyName("source")] string Source);

/// <summary>Mode uses the PascalCase wire form of PumpModeState (<c>"Automatic"</c>, <c>"EaseOff"</c>, …).</summary>
public sealed record ScenarioPumpMode(
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("started_at")] DateTime StartedAt);

/// <summary>As <see cref="ScenarioStateSpan"/>, with no span: a key that has no answer.</summary>
public sealed record ScenarioStateSpanKey(
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("state")] string? State = null);

/// <summary>Category uses the PascalCase wire form of StateSpanCategory (<c>"Override"</c>, <c>"Sleep"</c>, …).</summary>
public sealed record ScenarioStateSpan(
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("started_at")] DateTime StartedAt);

/// <summary>Active domain-tracker instance reference for the <c>tracker_age</c> leaf:
/// start time for Duration trackers, scheduled time for Event trackers.</summary>
public sealed record ScenarioTrackerReference(
    [property: JsonPropertyName("tracker_definition_id")] Guid TrackerDefinitionId,
    [property: JsonPropertyName("reference_at")] DateTime ReferenceAt,
    [property: JsonPropertyName("recorded_at")] DateTime? RecordedAt = null,
    [property: JsonPropertyName("scheduled")] bool Scheduled = false);

// ---------------------------------------------------------------------------
// Expected snapshot output
// ---------------------------------------------------------------------------

public sealed record ExpectedFile
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = 1;

    public required string Scenario { get; init; }

    public required List<ExpectedTick> Ticks { get; init; }
}

public sealed record ExpectedTick
{
    public required DateTime At { get; init; }

    public required List<ExpectedRuleResult> Rules { get; init; }
}

public sealed record ExpectedRuleResult
{
    [JsonPropertyName("rule_id")]
    public required Guid RuleId { get; init; }

    /// <summary>
    /// True when the orchestrator found no evaluator for the rule's root condition type
    /// and skipped the rule without consulting the tracker.
    /// All other fields are absent in that case.
    /// </summary>
    public bool? Skipped { get; init; }

    /// <summary>Root condition truth for this tick; false when <see cref="Unknown"/>.</summary>
    public bool? Root { get; init; }

    /// <summary>The root is unknown; carried only when true.</summary>
    public bool? Unknown { get; init; }

    /// <summary>
    /// The facts whose unknown reached the root, each with its reason; carried exactly when
    /// <see cref="Unknown"/> (docs/alerts/engine-semantics.md §2.4).
    /// </summary>
    [JsonPropertyName("unknown_facts")]
    public List<ExpectedUnknownFact>? UnknownFacts { get; init; }

    /// <summary>Per-leaf force-eval truths, ordered by leaf id (replay/leaf-log semantics).</summary>
    public List<ExpectedLeaf>? Leaves { get; init; }

    /// <summary>
    /// What each true forecast or loop leaf met its comparison with; carried only when one did
    /// (docs/alerts/engine-semantics.md §3, met by).
    /// </summary>
    [JsonPropertyName("met_by")]
    public List<ExpectedMetPoint>? MetBy { get; init; }

    /// <summary>
    /// The alerts that hold the rule back; carried only when one does
    /// (docs/alerts/engine-semantics.md §7.1).
    /// </summary>
    [JsonPropertyName("held_back_by")]
    public List<Guid>? HeldBackBy { get; init; }

    /// <summary>
    /// Tracker transition: <c>none | opened | continues | hysteresis_started |
    /// hysteresis_resumed | closed</c>.
    /// </summary>
    public string? Transition { get; init; }

    /// <summary>Close reason wire form (<c>hysteresis | auto | manual | …</c>) when transition is closed.</summary>
    [JsonPropertyName("close_reason")]
    public string? CloseReason { get; init; }

    /// <summary>An opening the engine silenced (engine-semantics.md §6.5.6); carried only when true.</summary>
    public bool? Silent { get; init; }

    /// <summary>The evaluation's hold reached the engine's bound (§6.4); carried only when true.</summary>
    [JsonPropertyName("held_too_long")]
    public bool? HeldTooLong { get; init; }

    public ExpectedTrackerState? Tracker { get; init; }

    /// <summary>True when the auto-resolve pass force-closed the excursion this tick.</summary>
    [JsonPropertyName("auto_resolved")]
    public bool? AutoResolved { get; init; }

    /// <summary>
    /// Sustained-timer store mutations performed during this rule's evaluation (root eval
    /// then auto-resolve eval), in execution order.
    /// </summary>
    [JsonPropertyName("timer_ops")]
    public List<ExpectedTimerOp>? TimerOps { get; init; }

    /// <summary>
    /// When an evaluation from the state this one left can next differ with only the clock
    /// moving; pinned only by a snapshot that carries it (see the corpus README).
    /// </summary>
    [JsonPropertyName("next_change_at"), JsonConverter(typeof(CorpusJson.TickInstantConverter))]
    public DateTime? NextChangeAt { get; init; }

    /// <summary>
    /// The anchors read more than 5 minutes ahead of the tick (docs/alerts/engine-semantics.md
    /// §5.4); carried only when there is one.
    /// </summary>
    [JsonPropertyName("clock_anomaly")]
    public List<ExpectedClockAnomaly>? ClockAnomaly { get; init; }
}

public sealed record ExpectedMetPoint(
    [property: JsonPropertyName("leaf_id")] int LeafId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("curve")] string? Curve,
    [property: JsonPropertyName("offset_minutes")] int? OffsetMinutes,
    [property: JsonPropertyName("value")] decimal Value,
    [property: JsonPropertyName("limit")] decimal? Limit = null,
    [property: JsonPropertyName("limit_fact")] string? LimitFact = null,
    [property: JsonPropertyName("limit_offset")] decimal? LimitOffset = null)
{
    /// <summary>The points in the corpus shape, or null when there is none.</summary>
    public static List<ExpectedMetPoint>? From(IReadOnlyList<AlertMetPoint> points) =>
        points.Count == 0
            ? null
            : points.Select(p => new ExpectedMetPoint(
                p.LeafId, Wire(p.Kind), p.Curve is { } curve ? Wire(curve) : null, p.OffsetMinutes, p.Value, p.Limit,
                p.LimitFact is { } fact ? Wire(fact) : null, p.LimitOffset)).ToList();

    private static string Wire<TEnum>(TEnum value) where TEnum : struct, Enum => JsonSerializer.Serialize(value).Trim('"');
}

public sealed record ExpectedClockAnomaly(
    [property: JsonPropertyName("fact")] string Fact,
    [property: JsonPropertyName("ahead_ms")] long AheadMs);

public sealed record ExpectedUnknownFact(
    [property: JsonPropertyName("fact")] string Fact,
    [property: JsonPropertyName("reason")] string Reason);

/// <summary><see cref="Value"/> is false when <see cref="Unknown"/>, which is carried only when true.</summary>
public sealed record ExpectedLeaf(
    [property: JsonPropertyName("leaf_id")] int LeafId,
    [property: JsonPropertyName("value")] bool Value,
    [property: JsonPropertyName("unknown")] bool? Unknown = null);

public sealed record ExpectedTrackerState
{
    public required string State { get; init; }

    /// <summary>
    /// Stable ordinal of the active excursion within the scenario (1-based, in creation
    /// order), or null when no excursion is active. Ordinals rather than GUIDs keep the
    /// snapshot engine-independent.
    /// </summary>
    public int? Excursion { get; init; }

    /// <summary>When the excursion entered hysteresis; present only in the hysteresis state.</summary>
    [JsonPropertyName("hysteresis_started_at")]
    public DateTime? HysteresisStartedAt { get; init; }

    /// <summary>Present, as true, only while an auto-resolved rule awaits a false evaluation.</summary>
    [JsonPropertyName("awaiting_rearm")]
    public bool? AwaitingRearm { get; init; }

    /// <summary>When the rule's current hold began; present only while it is held (§6.4).</summary>
    [JsonPropertyName("held_since")]
    public DateTime? HeldSince { get; init; }

    /// <summary>Since when the open excursion has been silent (engine-semantics.md §6.5.6); present only while it is.</summary>
    public DateTime? SilencedSince { get; init; }
}

public sealed record ExpectedTimerOp(
    [property: JsonPropertyName("op")] string Op,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("at"), JsonRequired] DateTime At);
