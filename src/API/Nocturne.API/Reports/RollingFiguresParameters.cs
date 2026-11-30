using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.API.Controllers.V4.Base;

namespace Nocturne.API.Reports;

/// <summary>A dataset whose stat tiles row has period facts, which <c>rolling_figures</c> gives over a rolling window.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportRollingSource>))]
internal enum ReportRollingSource
{
    [Description("Glucose statistics")]
    [EnumMember(Value = GlucoseStatisticsParameters.Name), JsonStringEnumMemberName(GlucoseStatisticsParameters.Name)]
    GlucoseStatistics,
}

/// <summary>How far apart the steps of a <c>rolling_figures</c> series are, on the tenant's local calendar.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportRollingStep>))]
internal enum ReportRollingStep
{
    [Description("Each day")]
    [EnumMember(Value = "day"), JsonStringEnumMemberName("day")]
    Day,

    [Description("Each week")]
    [EnumMember(Value = "week"), JsonStringEnumMemberName("week")]
    Week,

    [Description("Each month")]
    [EnumMember(Value = "month"), JsonStringEnumMemberName("month")]
    Month,
}

[Description(
    "rolling_figures: the figures of another dataset for the 'windowDays' days before each point of the range. Each row is "
    + "one point: its time ('time') and each figure of the source. The last point is at the end of the range. The points "
    + "before it are one 'every' (day, week or month) apart. There are at most 60 points.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RollingFiguresParameters : ReportDatasetParameters
{
    public const string Name = "rolling_figures";

    /// <summary>The longest range a series covers: half a year of steps, the longest range of any dataset.</summary>
    public const int MaxRangeDays = 183;

    /// <summary>The longest window a step's figures cover: the longest range the source reads.</summary>
    public const int MaxWindowDays = V4ReadLimits.MaxAnalyticsSpanDays;

    [JsonIgnore]
    public override string DatasetName => Name;

    [Description("The dataset that gives the figures.")]
    public ReportRollingSource Source { get; init; } = ReportRollingSource.GlucoseStatistics;

    [Description("The number of days before each point that its figures are for. 1 to 90.")]
    [Range(1, MaxWindowDays)]
    public int WindowDays { get; init; } = 14;

    [Description("The time between two points: day, week or month.")]
    public ReportRollingStep Every { get; init; } = ReportRollingStep.Week;
}
