using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// A target range or sensitivity schedule in force now whose values look like mmol/L stored as mg/dL, so a person has
/// to say whether they are right.
/// </summary>
public class RawMmolSchedule
{
    /// <summary>Which schedule this is.</summary>
    public RawMmolScheduleKind Kind { get; set; }

    /// <summary>The schedule's id, which an answer names.</summary>
    public Guid Id { get; set; }

    /// <summary>The profile the schedule belongs to.</summary>
    public string ProfileName { get; set; } = string.Empty;

    /// <inheritdoc cref="ProfileDisplayName.Of"/>
    public string DisplayName => ProfileDisplayName.Of(ProfileName);

    /// <summary>Names the values, so an answer to values that changed since is refused.</summary>
    public string Revision { get; set; } = string.Empty;

    /// <summary>The time blocks from midnight, in mg/dL as every reader takes them.</summary>
    public List<RawMmolScheduleEntry> Entries { get; set; } = [];
}

/// <summary>One time block of a <see cref="RawMmolSchedule"/>.</summary>
public class RawMmolScheduleEntry
{
    /// <summary>Start time of the block, <c>HH:mm</c>.</summary>
    public string Time { get; set; } = "00:00";

    /// <summary>Low target, for a target range schedule.</summary>
    public double? Low { get; set; }

    /// <summary>High target, for a target range schedule.</summary>
    public double? High { get; set; }

    /// <summary>ISF, for a sensitivity schedule.</summary>
    public double? Value { get; set; }
}

/// <summary>What a <see cref="RawMmolSchedule"/> holds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RawMmolScheduleKind>))]
public enum RawMmolScheduleKind
{
    /// <summary>A <see cref="TargetRangeSchedule"/>.</summary>
    TargetRange,

    /// <summary>A <see cref="SensitivitySchedule"/>.</summary>
    Sensitivity,
}
