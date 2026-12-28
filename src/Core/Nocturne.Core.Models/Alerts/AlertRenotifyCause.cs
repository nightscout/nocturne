using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// Why an open alert was sent again (docs/alerts/engine-semantics.md §6.5.7, §6.5.8), as an
/// <see cref="AlertPayload"/> carries it.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertRenotifyCause>))]
public enum AlertRenotifyCause
{
    /// <summary>One repeat interval passed since the last notification.</summary>
    [EnumMember(Value = AlertRenotifyCauses.Interval), JsonStringEnumMemberName(AlertRenotifyCauses.Interval)]
    Interval,

    /// <summary>A snooze ended with the alert still open.</summary>
    [EnumMember(Value = AlertRenotifyCauses.SnoozeLapse), JsonStringEnumMemberName(AlertRenotifyCauses.SnoozeLapse)]
    SnoozeLapse,

    /// <summary>The rule that superseded the alert closed with the alert still open.</summary>
    [EnumMember(Value = AlertRenotifyCauses.Release), JsonStringEnumMemberName(AlertRenotifyCauses.Release)]
    Release,

    /// <summary>A long gap in the data ended the alert's acknowledgement with the alert still open.</summary>
    [EnumMember(Value = AlertRenotifyCauses.Gap), JsonStringEnumMemberName(AlertRenotifyCauses.Gap)]
    Gap,
}

/// <summary>The stored and wire names of <see cref="AlertRenotifyCause"/>.</summary>
public static class AlertRenotifyCauses
{
    public const string Interval = "interval";
    public const string SnoozeLapse = "snooze_lapse";
    public const string Release = "release";
    public const string Gap = "gap";

    /// <summary>The cause a stored name names, or null for none or a name this build does not know.</summary>
    public static AlertRenotifyCause? FromStored(string? stored) => stored switch
    {
        Interval => AlertRenotifyCause.Interval,
        SnoozeLapse => AlertRenotifyCause.SnoozeLapse,
        Release => AlertRenotifyCause.Release,
        Gap => AlertRenotifyCause.Gap,
        _ => null,
    };
}
