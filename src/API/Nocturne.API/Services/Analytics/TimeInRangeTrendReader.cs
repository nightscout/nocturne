using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// The time in range, CV and SD of each day, week or month of a period that ends today. Each bucket has the figures
/// <see cref="RangeAnalyticsReader"/> gives for the same days: the same readings, target group and calculators.
/// </summary>
public sealed class TimeInRangeTrendReader(
    ISensorGlucoseRepository sensorGlucoseRepository,
    IPatientRecordRepository patientRecords,
    IStatisticsService statisticsService,
    TenantClockResolver tenantClock,
    CallerWeekStart weekStart,
    TimeProvider timeProvider)
{
    /// <summary>Whether a chart of <paramref name="period"/> stays readable with a bar for each <paramref name="size"/>.</summary>
    public static bool Allows(TrendPeriod period, TrendBucketSize size) =>
        size != TrendBucketSize.Day || period is TrendPeriod.SixWeeks or TrendPeriod.ThreeMonths;

    public async Task<TimeInRangeTrend> ReadAsync(TrendPeriod period, TrendBucketSize size, CancellationToken ct)
    {
        var population = await patientRecords.GetTargetPopulationAsync(ct);
        var trend = new TimeInRangeTrend { BucketSize = size, Thresholds = statisticsService.HourlyBandThresholds(population) };

        var clock = await tenantClock.ResolveAsync(ct);
        if (clock.Zone is not { } zone)
        {
            trend.TimeZoneUnavailableReason = clock.Reason;
            return trend;
        }

        var today = LocalSlotBinning.LocalDay(timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), zone);
        var firstDayOfWeek = size == TrendBucketSize.Week ? await weekStart.ResolveAsync(ct) : default;
        var firstDays = FirstDays(period, size, today, firstDayOfWeek);
        var starts = firstDays.Select(day => LocalSlotBinning.DayStartMills(day, zone)).ToList();

        // The read holds both its bounds, and the last start is the first moment after the last bucket.
        var readings = (await RangeAnalyticsReader.ReadGlucoseAsync(
            sensorGlucoseRepository, starts[0].ToUtcDateTime(), (starts[^1] - 1).ToUtcDateTime(), ct)).ToList();
        var byBucket = readings.ToLookup(reading => BucketOf(reading.Mills, starts));

        trend.From = firstDays[0];
        trend.To = today;
        trend.Buckets = Enumerable.Range(0, firstDays.Count - 1)
            .Select(i =>
            {
                ct.ThrowIfCancellationRequested();
                return Bucket(
                    firstDays[i], firstDays[i + 1].AddDays(-1), today,
                    byBucket[i].ToList(), starts[i].ToUtcDateTime(), starts[i + 1].ToUtcDateTime(), population, zone);
            })
            .ToList();
        return trend;
    }

    private TimeInRangeTrendBucket Bucket(
        DateOnly firstDay, DateOnly lastDay, DateOnly today,
        List<SensorGlucose> readings, DateTime startUtc, DateTime endUtc, DiabetesPopulation population, TimeZoneInfo zone)
    {
        var bucket = new TimeInRangeTrendBucket { FirstDay = firstDay, LastDay = lastDay, IsInProgress = lastDay >= today };

        var figures = statisticsService.AnalyzeGlucoseFigures(
            readings, StatisticsService.WindowDays(startUtc, endUtc), startUtc, endUtc, population, zone);
        if (figures.BasicStats.Count == 0)
            return bucket;

        bucket.CoveragePercent = figures.DataQuality.CgmActivePercent;
        bucket.IsLowCoverage = bucket.CoveragePercent < DataSufficiencyAssessment.MinimumCompleteness;
        bucket.TimeInRange = figures.TimeInRange.Percentages;
        bucket.CoefficientOfVariation = figures.GlycemicVariability?.CoefficientOfVariation;
        bucket.StandardDeviation = figures.GlycemicVariability?.StandardDeviation;
        return bucket;
    }

    /// <summary>
    /// The first day of each bucket, oldest first, and of the one after the last. The last bucket holds
    /// <paramref name="today"/>. The first is the earliest that starts within the period, so no bucket is cut at the
    /// period's start.
    /// </summary>
    internal static IReadOnlyList<DateOnly> FirstDays(
        TrendPeriod period, TrendBucketSize size, DateOnly today, DayOfWeek firstDayOfWeek)
    {
        var earliest = (period switch
        {
            TrendPeriod.SixWeeks => today.AddDays(-42),
            TrendPeriod.ThreeMonths => today.AddMonths(-3),
            TrendPeriod.SixMonths => today.AddMonths(-6),
            TrendPeriod.TwelveMonths => today.AddMonths(-12),
            _ => throw new ArgumentOutOfRangeException(nameof(period), period, null),
        }).AddDays(1);

        var days = new List<DateOnly>();
        var next = size switch
        {
            TrendBucketSize.Day => earliest,
            TrendBucketSize.Week => earliest.AddDays(((int)firstDayOfWeek - (int)earliest.DayOfWeek + 7) % 7),
            TrendBucketSize.Month => earliest.Day == 1 ? earliest : new DateOnly(earliest.Year, earliest.Month, 1).AddMonths(1),
            _ => throw new ArgumentOutOfRangeException(nameof(size), size, null),
        };
        while (next <= today)
        {
            days.Add(next);
            next = size switch
            {
                TrendBucketSize.Day => next.AddDays(1),
                TrendBucketSize.Week => next.AddDays(7),
                _ => next.AddMonths(1),
            };
        }
        days.Add(next);
        return days;
    }

    /// <summary>The index of the last of <paramref name="starts"/> not after <paramref name="mills"/>.</summary>
    private static int BucketOf(long mills, List<long> starts)
    {
        var at = starts.BinarySearch(mills);
        return at >= 0 ? at : ~at - 1;
    }
}
