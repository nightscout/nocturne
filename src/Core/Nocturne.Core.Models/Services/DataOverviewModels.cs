using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Services;

public class YearSummaryResponse
{
    [JsonPropertyName("dailySummary")]
    public DailySummaryResponse? DailySummary { get; set; }

    [JsonPropertyName("griTimeline")]
    public GriTimelineResponse? GriTimeline { get; set; }

    /// <summary>Why neither report is present; null when the tenant's timezone resolved.</summary>
    [JsonPropertyName("timeZoneUnavailableReason")]
    public TimeZoneUnavailableReason? TimeZoneUnavailableReason { get; set; }
}

/// <summary>
/// Response for GET /api/v4/year-overview/gri-timeline
/// </summary>
public class GriTimelineResponse
{
    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("periods")]
    public GriTimelinePeriod[] Periods { get; set; } = [];

    /// <summary>Why <see cref="Periods"/> is empty; null when the tenant's timezone resolved.</summary>
    [JsonPropertyName("timeZoneUnavailableReason")]
    public TimeZoneUnavailableReason? TimeZoneUnavailableReason { get; set; }
}

/// <summary>
/// GRI data for a single month period
/// </summary>
public class GriTimelinePeriod
{
    [JsonPropertyName("periodStart")]
    public string PeriodStart { get; set; } = string.Empty;

    [JsonPropertyName("periodEnd")]
    public string PeriodEnd { get; set; } = string.Empty;

    [JsonPropertyName("gri")]
    public GlycemicRiskIndex Gri { get; set; } = new();

    [JsonPropertyName("averageGlucoseMgdl")]
    public double? AverageGlucoseMgdl { get; set; }

    /// <inheritdoc cref="TimeInRangeMetrics.OutsideSensorRange"/>
    public SensorRangeShare? OutsideSensorRange { get; set; }

    /// <summary>Insulin per day over the month's local days that are over; null when none is, or none has insulin.</summary>
    [JsonPropertyName("totalDailyDose")]
    public double? TotalDailyDose { get; set; }

    /// <summary>As <see cref="InsulinDeliveryStatistics.IsBasalEstimated"/>, for the basal in <see cref="TotalDailyDose"/>.</summary>
    [JsonPropertyName("isBasalEstimated")]
    public bool IsBasalEstimated { get; set; }

    /// <summary>As <see cref="InsulinDeliveryStatistics.BasalScheduleMissingHours"/>, over the days of <see cref="TotalDailyDose"/>.</summary>
    [JsonPropertyName("basalScheduleMissingHours")]
    public double BasalScheduleMissingHours { get; set; }

    /// <summary>As <see cref="InsulinDeliveryStatistics.BasalScheduleWithheldHours"/>, for the same time.</summary>
    [JsonPropertyName("basalScheduleWithheldHours")]
    public double BasalScheduleWithheldHours { get; set; }

    /// <summary>Carbs per day over the same days as <see cref="TotalDailyDose"/>.</summary>
    [JsonPropertyName("averageDailyCarbs")]
    public double? AverageDailyCarbs { get; set; }

    [JsonPropertyName("readingCount")]
    public int ReadingCount { get; set; }
}

/// <summary>
/// Response for GET /api/v4/year-overview/years
/// </summary>
public class DataOverviewYearsResponse
{
    [JsonPropertyName("years")]
    public int[] Years { get; set; } = [];

    [JsonPropertyName("availableDataSources")]
    public string[] AvailableDataSources { get; set; } = [];

    /// <summary>The band edges the year heatmaps colour a day's glucose against.</summary>
    [JsonPropertyName("thresholds")]
    public required GlycemicThresholds Thresholds { get; set; }

    /// <summary>Why <see cref="Years"/> is empty; null when the tenant's timezone resolved.</summary>
    [JsonPropertyName("timeZoneUnavailableReason")]
    public TimeZoneUnavailableReason? TimeZoneUnavailableReason { get; set; }
}

/// <summary>
/// Response for GET /api/v4/year-overview/daily-summary
/// </summary>
public class DailySummaryResponse
{
    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("dataSources")]
    public string[]? DataSources { get; set; }

    [JsonPropertyName("days")]
    public DailySummaryDay[] Days { get; set; } = [];

    /// <summary>Why <see cref="Days"/> is empty; null when the tenant's timezone resolved.</summary>
    [JsonPropertyName("timeZoneUnavailableReason")]
    public TimeZoneUnavailableReason? TimeZoneUnavailableReason { get; set; }
}

/// <summary>
/// Response for GET /api/v4/year-overview/ehba1c-timeline
/// </summary>
public class EHbA1cTimelineResponse
{
    public int SensorReadingCount { get; set; }
    public int MeterReadingCount { get; set; }
    public A1cDisplayReferences A1cReferences => new();
    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("points")]
    public EHbA1cPoint[] Points { get; set; } = [];

    /// <summary>Why <see cref="Points"/> is empty; null when the tenant's timezone resolved.</summary>
    [JsonPropertyName("timeZoneUnavailableReason")]
    public TimeZoneUnavailableReason? TimeZoneUnavailableReason { get; set; }
}

/// <summary>
/// One day's estimated HbA1c, derived from a recency-weighted average of the trailing 90-day
/// glucose window. Days with too little trailing data are omitted rather than emitted with a
/// low-confidence guess — see <see cref="IDataOverviewService.GetEHbA1cTimelineAsync"/>.
/// </summary>
public class EHbA1cPoint
{
    [JsonPropertyName("date")]
    public string Date { get; set; } = string.Empty;

    [JsonPropertyName("estimatedA1cPercent")]
    public double EstimatedA1cPercent { get; set; }

    public A1cDisplayValue A1cDisplay => A1cDisplayValue.FromPercent(EstimatedA1cPercent);

    [JsonPropertyName("weightedAverageGlucoseMgdl")]
    public double WeightedAverageGlucoseMgdl { get; set; }

    /// <summary>
    /// The share of the window's readings, not of its time, that were past the sensor's range, so the figures are only
    /// an estimate; null when none was.
    /// </summary>
    public SensorRangeShare? OutsideSensorRange { get; set; }

    [JsonPropertyName("readingCount")]
    public int ReadingCount { get; set; }

    [JsonPropertyName("daysWithData")]
    public int DaysWithData { get; set; }
}

/// <summary>
/// Aggregated data for a single day
/// </summary>
public class DailySummaryDay
{
    [JsonPropertyName("date")]
    public string Date { get; set; } = string.Empty;

    [JsonPropertyName("averageGlucoseMgdl")]
    public double? AverageGlucoseMgdl { get; set; }

    /// <inheritdoc cref="TimeInRangeMetrics.OutsideSensorRange"/>
    public SensorRangeShare? OutsideSensorRange { get; set; }

    [JsonPropertyName("totalBolusUnits")]
    public double? TotalBolusUnits { get; set; }

    [JsonPropertyName("totalBasalUnits")]
    public double? TotalBasalUnits { get; set; }

    /// <summary>As <see cref="InsulinDeliveryStatistics.IsBasalEstimated"/>, for <see cref="TotalBasalUnits"/>.</summary>
    [JsonPropertyName("isBasalEstimated")]
    public bool IsBasalEstimated { get; set; }

    /// <summary>As <see cref="InsulinDeliveryStatistics.BasalScheduleMissingHours"/>, for this day.</summary>
    [JsonPropertyName("basalScheduleMissingHours")]
    public double BasalScheduleMissingHours { get; set; }

    /// <summary>As <see cref="InsulinDeliveryStatistics.BasalScheduleWithheldHours"/>, for the same time.</summary>
    [JsonPropertyName("basalScheduleWithheldHours")]
    public double BasalScheduleWithheldHours { get; set; }

    [JsonPropertyName("totalDailyDose")]
    public double? TotalDailyDose { get; set; }

    [JsonPropertyName("totalCarbs")]
    public double? TotalCarbs { get; set; }

    [JsonPropertyName("timeInRangePercent")]
    public double? TimeInRangePercent { get; set; }

    [JsonPropertyName("totalCount")]
    public int TotalCount { get; set; }

    /// <summary>
    /// Record counts keyed by SyncDataType name (e.g., "Glucose", "Boluses", "StateSpans")
    /// </summary>
    [JsonPropertyName("counts")]
    public Dictionary<string, int> Counts { get; set; } = new();
}
