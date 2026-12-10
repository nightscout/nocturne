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

    /// <summary>Someone recorded that they saw it (a receipt). It changes nothing about the alarm.</summary>
    [EnumMember(Value = "seen"), JsonStringEnumMemberName("seen")]
    Seen,
}
