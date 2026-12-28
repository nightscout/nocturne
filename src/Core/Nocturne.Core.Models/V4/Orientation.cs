using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Which way a <see cref="SitePlacement"/> points: AAPS's <c>TE.Arrow</c>, named on the wire exactly as
/// AAPS names it (<see cref="SiteWire"/>).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<Orientation>))]
public enum Orientation
{
    [EnumMember(Value = "Up"), JsonStringEnumMemberName("Up")] Up,
    [EnumMember(Value = "Up Right"), JsonStringEnumMemberName("Up Right")] UpRight,
    [EnumMember(Value = "Right"), JsonStringEnumMemberName("Right")] Right,
    [EnumMember(Value = "Down Right"), JsonStringEnumMemberName("Down Right")] DownRight,
    [EnumMember(Value = "Down"), JsonStringEnumMemberName("Down")] Down,
    [EnumMember(Value = "Down Left"), JsonStringEnumMemberName("Down Left")] DownLeft,
    [EnumMember(Value = "Left"), JsonStringEnumMemberName("Left")] Left,
    [EnumMember(Value = "Up Left"), JsonStringEnumMemberName("Up Left")] UpLeft,
    [EnumMember(Value = "Center"), JsonStringEnumMemberName("Center")] Center,
}
