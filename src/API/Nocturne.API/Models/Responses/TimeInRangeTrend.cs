using System.Text.Json.Serialization;
using Nocturne.Core.Models;

namespace Nocturne.API.Models.Responses;

/// <summary>How far back from today a time in range trend goes.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TrendPeriod>))]
public enum TrendPeriod
{
    SixWeeks,
    ThreeMonths,
    SixMonths,
    TwelveMonths,
}

/// <summary>The part of the calendar each bucket of a trend covers.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TrendBucketSize>))]
public enum TrendBucketSize
{
    Day,
    Week,
    Month,
}

/// <summary>The time in range, CV and SD of each day, week or month up to today on the patient's calendar.</summary>
public sealed class TimeInRangeTrend
{
    /// <summary>What each of <see cref="Buckets"/> covers.</summary>
    public TrendBucketSize BucketSize { get; set; }

    /// <summary>First day of the first bucket; null without a timezone.</summary>
    public DateOnly? From { get; set; }

    /// <summary>Today, the last day with figures; null without a timezone.</summary>
    public DateOnly? To { get; set; }

    /// <summary>The band edges the time in range was measured with.</summary>
    public GlycemicThresholds Thresholds { get; set; } = new();

    /// <summary>Every bucket of the period, oldest first, those without readings included.</summary>
    public IReadOnlyList<TimeInRangeTrendBucket> Buckets { get; set; } = [];

    /// <summary>Set when the tenant has no timezone, and so no calendar to make buckets on.</summary>
    public TimeZoneUnavailableReason? TimeZoneUnavailableReason { get; set; }
}

/// <summary>One whole day, week or month of a <see cref="TimeInRangeTrend"/>.</summary>
public sealed class TimeInRangeTrendBucket
{
    public DateOnly FirstDay { get; set; }

    /// <summary>Last day of the bucket, inclusive; after today for a week or month in progress.</summary>
    public DateOnly LastDay { get; set; }

    /// <summary>The bucket holds today, so its figures can still change.</summary>
    public bool IsInProgress { get; set; }

    /// <summary>The share of the bucket, up to now, that the sensor delivered readings for, in percent.</summary>
    public double CoveragePercent { get; set; }

    /// <summary>The bucket has readings, but over less of its time than <see cref="DataSufficiencyAssessment.MinimumCompleteness"/>.</summary>
    public bool IsLowCoverage { get; set; }

    /// <summary>Null when the bucket has no readings.</summary>
    public TimeInRangePercentages? TimeInRange { get; set; }

    /// <summary>In percent; null with fewer than two readings.</summary>
    public double? CoefficientOfVariation { get; set; }

    /// <summary>In mg/dL; null with fewer than two readings.</summary>
    public double? StandardDeviation { get; set; }
}
