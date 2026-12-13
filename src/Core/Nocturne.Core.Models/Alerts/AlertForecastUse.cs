using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// How much of a condition tree needs the glucose forecast, which decides what stops while the forecast
/// is off (docs/alerts/engine-semantics.md §6.4).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertForecastUse>))]
public enum AlertForecastUse
{
    /// <summary>No condition of the tree reads the forecast.</summary>
    [EnumMember(Value = "none"), JsonStringEnumMemberName("none")]
    None,

    /// <summary>Some conditions read the forecast, and the tree can still be true through the others.</summary>
    [EnumMember(Value = "partly"), JsonStringEnumMemberName("partly")]
    Partly,

    /// <summary>
    /// The tree cannot be true without the forecast: an "and" needs it when one of its conditions does,
    /// an "or" when every one does, and a "not" or a wait when its condition does.
    /// </summary>
    [EnumMember(Value = "required"), JsonStringEnumMemberName("required")]
    Required,
}
