using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>Why an alert reached no device of the kind its rule sends to.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertUndeliveredReason>))]
public enum AlertUndeliveredReason
{
    /// <summary>None that can show it was connected.</summary>
    [EnumMember(Value = "not_connected"), JsonStringEnumMemberName("not_connected")]
    NotConnected,

    /// <summary>The kind raises its alarms itself, and none is set up for the rule.</summary>
    [EnumMember(Value = "not_set_up"), JsonStringEnumMemberName("not_set_up")]
    NotSetUp,

    /// <summary>One was connected, but more alerts came within a minute than are sent to one kind of device.</summary>
    [EnumMember(Value = "rate_limited"), JsonStringEnumMemberName("rate_limited")]
    RateLimited,
}
