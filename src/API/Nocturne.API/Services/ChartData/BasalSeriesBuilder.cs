using Microsoft.Extensions.Logging;
using Nocturne.API.Helpers;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Multitenancy;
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
/// inferred from it. The series is a step series, so a point holds until the next one: time that
/// neither covers starts with a point of no rate (<see cref="BasalDeliveryOrigin.Unknown"/>). Where a hidden temp basal
/// may have run (<see cref="VisibleHistory.BasalReadableFrom"/>), the points have that origin and the scheduled rate only.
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
        long? visibleFrom,
        CancellationToken ct = default
    )
    {
        var series = new List<BasalPoint>();
        var sorted = tempBasals.OrderBy(tb => tb.StartMills).ToList();

        logger.LogDebug("Building basal series from {Count} TempBasal records", sorted.Count);

        var scheduled = new ScheduledBasal(
            await basalSegmentService.GetSegmentsAsync(ScheduledBasal.ReadStart(sorted, startTime), endTime, ct).ToListAsync(ct),
            overrides);
        var segments = scheduled.Segments([]);
        var readableFrom = VisibleHistory.BasalReadableFrom(visibleFrom);
        var cursor = 0;

        if (sorted.Count == 0)
        {
            FillFromSchedule(series, segments, ref cursor, readableFrom, startTime, endTime);
            return series;
        }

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
                FillFromSchedule(series, segments, ref cursor, readableFrom, currentTime, tbStart);

            // A relative temp of unknown rate still cancels the temp before it: the schedule shows, or
            // no rate where there is none
            if (tb.DeliveredRate() is not { } delivered)
            {
                FillFromSchedule(series, segments, ref cursor, readableFrom, tbStart, tbEnd);
                currentTime = tbEnd;
                continue;
            }

            var under = scheduled.Under(tb, tbStart);
            var point = PointOf(
                tbStart, delivered, under, tb.Origin.ToDeliveryOrigin(),
                under is null ? tb.KnownBolusRate : tb.ExtendedBolusRate, tb.Beside?.Temp.Origin.ToDeliveryOrigin());
            point.IsMomentary = tb.IsMomentary;
            point.Drawn = DrawnOf(tb);
            series.Add(point);

            currentTime = tbEnd;
        }

        if (currentTime < endTime)
            FillFromSchedule(series, segments, ref cursor, readableFrom, currentTime, endTime);

        return series;
    }

    /// <summary>
    /// <paramref name="series"/> as <paramref name="reader"/> is served it. A share is served no scheduled rate, though the
    /// record of a temp basal can hold one and the schedule divides an extended bolus (<see cref="IExtendedBolusSchedule"/>).
    /// </summary>
    internal static List<BasalPoint> ServedTo(ICategoryReadContext reader, List<BasalPoint> series)
    {
        if (reader.IsShare)
            series.ForEach(point => point.ScheduledRate = null);
        return series;
    }

    /// <summary>
    /// The schedule's steps over <c>[startTime, endTime)</c>, with a gap point where no segment covers it. Before
    /// <paramref name="readableFrom"/> they say what was scheduled, not what was delivered.
    /// </summary>
    private static void FillFromSchedule(
        List<BasalPoint> series,
        IReadOnlyList<RateSegment> segments,
        ref int cursor,
        long readableFrom,
        long startTime,
        long endTime
    )
    {
        if (startTime >= endTime)
            return;

        if (startTime < readableFrom && readableFrom < endTime)
        {
            FillFromSchedule(series, segments, ref cursor, readableFrom, startTime, readableFrom);
            startTime = readableFrom;
        }

        var delivered = startTime >= readableFrom;

        double? prevRate = null;
        var coveredTo = startTime;

        for (
            var i = SegmentIndexAt(segments, ref cursor, startTime);
            i < segments.Count && segments[i].Start < endTime;
            i++
        )
        {
            var segment = segments[i];
            if (segment.End <= startTime)
                continue;

            if (segment.Start > coveredTo)
            {
                AddGap(series, coveredTo);
                prevRate = null;
            }

            var rate = segment.Rate;
            if (prevRate == null || Math.Abs(rate - prevRate.Value) > 0.001)
            {
                series.Add(PointOf(Math.Max(startTime, segment.Start), delivered ? rate : null, rate,
                    delivered ? BasalDeliveryOrigin.Inferred : BasalDeliveryOrigin.Unknown));
                prevRate = rate;
            }
            coveredTo = segment.End;
        }

        if (coveredTo < endTime)
            AddGap(series, coveredTo);
    }

    private static void AddGap(List<BasalPoint> series, long start)
    {
        if (series is [.., { Origin: BasalDeliveryOrigin.Unknown, ScheduledRate: null } last] && last.Timestamp <= start)
            return;
        series.Add(PointOf(start, rate: null, scheduledRate: null, BasalDeliveryOrigin.Unknown));
    }

    private static BasalPoint PointOf(long timestamp, double? rate, double? scheduledRate, BasalDeliveryOrigin origin, double? extendedBolusRate = null,
        BasalDeliveryOrigin? besideOrigin = null)
    {
        var bolus = new BasalPiece(timestamp, timestamp, rate, scheduledRate, NetInsulinAboveSchedule.OriginOf(origin), extendedBolusRate).Bolus;
        // An extended bolus with nothing above a known schedule counts as basal, so it is drawn as a temp basal
        var drawnAs = origin == BasalDeliveryOrigin.ExtendedBolus && bolus == 0 ? BasalDeliveryOrigin.Manual : origin;
        return new()
        {
            Timestamp = timestamp,
            Rate = rate,
            ScheduledRate = scheduledRate,
            ExtendedBolusRate = bolus > 0 ? bolus : null,
            Origin = origin,
            BesideOrigin = besideOrigin,
            FillColor = ChartColorMapper.FillFromBasalOrigin(drawnAs),
            StrokeColor = ChartColorMapper.StrokeFromBasalOrigin(drawnAs),
        };
    }

    /// <summary>How <paramref name="tb"/> is drawn where a bolus counts a part of it, else <c>null</c>.</summary>
    internal static CountedBolusDrawingDto? DrawnOf(TempBasal tb) =>
        tb is not { CountedByBolus: var (bolus, extended), Rate: { } scheduled }
            ? null
            : new()
            {
                Rate = scheduled + extended,
                ExtendedBolusRate = extended,
                Origin = BasalDeliveryOrigin.ExtendedBolus,
                FillColor = ChartColorMapper.FillFromBasalOrigin(BasalDeliveryOrigin.ExtendedBolus),
                StrokeColor = ChartColorMapper.StrokeFromBasalOrigin(BasalDeliveryOrigin.ExtendedBolus),
                CountedByBolus = new()
                {
                    TreatmentId = Analytics.ChartDataService.BolusMarkerId(bolus),
                    Time = bolus.Mills,
                    Insulin = bolus.Insulin,
                },
            };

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
}
