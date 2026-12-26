using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>What an <see cref="AlertPayload"/> tells its recipients.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertPayloadKind>))]
public enum AlertPayloadKind
{
    /// <summary>The rule's condition became true.</summary>
    [EnumMember(Value = "excursion"), JsonStringEnumMemberName("excursion")]
    Excursion,

    /// <summary>
    /// The rule's stored condition cannot be evaluated, so the rule cannot fire until it is
    /// edited (docs/alerts/engine-semantics.md §1.4). Sent once per version of the condition.
    /// It carries no glucose value and is not a glucose alarm.
    /// </summary>
    [EnumMember(Value = "unevaluable"), JsonStringEnumMemberName("unevaluable")]
    Unevaluable,

    /// <summary>
    /// The rule's body can be evaluated, so the rule fires, but its stored auto-resolve tree or one
    /// of its smart-snooze conditions cannot: the auto-resolve never closes the alert, or the snooze
    /// clears, until the rule is edited (docs/alerts/engine-semantics.md §1.4). Sent once per
    /// version of those trees, as <see cref="Unevaluable"/> is.
    /// </summary>
    [EnumMember(Value = "partly_unevaluable"), JsonStringEnumMemberName("partly_unevaluable")]
    PartlyUnevaluable,

    /// <summary>
    /// The rule has been waiting for missing data for the engine's hold bound (24 hours), so it
    /// cannot fire until the data comes back (docs/alerts/engine-semantics.md §6.4). Sent once per
    /// hold, with the facts it waits for and no glucose value.
    /// </summary>
    [EnumMember(Value = "held"), JsonStringEnumMemberName("held")]
    Held,

    /// <summary>
    /// As <see cref="Held"/>, for a rule whose alert was open when its hold reached the bound: the
    /// alert is closed because its data has been missing for 24 hours.
    /// </summary>
    [EnumMember(Value = "held_closed"), JsonStringEnumMemberName("held_closed")]
    HeldClosed,

    /// <summary>
    /// As <see cref="PartlyUnevaluable"/>, for a rule whose stored repeat policy is the only part the
    /// engine cannot evaluate: the alert is sent once and not again until the rule is edited
    /// (docs/alerts/engine-semantics.md §6.5.7).
    /// </summary>
    [EnumMember(Value = "repeat_unevaluable"), JsonStringEnumMemberName("repeat_unevaluable")]
    RepeatUnevaluable,

    /// <summary>
    /// No channel of the rule at level 0 sends any more, though a channel at a higher level does: the
    /// rule fires, and its first alert goes to the channels of the lowest level with one that sends
    /// (docs/alerts/engine-semantics.md §6.5.7). Sent each time the rule loses its last level-0
    /// channel that sends, and taken back once one sends again.
    /// </summary>
    [EnumMember(Value = "no_level_zero_channel"), JsonStringEnumMemberName("no_level_zero_channel")]
    NoLevelZeroChannel,

    /// <summary>
    /// The rule reads the glucose forecast, and there is no forecast because a therapy setting is
    /// not set (<see cref="AlertPayload.MissingSetting"/>), so its forecast conditions cannot be
    /// decided until it is set. Sent once per rule and setting, and taken back once the setting is
    /// set or the rule no longer reads the forecast.
    /// </summary>
    [EnumMember(Value = "forecast_off"), JsonStringEnumMemberName("forecast_off")]
    ForecastOff,

    /// <summary>
    /// The rule reads a state, such as an exercise, that has no recorded end and is past its
    /// <see cref="StateSpanLongestRun"/>, so it is not known whether the state is still active
    /// (<see cref="AlertPayload.OpenState"/>). Sent once per rule, category of the state and effect on the
    /// rule, and taken back once the state is known or the rule no longer reads it.
    /// </summary>
    [EnumMember(Value = "open_state"), JsonStringEnumMemberName("open_state")]
    OpenState,

    /// <summary>
    /// An alert the webhook got has ended, for any reason. Sent only to a webhook channel that asks for it
    /// (<see cref="AlertRuleChannelSnapshot.SendsFollowUps"/>), once per alert, with no glucose value.
    /// </summary>
    [EnumMember(Value = "resolved"), JsonStringEnumMemberName("resolved")]
    Resolved,

    /// <summary>As <see cref="Resolved"/>, for an alert that was acknowledged for everyone: once per acknowledgement.</summary>
    [EnumMember(Value = "acknowledged"), JsonStringEnumMemberName("acknowledged")]
    Acknowledged,
}

/// <summary>Which payload kinds are notices rather than excursions.</summary>
public static class AlertPayloadKinds
{
    /// <summary>A notice about the rule, or about an alert it already sent, sent only through its channels: never an alarm.</summary>
    public static bool IsNotice(this AlertPayloadKind kind) => kind != AlertPayloadKind.Excursion;

    /// <summary>A notice that the rule's hold reached the bound.</summary>
    public static bool IsHeld(this AlertPayloadKind kind) =>
        kind is AlertPayloadKind.Held or AlertPayloadKind.HeldClosed;
}
