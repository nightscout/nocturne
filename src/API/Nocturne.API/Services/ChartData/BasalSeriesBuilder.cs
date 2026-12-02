using Microsoft.Extensions.Logging;
using Nocturne.API.Helpers;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ChartData;

/// <summary>
/// Builds basal delivery series from TempBasal records and profile-inferred rates.
/// TempBasal records are the v4 source of truth for pump-confirmed basal delivery.
/// Gaps in TempBasal coverage are filled from <see cref="ScheduledBasal"/>, stepping
/// at its exact boundaries; when no TempBasal records exist the entire series is
/// inferred from it. Time no schedule covers gets no point of its own. The series is a step
/// series, so the last point holds until the next one: a stretch with no schedule after a point
/// shows that point's rate, and the series has no way to mark the gap.
/// </summary>
internal sealed class BasalSeriesBuilder(
    IBasalSegmentService basalSegmentService,
    ILogger<BasalSeriesBuilder> logger
) : IBasalSeriesBuilder
{
    public async Task<List<BasalPoint>> BuildAsync(
        List<TempBasal> tempBasals,
        long startTime,
        long endTime,
        IReadOnlyList<ScaleFactorInterval> overrides,
        CancellationToken ct = default
    )
    {
        var series = new List<BasalPoint>();
        var sorted = tempBasals.OrderBy(tb => tb.StartMills).ToList();

        logger.LogDebug("Building basal series from {Count} TempBasal records", sorted.Count);

        var scheduled = new ScheduledBasal(
            await basalSegmentService.GetSegmentsAsync(startTime, endTime, ct).ToListAsync(ct),
            overrides);
        var segments = scheduled.Segments([]);
        var cursor = 0;

        if (sorted.Count == 0)
            return FillFromSchedule(segments, ref cursor, startTime, endTime);

        long currentTime = startTime;

        foreach (var tb in sorted)
        {
            var tbStart = tb.StartMills;
            var tbEnd = tb.EndMills!.Value;

            if (tbEnd < startTime || tbStart > endTime)
                continue;

            tbStart = Math.Max(tbStart, startTime);
            tbEnd = Math.Min(tbEnd, endTime);

            if (tbStart > currentTime)
                series.AddRange(FillFromSchedule(segments, ref cursor, currentTime, tbStart));

            // A relative temp of unknown rate still cancels the temp before it; the schedule shows
            if (tb.Origin != TempBasalOrigin.Suspended && tb.Rate is null)
            {
                series.AddRange(FillFromSchedule(segments, ref cursor, tbStart, tbEnd));
                currentTime = tbEnd;
                continue;
            }

            var origin = MapTempBasalOrigin(tb.Origin);

            series.Add(
                new BasalPoint
                {
                    Timestamp = tbStart,
                    Rate = origin == BasalDeliveryOrigin.Suspended ? 0 : tb.Rate!.Value,
                    ScheduledRate = scheduled.Under(tb, tbStart),
                    Origin = origin,
                    FillColor = ChartColorMapper.FillFromBasalOrigin(origin),
                    StrokeColor = ChartColorMapper.StrokeFromBasalOrigin(origin),
                }
            );

            currentTime = tbEnd;
        }

        if (currentTime < endTime)
            series.AddRange(FillFromSchedule(segments, ref cursor, currentTime, endTime));

        return series;
    }

    private static List<BasalPoint> FillFromSchedule(
        IReadOnlyList<RateSegment> segments,
        ref int cursor,
        long startTime,
        long endTime
    )
    {
        var series = new List<BasalPoint>();

        if (startTime >= endTime)
            return series;

        double? prevRate = null;

        for (
            var i = SegmentIndexAt(segments, ref cursor, startTime);
            i < segments.Count && segments[i].Start < endTime;
            i++
        )
        {
            var segment = segments[i];
            if (segment.End <= startTime)
                continue;

            var rate = segment.Rate;
            if (prevRate == null || Math.Abs(rate - prevRate.Value) > 0.001)
            {
                series.Add(
                    new BasalPoint
                    {
                        Timestamp = Math.Max(startTime, segment.Start),
                        Rate = rate,
                        ScheduledRate = rate,
                        Origin = BasalDeliveryOrigin.Inferred,
                        FillColor = ChartColorMapper.FillFromBasalOrigin(BasalDeliveryOrigin.Inferred),
                        StrokeColor = ChartColorMapper.StrokeFromBasalOrigin(BasalDeliveryOrigin.Inferred),
                    }
                );
                prevRate = rate;
            }
        }

        return series;
    }

    /// <summary>
    /// Index of the segment covering <paramref name="mills"/>, or the nearest one when none does.
    /// The cursor only moves as far as the instant needs, so ordered lookups walk the list once.
    /// </summary>
    private static int SegmentIndexAt(IReadOnlyList<RateSegment> segments, ref int cursor, long mills)
    {
        while (cursor > 0 && segments[cursor].Start > mills)
            cursor--;
        while (cursor < segments.Count - 1 && segments[cursor].End <= mills)
            cursor++;
        return cursor;
    }

    /// <summary>
    /// Maps a TempBasalOrigin enum value to the corresponding BasalDeliveryOrigin enum value.
    /// Both enums have identical members (Algorithm, Scheduled, Manual, Suspended, Inferred).
    /// </summary>
    internal static BasalDeliveryOrigin MapTempBasalOrigin(TempBasalOrigin origin) =>
        origin switch
        {
            TempBasalOrigin.Algorithm => BasalDeliveryOrigin.Algorithm,
            TempBasalOrigin.Scheduled => BasalDeliveryOrigin.Scheduled,
            TempBasalOrigin.Manual => BasalDeliveryOrigin.Manual,
            TempBasalOrigin.Suspended => BasalDeliveryOrigin.Suspended,
            TempBasalOrigin.Inferred => BasalDeliveryOrigin.Inferred,
            _ => BasalDeliveryOrigin.Scheduled,
        };
}
