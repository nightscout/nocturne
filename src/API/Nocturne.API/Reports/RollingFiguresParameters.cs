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
    "rolling_figures: the figures of another dataset over a rolling window, at each step of the range: one row per step, "
    + "with the step's end ('time') and each figure of the source over the 'windowDays' days that end there. The last step "
    + "ends at the range's end; the steps before it are 'every' day, week or month earlier, at most 60.")]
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

    [Description("The dataset whose figures each step gives.")]
    public ReportRollingSource Source { get; init; } = ReportRollingSource.GlucoseStatistics;

    [Description("The days each step's figures cover, ending at the step. 1 to 90.")]
    [Range(1, MaxWindowDays)]
    public int WindowDays { get; init; } = 14;

    [Description("How far apart the steps are: day, week or month.")]
    public ReportRollingStep Every { get; init; } = ReportRollingStep.Week;
}
