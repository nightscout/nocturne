using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>What was done to an alarm, as its timeline records it.</summary>
/// <remarks>
/// That someone saw an alarm is its receipts' record (<c>alert_excursion_receipts</c>), which the
/// timeline reads beside these, and that an alert screen showed it is <c>alert_showings</c>.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<AlertExcursionEventKind>))]
public enum AlertExcursionEventKind
{
    /// <summary>Someone snoozed it: no delivery to anyone, on any channel, until the snooze ends.</summary>
    [EnumMember(Value = "snoozed"), JsonStringEnumMemberName("snoozed")]
    Snoozed,

    /// <summary>The smart snooze extended a snooze that ran out while the alarm was recovering.</summary>
    [EnumMember(Value = "snooze_extended"), JsonStringEnumMemberName("snooze_extended")]
    SnoozeExtended,

    /// <summary>A snooze ran out with the alarm still firing, and it notified again.</summary>
    [EnumMember(Value = "snooze_ended"), JsonStringEnumMemberName("snooze_ended")]
    SnoozeEnded,

    /// <summary>Someone acknowledged it for everyone: escalation stops.</summary>
    [EnumMember(Value = "acknowledged"), JsonStringEnumMemberName("acknowledged")]
    Acknowledged,

    /// <summary>A member muted it for themselves; everyone else's escalation continues.</summary>
    [EnumMember(Value = "muted"), JsonStringEnumMemberName("muted")]
    Muted,

    /// <summary>
    /// A rule that supersedes its rule is open, so it stopped sending
    /// (docs/alerts/engine-semantics.md §6.5.6).
    /// </summary>
    [EnumMember(Value = "superseded"), JsonStringEnumMemberName("superseded")]
    Superseded,

    /// <summary>No open rule supersedes its rule any more, with the alarm still firing: it can send again.</summary>
    [EnumMember(Value = "supersession_ended"), JsonStringEnumMemberName("supersession_ended")]
    SupersessionEnded,

    /// <summary>
    /// A rule that supersedes its rule is open but reaches nobody, so it did not silence this one
    /// (docs/alerts/engine-semantics.md §6.5.6).
    /// </summary>
    [EnumMember(Value = "superseder_unheard"), JsonStringEnumMemberName("superseder_unheard")]
    SupersederUnheard,
}
