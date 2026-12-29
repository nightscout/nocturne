using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// One entry of an alarm's timeline: an <see cref="AlertExcursionEventKind"/>, or that someone saw it.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertTimelineEntryKind>))]
public enum AlertTimelineEntryKind
{
    /// <inheritdoc cref="AlertExcursionEventKind.Snoozed"/>
    [EnumMember(Value = "snoozed"), JsonStringEnumMemberName("snoozed")]
    Snoozed,

    /// <inheritdoc cref="AlertExcursionEventKind.SnoozeExtended"/>
    [EnumMember(Value = "snooze_extended"), JsonStringEnumMemberName("snooze_extended")]
    SnoozeExtended,

    /// <inheritdoc cref="AlertExcursionEventKind.SnoozeEnded"/>
    [EnumMember(Value = "snooze_ended"), JsonStringEnumMemberName("snooze_ended")]
    SnoozeEnded,

    /// <inheritdoc cref="AlertExcursionEventKind.Acknowledged"/>
    [EnumMember(Value = "acknowledged"), JsonStringEnumMemberName("acknowledged")]
    Acknowledged,

    /// <inheritdoc cref="AlertExcursionEventKind.Muted"/>
    [EnumMember(Value = "muted"), JsonStringEnumMemberName("muted")]
    Muted,

    /// <summary>
    /// A long gap in the data ended its acknowledgement and its mutes, with the alarm still firing
    /// (docs/alerts/engine-semantics.md §6.5.8).
    /// </summary>
    [EnumMember(Value = "acknowledgement_ended"), JsonStringEnumMemberName("acknowledgement_ended")]
    AcknowledgementEnded,

    /// <inheritdoc cref="AlertExcursionEventKind.Superseded"/>
    [EnumMember(Value = "superseded"), JsonStringEnumMemberName("superseded")]
    Superseded,

    /// <inheritdoc cref="AlertExcursionEventKind.SupersessionEnded"/>
    [EnumMember(Value = "supersession_ended"), JsonStringEnumMemberName("supersession_ended")]
    SupersessionEnded,

    /// <inheritdoc cref="AlertExcursionEventKind.SupersederUnheard"/>
    [EnumMember(Value = "superseder_unheard"), JsonStringEnumMemberName("superseder_unheard")]
    SupersederUnheard,

    /// <summary>Someone recorded that they saw it (a receipt). It changes nothing about the alarm.</summary>
    [EnumMember(Value = "seen"), JsonStringEnumMemberName("seen")]
    Seen,

    /// <summary>An alert screen, such as a TV, drew it. It does not say that anyone was there to see it.</summary>
    [EnumMember(Value = "shown"), JsonStringEnumMemberName("shown")]
    Shown,

    /// <summary>It reached no device of a kind its rule sends to, and none has taken it since.</summary>
    [EnumMember(Value = "undelivered"), JsonStringEnumMemberName("undelivered")]
    Undelivered,
}
