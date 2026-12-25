using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Profiles;

/// <summary>The canonical sensor glucose the profile history is read beside.</summary>
public sealed class ProfileHistoryGlucoseReader(
    ISensorGlucoseRepository sensorGlucose,
    IStatisticsService statistics)
{
    /// <summary>
    /// [<paramref name="fromMs"/>, <paramref name="toMs"/>) in <paramref name="buckets"/> equal buckets,
    /// oldest first. A bucket without readings is left out.
    /// </summary>
    /// <remarks>
    /// A bucket starts a run where <see cref="GlucoseGaps.StartsAcrossBuckets"/> says its first reading
    /// does, so in a long window an hour without readings is no break where the buckets are longer than
    /// an hour. The readings before the window are not looked at,
    /// so the first bucket never starts a run, for a history-clamped reader either.
    /// </remarks>
    public async Task<GlucoseTrace> GetTraceAsync(long fromMs, long toMs, int buckets, CancellationToken ct)
    {
        if (toMs <= fromMs || buckets <= 0)
            return new GlucoseTrace();

        var width = Math.Max(1, (toMs - fromMs) / buckets);
        var readings = await ReadAsync(fromMs, toMs, ct);
        if (readings.Count == 0)
            return new GlucoseTrace();

        var runs = GlucoseGaps.Mark(readings);
        var starts = GlucoseGaps.StartsAcrossBuckets(readings, runs, width);
        List<GlucoseTracePoint> points =
        [
            .. readings
                .Select((r, i) => (r.Mills, r.Mgdl, r.OutsideSensorRange, AfterGap: starts[i]))
                .GroupBy(r => Math.Min((r.Mills - fromMs) / width, buckets - 1))
                .OrderBy(g => g.Key)
                .Select(g => new GlucoseTracePoint
                {
                    Mills = fromMs + g.Key * width + width / 2,
                    Average = ScaledRounding.Round(g.Average(r => r.Mgdl), 1),
                    Min = g.Min(r => r.Mgdl),
                    Max = g.Max(r => r.Mgdl),
                    StartsRun = g.First().AfterGap,
                    OutsideSensorRange = g.All(r => r.OutsideSensorRange == g.First().OutsideSensorRange) ? g.First().OutsideSensorRange : null,
                    IsEstimate = g.Any(r => r.OutsideSensorRange is not null),
                }),
        ];

        return new GlucoseTrace { Points = points, ShortestGapMinutes = ShortestGap(readings, runs, width) };
    }

    /// <summary><see cref="GlucoseTrace.ShortestGapMinutes"/> for buckets of <paramref name="width"/> milliseconds.</summary>
    /// <remarks>
    /// Each stretch is judged by its own sensor's limit, so an interval longer than a bucket is no gap where
    /// a slower sensor missed a reading. The length named is past the longest such interval.
    /// </remarks>
    private static int? ShortestGap(List<SensorGlucose> readings, GlucoseRuns runs, long width)
    {
        const double minute = TimeSpan.MillisecondsPerMinute;
        if (!(width / minute - runs.ShortestLimitMinutes >= 1))
            return null;

        var longestUnmarked = Enumerable.Range(1, readings.Count - 1)
            .Where(i => !runs.Starts[i])
            .Select(i => readings[i].Mills - readings[i - 1].Mills)
            .DefaultIfEmpty()
            .Max();
        return RoundUpToUnit(longestUnmarked >= width ? Math.Floor(longestUnmarked / minute) + 1 : width / minute);
    }

    private static int RoundUpToUnit(double minutes)
    {
        const int hour = 60;
        const int day = 24 * hour;
        var unit = minutes < hour ? 1 : minutes < day ? hour : day;
        return (int)Math.Ceiling(minutes / unit) * unit;
    }

    /// <summary>
    /// The glucose of <paramref name="windowMs"/> before <paramref name="atMs"/> and of the same length
    /// after it, the later window ending at <paramref name="nowMs"/> at the latest.
    /// </summary>
    public async Task<GlucoseAroundChange> GetAroundAsync(long atMs, long windowMs, long nowMs, CancellationToken ct) => new()
    {
        Before = await SummaryAsync(atMs - windowMs, atMs, ct),
        After = await SummaryAsync(atMs, Math.Max(atMs, Math.Min(atMs + windowMs, nowMs)), ct),
    };

    private async Task<GlucoseWindowSummary> SummaryAsync(long fromMs, long toMs, CancellationToken ct)
    {
        var readings = toMs > fromMs ? await ReadAsync(fromMs, toMs, ct) : [];
        var timeInRange = readings.Count > 0 ? statistics.CalculateTimeInRange(readings) : null;
        return new GlucoseWindowSummary
        {
            StartMills = fromMs,
            EndMills = toMs,
            Readings = readings.Count,
            Average = readings.Count > 0 ? ScaledRounding.Round(readings.Average(r => r.Mgdl), 1) : null,
            TimeInRange = timeInRange is null ? null : ScaledRounding.Round(timeInRange.Percentages.Target, 1),
            OutsideSensorRange = timeInRange?.OutsideSensorRange,
        };
    }

    private async Task<List<SensorGlucose>> ReadAsync(long fromMs, long toMs, CancellationToken ct) =>
    [
        .. (await sensorGlucose.GetForAnalyticsAsync(
                DateTimeOffset.FromUnixTimeMilliseconds(fromMs).UtcDateTime,
                DateTimeOffset.FromUnixTimeMilliseconds(toMs).UtcDateTime,
                null, null, int.MaxValue, descending: false, ct: ct, streams: GlucoseStreams.Canonical))
            .Where(g => g.Mills >= fromMs && g.Mills < toMs),
    ];
}
