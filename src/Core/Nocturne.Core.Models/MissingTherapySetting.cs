using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>
/// A therapy setting that a calculation needs and the tenant has not set. Declaration order is the
/// order a list of them is given in.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<MissingTherapySetting>))]
public enum MissingTherapySetting
{
    /// <summary>No insulin action time, from the insulin in Devices or the therapy profile.</summary>
    [EnumMember(Value = "insulin_action_time"), JsonStringEnumMemberName("insulin_action_time")]
    InsulinActionTime,

    /// <summary>No carb ratio in the therapy profile.</summary>
    [EnumMember(Value = "carb_ratio"), JsonStringEnumMemberName("carb_ratio")]
    CarbRatio,

    /// <summary>No carbs absorbed per hour, in the therapy profile or the tenant's own setting.</summary>
    [EnumMember(Value = "absorption_rate"), JsonStringEnumMemberName("absorption_rate")]
    AbsorptionRate,

    /// <summary>No insulin sensitivity in the therapy profile.</summary>
    [EnumMember(Value = "sensitivity"), JsonStringEnumMemberName("sensitivity")]
    Sensitivity,

    /// <summary>No basal schedule in the therapy profile.</summary>
    [EnumMember(Value = "basal_schedule"), JsonStringEnumMemberName("basal_schedule")]
    BasalSchedule,

    /// <summary>No glucose targets in the therapy profile.</summary>
    [EnumMember(Value = "targets"), JsonStringEnumMemberName("targets")]
    Targets,
}
