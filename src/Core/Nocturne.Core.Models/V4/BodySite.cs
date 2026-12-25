using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Where on the body a <see cref="SitePlacement"/> went. The first 26 are AAPS's zones
/// (<c>TE.Location</c>), named on the wire exactly as AAPS names them, so its <c>location</c> string
/// reads and writes back unchanged (<see cref="SiteWire"/>).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<BodySite>))]
public enum BodySite
{
    [EnumMember(Value = "Front Right Upper Chest"), JsonStringEnumMemberName("Front Right Upper Chest")] FrontRightUpperChest,
    [EnumMember(Value = "Front Left Upper Chest"), JsonStringEnumMemberName("Front Left Upper Chest")] FrontLeftUpperChest,
    [EnumMember(Value = "Side Right Upper Arm"), JsonStringEnumMemberName("Side Right Upper Arm")] SideRightUpperArm,
    [EnumMember(Value = "Side Left Upper Arm"), JsonStringEnumMemberName("Side Left Upper Arm")] SideLeftUpperArm,
    [EnumMember(Value = "Back Right Upper Arm"), JsonStringEnumMemberName("Back Right Upper Arm")] BackRightUpperArm,
    [EnumMember(Value = "Back Left Upper Arm"), JsonStringEnumMemberName("Back Left Upper Arm")] BackLeftUpperArm,
    [EnumMember(Value = "Side Right Upper Abdomen"), JsonStringEnumMemberName("Side Right Upper Abdomen")] SideRightUpperAbdomen,
    [EnumMember(Value = "Side Left Upper Abdomen"), JsonStringEnumMemberName("Side Left Upper Abdomen")] SideLeftUpperAbdomen,
    [EnumMember(Value = "Side Right Lower Abdomen"), JsonStringEnumMemberName("Side Right Lower Abdomen")] SideRightLowerAbdomen,
    [EnumMember(Value = "Side Left Lower Abdomen"), JsonStringEnumMemberName("Side Left Lower Abdomen")] SideLeftLowerAbdomen,
    [EnumMember(Value = "Front Right Upper Abdomen"), JsonStringEnumMemberName("Front Right Upper Abdomen")] FrontRightUpperAbdomen,
    [EnumMember(Value = "Front Left Upper Abdomen"), JsonStringEnumMemberName("Front Left Upper Abdomen")] FrontLeftUpperAbdomen,
    [EnumMember(Value = "Front Right Lower Abdomen"), JsonStringEnumMemberName("Front Right Lower Abdomen")] FrontRightLowerAbdomen,
    [EnumMember(Value = "Front Left Lower Abdomen"), JsonStringEnumMemberName("Front Left Lower Abdomen")] FrontLeftLowerAbdomen,
    [EnumMember(Value = "Back Right Buttock"), JsonStringEnumMemberName("Back Right Buttock")] BackRightButtock,
    [EnumMember(Value = "Back Left Buttock"), JsonStringEnumMemberName("Back Left Buttock")] BackLeftButtock,
    [EnumMember(Value = "Back Right Lower Back"), JsonStringEnumMemberName("Back Right Lower Back")] BackRightLowerBack,
    [EnumMember(Value = "Back Left Lower Back"), JsonStringEnumMemberName("Back Left Lower Back")] BackLeftLowerBack,
    [EnumMember(Value = "Front Right Upper Thigh"), JsonStringEnumMemberName("Front Right Upper Thigh")] FrontRightUpperThigh,
    [EnumMember(Value = "Front Left Upper Thigh"), JsonStringEnumMemberName("Front Left Upper Thigh")] FrontLeftUpperThigh,
    [EnumMember(Value = "Front Right Lower Thigh"), JsonStringEnumMemberName("Front Right Lower Thigh")] FrontRightLowerThigh,
    [EnumMember(Value = "Front Left Lower Thigh"), JsonStringEnumMemberName("Front Left Lower Thigh")] FrontLeftLowerThigh,
    [EnumMember(Value = "Side Right Upper Thigh"), JsonStringEnumMemberName("Side Right Upper Thigh")] SideRightUpperThigh,
    [EnumMember(Value = "Side Left Upper Thigh"), JsonStringEnumMemberName("Side Left Upper Thigh")] SideLeftUpperThigh,
    [EnumMember(Value = "Side Right Lower Thigh"), JsonStringEnumMemberName("Side Right Lower Thigh")] SideRightLowerThigh,
    [EnumMember(Value = "Side Left Lower Thigh"), JsonStringEnumMemberName("Side Left Lower Thigh")] SideLeftLowerThigh,
    [EnumMember(Value = "Front Right Forearm"), JsonStringEnumMemberName("Front Right Forearm")] FrontRightForearm,
    [EnumMember(Value = "Front Left Forearm"), JsonStringEnumMemberName("Front Left Forearm")] FrontLeftForearm,
    [EnumMember(Value = "Back Right Calf"), JsonStringEnumMemberName("Back Right Calf")] BackRightCalf,
    [EnumMember(Value = "Back Left Calf"), JsonStringEnumMemberName("Back Left Calf")] BackLeftCalf,

    /// <summary>A zone no other member names, with the string it was given in <see cref="SitePlacement.RawBodySite"/>.</summary>
    [EnumMember(Value = "Other"), JsonStringEnumMemberName("Other")] Other,
}
