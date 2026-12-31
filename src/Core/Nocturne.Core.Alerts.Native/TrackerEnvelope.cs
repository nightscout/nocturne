using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Alerts.Native;

/// <summary>Request envelope for <c>nocturne_alerts_tracker_process</c>: one evaluation's truth.</summary>
public sealed record RustTrackerProcessRequest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = AlertEnvelopeJson.SchemaVersion;

    /// <summary>The rule's persisted tracker state; null when it has never been evaluated.</summary>
    public RustTrackerState? Tracker { get; init; }

    public required DateTime Now { get; init; }

    [JsonPropertyName("condition_met")]
    public required bool ConditionMet { get; init; }

    /// <summary>
    /// The auto-resolve tree this evaluation; read only while the tracker awaits re-arm
    /// (docs/alerts/engine-semantics.md §6.3).
    /// </summary>
    [JsonPropertyName("auto_resolve_met")]
    public bool AutoResolveMet { get; init; }

    /// <summary>The tracker's rule; required with <see cref="Supersession"/>.</summary>
    [JsonPropertyName("rule_id")]
    public Guid? RuleId { get; init; }

    /// <summary>The relation and the open set an opening reads; null, the rule is not silent.</summary>
    public RustSupersession? Supersession { get; init; }

    /// <summary>The rule's repeat policy, which starts the clock of an opening that is not silent.</summary>
    public RustRenotify? Renotify { get; init; }
}

/// <summary>Request envelope for <c>nocturne_alerts_tracker_force_close</c>.</summary>
public sealed record RustTrackerForceCloseRequest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = AlertEnvelopeJson.SchemaVersion;

    public RustTrackerState? Tracker { get; init; }

    public required DateTime Now { get; init; }

    public required RustCloseReason Reason { get; init; }
}

/// <summary>Request envelope for <c>nocturne_alerts_tracker_close_elapsed_hysteresis</c>.</summary>
public sealed record RustTrackerCloseElapsedHysteresisRequest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = AlertEnvelopeJson.SchemaVersion;

    public RustTrackerState? Tracker { get; init; }

    public required DateTime Now { get; init; }
}

/// <summary>Response envelope shared by the three tracker entry points.</summary>
public sealed record RustTrackerResponse : IRustResponseEnvelope
{
    [JsonPropertyName("schema_version"), JsonRequired]
    public int SchemaVersion { get; init; }

    [JsonRequired]
    public bool Ok { get; init; }

    /// <summary>Error message when <see cref="Ok"/> is false.</summary>
    public string? Error { get; init; }

    public RustTrackerTransition? Transition { get; init; }

    /// <summary>The full post-state, to persist whatever the transition, even <c>none</c>.</summary>
    public RustTrackerState? Tracker { get; init; }

    /// <summary>The open rule that silenced the opening; present exactly when the transition is silent.</summary>
    [JsonPropertyName("superseded_by")]
    public Guid? SupersededBy { get; init; }
}

/// <summary>The transition a tracker call made.</summary>
public sealed record RustTrackerTransition
{
    [JsonRequired]
    public RustTransition Type { get; init; }

    /// <summary>
    /// The excursion the transition involved. A close has already cleared it from the returned
    /// tracker.
    /// </summary>
    [JsonPropertyName("excursion_ordinal")]
    public int? ExcursionOrdinal { get; init; }

    /// <summary>Present exactly when <see cref="Type"/> is <see cref="RustTransition.Closed"/>.</summary>
    [JsonPropertyName("close_reason")]
    public RustCloseReason? CloseReason { get; init; }

    /// <summary>An opening while the rule is silent; the wire carries it only when true.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Silent { get; init; }
}

/// <summary>
/// Request envelope for <c>nocturne_alerts_tracker_act</c>: one action on the open excursion's
/// lifecycle (docs/alerts/engine-semantics.md §6.5).
/// </summary>
public sealed record RustTrackerActRequest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = AlertEnvelopeJson.SchemaVersion;

    public RustTrackerState? Tracker { get; init; }

    public required DateTime Now { get; init; }

    public required RustLifecycleAction Action { get; init; }

    /// <summary>The tracker's rule; required by an action that reads a supersession.</summary>
    [JsonPropertyName("rule_id")]
    public Guid? RuleId { get; init; }

    /// <summary>
    /// The rule's repeat policy: a <see cref="RustLifecycleActionType.Repeat"/> reads its interval,
    /// and every re-notification its level. Null repeats nothing and re-notifies at level 0.
    /// </summary>
    public RustRenotify? Renotify { get; init; }
}

/// <summary>A lifecycle action; the fields beyond <see cref="Type"/> are the ones its type reads.</summary>
public sealed record RustLifecycleAction
{
    public required RustLifecycleActionType Type { get; init; }

    /// <summary>A snooze's length.</summary>
    public int? Minutes { get; init; }

    /// <summary>
    /// The rule's stored <c>client_configuration</c> text, whose <c>snooze</c> section is the
    /// snooze policy; null is the default policy.
    /// </summary>
    [JsonPropertyName("client_configuration")]
    public string? ClientConfiguration { get; init; }

    /// <summary>A lapse's rule root condition type, as its wire string.</summary>
    [JsonPropertyName("condition_type")]
    public string? ConditionType { get; init; }

    /// <summary>A lapse's rule body, payload-only.</summary>
    [JsonPropertyName("condition_params")]
    public JsonElement? ConditionParams { get; init; }

    /// <summary>A lapse's canonical readings for the trend gate.</summary>
    public List<RustTrendReading>? Readings { get; init; }

    /// <summary>A lapse's snooze conditions, once evaluated; absent until the engine asks for them.</summary>
    public RustSnoozeConditionsResult? Conditions { get; init; }

    /// <summary>
    /// A supersession action's relation and open set, or a lapse's, which ends quietly while the
    /// rule is silent.
    /// </summary>
    public RustSupersession? Supersession { get; init; }
}

/// <summary>One canonical reading; a <see cref="Mgdl"/> that is null or not above zero has no glucose value.</summary>
public sealed record RustTrendReading(DateTime At, decimal? Mgdl);

[JsonConverter(typeof(StrictStringEnumConverter<RustLifecycleActionType>))]
public enum RustLifecycleActionType
{
    [EnumMember(Value = "acknowledge"), JsonStringEnumMemberName("acknowledge")] Acknowledge,
    [EnumMember(Value = "snooze"), JsonStringEnumMemberName("snooze")] Snooze,
    [EnumMember(Value = "snooze_lapsed"), JsonStringEnumMemberName("snooze_lapsed")] SnoozeLapsed,
    [EnumMember(Value = "supersession"), JsonStringEnumMemberName("supersession")] Supersession,
    [EnumMember(Value = "repeat"), JsonStringEnumMemberName("repeat")] Repeat,
}

[JsonConverter(typeof(StrictStringEnumConverter<RustSnoozeConditionsResult>))]
public enum RustSnoozeConditionsResult
{
    [EnumMember(Value = "met"), JsonStringEnumMemberName("met")] Met,
    [EnumMember(Value = "not_met"), JsonStringEnumMemberName("not_met")] NotMet,
    [EnumMember(Value = "unknown"), JsonStringEnumMemberName("unknown")] Unknown,
}

/// <summary>
/// Response envelope for <c>nocturne_alerts_tracker_act</c>. Only the binding builds one, so a host
/// that stores the lifecycle from a response stores what the engine decided.
/// </summary>
public sealed class RustTrackerActResponse : IRustResponseEnvelope
{
    [JsonConstructor]
    internal RustTrackerActResponse()
    {
    }

    [JsonPropertyName("schema_version"), JsonRequired]
    public int SchemaVersion { get; init; }

    [JsonRequired]
    public bool Ok { get; init; }

    /// <summary>Error message when <see cref="Ok"/> is false.</summary>
    public string? Error { get; init; }

    public RustLifecycleTransition? Transition { get; init; }

    /// <summary>Some field of the rule's snooze policy could not be read and took its default.</summary>
    [JsonPropertyName("malformed_policy")]
    public bool MalformedPolicy { get; init; }

    /// <summary>The full post-state; its lifecycle fields are what the host stores.</summary>
    public RustTrackerState? Tracker { get; init; }

    /// <summary>The open rule that silences the excursion now; present after an action that read a supersession and found one.</summary>
    [JsonPropertyName("superseded_by")]
    public Guid? SupersededBy { get; init; }
}

/// <summary>What a lifecycle action did.</summary>
public sealed record RustLifecycleTransition
{
    [JsonRequired]
    public RustLifecycleOutcome Type { get; init; }

    /// <summary>
    /// Why a lapse extended the snooze or not; present exactly on
    /// <see cref="RustLifecycleOutcome.SnoozeExtended"/>, <see cref="RustLifecycleOutcome.SnoozeEnded"/>
    /// and the <see cref="RustLifecycleOutcome.Renotify"/> of a lapse.
    /// </summary>
    public string? Lapse { get; init; }

    /// <summary>A <see cref="RustLifecycleOutcome.Renotify"/> that follows the end of a silence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Released { get; init; }

    /// <summary>A <see cref="RustLifecycleOutcome.Renotify"/> one interval after the last notification.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Interval { get; init; }

    /// <summary>A <see cref="RustLifecycleOutcome.Renotify"/> after a long gap ended the acknowledgement.</summary>
    [JsonPropertyName("after_gap")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AfterGap { get; init; }

    /// <summary>
    /// A <see cref="RustLifecycleOutcome.Renotify"/> after glucose that got worse ended the answer
    /// (docs/alerts/engine-semantics.md §6.6).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Worse { get; init; }

    /// <summary>A <see cref="RustLifecycleOutcome.Renotify"/>'s interval repeats so far; the wire carries it only when above zero.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Count { get; init; }

    /// <summary>A <see cref="RustLifecycleOutcome.Renotify"/>'s escalation level; the wire carries it only when above zero.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Level { get; init; }

    /// <summary>
    /// Why an ended snooze or silence sends nothing; present exactly on
    /// <see cref="RustLifecycleOutcome.SnoozeEnded"/> and <see cref="RustLifecycleOutcome.SilenceEnded"/>.
    /// </summary>
    public string? Quiet { get; init; }

    /// <summary>Present exactly on <see cref="RustLifecycleOutcome.Refused"/>.</summary>
    public RustLifecycleRefusal? Refusal { get; init; }
}

[JsonConverter(typeof(StrictStringEnumConverter<RustLifecycleOutcome>))]
public enum RustLifecycleOutcome
{
    [EnumMember(Value = "none"), JsonStringEnumMemberName("none")] None,
    [EnumMember(Value = "acknowledged"), JsonStringEnumMemberName("acknowledged")] Acknowledged,
    [EnumMember(Value = "snoozed"), JsonStringEnumMemberName("snoozed")] Snoozed,
    [EnumMember(Value = "snooze_extended"), JsonStringEnumMemberName("snooze_extended")] SnoozeExtended,
    [EnumMember(Value = "snooze_ended"), JsonStringEnumMemberName("snooze_ended")] SnoozeEnded,
    [EnumMember(Value = "renotify"), JsonStringEnumMemberName("renotify")] Renotify,
    [EnumMember(Value = "silenced"), JsonStringEnumMemberName("silenced")] Silenced,
    [EnumMember(Value = "silence_ended"), JsonStringEnumMemberName("silence_ended")] SilenceEnded,
    [EnumMember(Value = "conditions_needed"), JsonStringEnumMemberName("conditions_needed")] ConditionsNeeded,
    [EnumMember(Value = "refused"), JsonStringEnumMemberName("refused")] Refused,
}

[JsonConverter(typeof(StrictStringEnumConverter<RustLifecycleRefusal>))]
public enum RustLifecycleRefusal
{
    [EnumMember(Value = "no_open_excursion"), JsonStringEnumMemberName("no_open_excursion")] NoOpenExcursion,
    [EnumMember(Value = "snooze_limit"), JsonStringEnumMemberName("snooze_limit")] SnoozeLimit,
}

/// <summary>Request envelope for <c>nocturne_alerts_snooze_policy</c>.</summary>
public sealed record RustSnoozePolicyRequest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = AlertEnvelopeJson.SchemaVersion;

    /// <summary>The rule's stored <c>client_configuration</c> text; null is the default policy.</summary>
    [JsonPropertyName("client_configuration")]
    public string? ClientConfiguration { get; init; }
}

/// <summary>Response envelope for <c>nocturne_alerts_snooze_policy</c>.</summary>
public sealed record RustSnoozePolicyResponse : IRustResponseEnvelope
{
    [JsonPropertyName("schema_version"), JsonRequired]
    public int SchemaVersion { get; init; }

    [JsonRequired]
    public bool Ok { get; init; }

    public string? Error { get; init; }

    public RustSnoozePolicy? Policy { get; init; }
}

/// <summary>
/// A rule's snooze policy as the engine reads it (docs/alerts/engine-semantics.md §6.5): each field
/// that cannot be read takes its default and marks it <see cref="Malformed"/>.
/// </summary>
public sealed record RustSnoozePolicy
{
    [JsonPropertyName("smart_snooze"), JsonRequired]
    public bool SmartSnooze { get; init; }

    [JsonPropertyName("extend_minutes"), JsonRequired]
    public int ExtendMinutes { get; init; }

    [JsonPropertyName("max_count"), JsonRequired]
    public int MaxCount { get; init; }

    [JsonRequired]
    public RustSnoozeConditions Conditions { get; init; }

    [JsonRequired]
    public bool Malformed { get; init; }
}

[JsonConverter(typeof(StrictStringEnumConverter<RustSnoozeConditions>))]
public enum RustSnoozeConditions
{
    /// <summary>Absent, null or an empty list: the trend gate decides an extension.</summary>
    [EnumMember(Value = "none"), JsonStringEnumMemberName("none")] None,

    /// <summary>A list with at least one condition, which the host evaluates when the engine asks.</summary>
    [EnumMember(Value = "configured"), JsonStringEnumMemberName("configured")] Configured,

    /// <summary>Neither a list nor null: a lapse ends the snooze.</summary>
    [EnumMember(Value = "unreadable"), JsonStringEnumMemberName("unreadable")] Unreadable,
}
