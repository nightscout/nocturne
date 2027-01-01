using System.Security.Cryptography;
using System.Text;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.API.Services.Caching;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ChartData.Stages;

/// <summary>
/// Chart data pipeline stage that computes IOB/COB time series and the basal delivery series.
/// </summary>
/// <remarks>
/// <para>
/// The series itself, and its preference for device-reported values, is <see cref="IobCobSeries"/>.
/// The scheduled basal its net basal IOB is read against comes from <see cref="IBasalSegmentService"/>,
/// as live IOB's does.
/// </para>
/// <para>
/// Results are cached in the local tier of <see cref="ITenantCache"/> for one minute. The cache
/// key is a 64-bit SHA-256 prefix of every input the series depends on (treatments, temp basals,
/// APS snapshots, overrides, the scheduled basal and the contents of every therapy segment) combined
/// with the rounded time boundaries and interval.
/// </para>
/// <para>
/// Basal series construction is delegated to <see cref="IBasalSeriesBuilder"/>, which uses
/// v4 <see cref="TempBasal"/> records as the source of truth and fills any gaps with
/// <see cref="ScheduledBasal"/> at its exact boundaries. When no TempBasal records
/// exist the entire series is inferred from it. The y-axis maximum is <see cref="BasalAxis.MaxRate"/>.
/// </para>
/// <para>
/// The IOB and COB axis maximums are the highest values in the series, and the IOB minimum the lowest,
/// never above 0. The chart pads them.
/// </para>
/// </remarks>
/// <seealso cref="IChartDataStage"/>
/// <seealso cref="ChartDataContext"/>
internal sealed class IobCobComputeStage(
    IIobCalculator iobCalculator,
    ICobCalculator cobCalculator,
    IBasalSeriesBuilder basalSeriesBuilder,
    ITherapyTimelineResolver therapyTimelineResolver,
    IBasalSegmentService basalSegments,
    ITenantCache cache,
    ICategoryReadContext readContext,
    ILogger<IobCobComputeStage> logger
) : IChartDataStage
{
    private static readonly TimeSpan IobCobCacheExpiration = TimeSpan.FromMinutes(1);

    public async Task<ChartDataContext> ExecuteAsync(ChartDataContext context, CancellationToken cancellationToken)
    {
        var bolusList = context.BolusList.ToList();
        var carbIntakeList = context.CarbIntakeList.ToList();
        var tempBasalList = context.TempBasalList.ToList();
        var startTime = context.StartTime;
        var endTime = context.EndTime;
        var intervalMinutes = context.IntervalMinutes;

        var window = context.SeriesWindow;
        var timeline = await therapyTimelineResolver.BuildAsync(window.TherapyStart, window.TimelineEnd, ct: cancellationToken);
        var schedule = await basalSegments.GetSegmentsAsync(window.TherapyStart, window.ScheduleEnd, cancellationToken)
            .ToListAsync(cancellationToken);

        var (iobSeries, cobSeries, minIob, maxIob, maxCob, cobMissingSettings, iobMissingSettings) = BuildIobCobSeries(
            bolusList, carbIntakeList, startTime, endTime, context.NowMills, intervalMinutes,
            tempBasalList, context.Suspensions, timeline, schedule, context.Overrides, context.ApsSnapshotList, context.PumpIobPointList, cancellationToken
        );

        var basalSeries = BasalSeriesBuilder.ServedTo(readContext, await basalSeriesBuilder.BuildAsync(
            context.DisplayTempBasals.ToList(),
            startTime,
            endTime,
            context.Overrides,
            readContext.HistoryVisibleFrom(context.NowMills),
            cancellationToken
        ));

        return context with
        {
            IobSeries = iobSeries,
            CobSeries = cobSeries,
            MinIob = minIob,
            MaxIob = maxIob,
            MaxCob = maxCob,
            CobMissingSettings = cobMissingSettings,
            IobMissingSettings = iobMissingSettings,
            BasalSeries = basalSeries,
            MaxBasalRate = BasalAxis.MaxRate(basalSeries),
        };
    }

    internal (
        List<TimeSeriesPoint> iobSeries,
        List<TimeSeriesPoint> cobSeries,
        double minIob,
        double maxIob,
        double maxCob,
        IReadOnlyList<MissingTherapySetting>? cobMissingSettings,
        IReadOnlyList<MissingTherapySetting>? iobMissingSettings
    ) BuildIobCobSeries(
        List<Bolus> boluses,
        List<CarbIntake> carbIntakes,
        long startTime,
        long endTime,
        long nowMills,
        int intervalMinutes,
        List<TempBasal>? tempBasals,
        PumpSuspensions suspensions,
        TherapyTimeline timeline,
        IReadOnlyList<BasalSegment> schedule,
        IReadOnlyList<ScaleFactorInterval> overrides,
        IReadOnlyList<ApsIobCobPoint>? apsSnapshots = null,
        IReadOnlyList<PumpIobPoint>? pumpIobPoints = null,
        CancellationToken ct = default
    )
    {
        var cacheKey = GenerateIobCobCacheKey(
            boluses, carbIntakes, startTime, endTime, nowMills, intervalMinutes, timeline, schedule, overrides, tempBasals, suspensions, apsSnapshots, pumpIobPoints);

        if (
            cache.TryGetLocal(
                cacheKey,
                out (
                    List<TimeSeriesPoint> iob,
                    List<TimeSeriesPoint> cob,
                    double minIob,
                    double maxIob,
                    double maxCob,
                    IReadOnlyList<MissingTherapySetting>? cobMissingSettings,
                    IReadOnlyList<MissingTherapySetting>? iobMissingSettings
                ) cached
            )
        )
        {
            logger.LogDebug("IOB/COB cache hit for range {Start}-{End}", startTime, endTime);
            return cached;
        }

        logger.LogDebug(
            "IOB/COB cache miss, computing for range {Start}-{End}",
            startTime,
            endTime
        );

        var ticks = IobCobSeries.Build(
            iobCalculator, cobCalculator, boluses, carbIntakes, tempBasals, suspensions, timeline,
            new ScheduledBasal(schedule, overrides),
            DeviceReadings.Of(apsSnapshots, pumpIobPoints),
            startTime, endTime, nowMills, intervalMinutes * 60 * 1000L, ct,
            readContext.HistoryVisibleFrom(nowMills));

        var iobSeries = new List<TimeSeriesPoint>(ticks.Count);
        var cobSeries = new List<TimeSeriesPoint>(ticks.Count);
        double minIob = 0,
            maxIob = 0,
            maxCob = 0;
        var missing = new SortedSet<MissingTherapySetting>();
        foreach (var tick in ticks)
        {
            iobSeries.Add(new TimeSeriesPoint
            {
                Timestamp = tick.Mills,
                Value = tick.Iob,
                ExtendedBolusCountedWhole = tick.ExtendedBolusCountedWhole,
            });
            cobSeries.Add(new TimeSeriesPoint { Timestamp = tick.Mills, Value = tick.Cob });
            missing.UnionWith(tick.CobMissingSettings ?? []);
            if (tick.Iob > maxIob)
                maxIob = tick.Iob.Value;
            if (tick.Iob < minIob)
                minIob = tick.Iob.Value;
            if (tick.Cob > maxCob)
                maxCob = tick.Cob.Value;
        }

        IReadOnlyList<MissingTherapySetting>? cobMissingSettings = missing.Count > 0 ? [.. missing] : null;
        IReadOnlyList<MissingTherapySetting>? iobMissingSettings =
            ticks.Any(tick => tick is { Iob: null, IobNeedsHiddenHistory: false }) ? [MissingTherapySetting.InsulinActionTime] : null;
        var result = (iobSeries, cobSeries, minIob, maxIob, maxCob, cobMissingSettings, iobMissingSettings);
        cache.SetLocal(cacheKey, result, IobCobCacheExpiration);

        return result;
    }

    /// <summary>
    /// Generate a cache key for IOB/COB calculations from a SHA-256 fingerprint of every input the
    /// series depends on and the rounded time range.
    /// </summary>
    /// <remarks>
    /// The therapy part covers each segment's whole snapshot, the boundaries between segments and
    /// every scheduled basal segment, not the values at the ticks: the calculation also reads them
    /// between ticks, e.g. the longest DIA over the window and the scheduled basal rate under every chunk of a
    /// temp basal.
    /// </remarks>
    private static string GenerateIobCobCacheKey(
        List<Bolus> boluses,
        List<CarbIntake> carbIntakes,
        long startTime,
        long endTime,
        long nowMills,
        int intervalMinutes,
        TherapyTimeline timeline,
        IReadOnlyList<BasalSegment> schedule,
        IReadOnlyList<ScaleFactorInterval> overrides,
        List<TempBasal>? tempBasals,
        PumpSuspensions suspensions,
        IReadOnlyList<ApsIobCobPoint>? apsSnapshots = null,
        IReadOnlyList<PumpIobPoint>? pumpIobPoints = null
    )
    {
        // The ticks run from startTime, not from the epoch, so the key holds the exact start, the last
        // tick, and the tick now falls in: now stops running temps and marks the live tick, and past
        // the last tick's slot it changes nothing.
        long intervalMs = intervalMinutes * 60 * 1000;
        long TickHolding(long mills) =>
            startTime + (long)Math.Floor((mills - startTime) / (double)intervalMs) * intervalMs;
        var lastTick = TickHolding(endTime);
        var nowTick = TickHolding(Math.Min(nowMills, lastTick + intervalMs));

        // Hash individual data for a collision-resistant fingerprint
        var sb = new StringBuilder();
        foreach (var b in boluses.Where(b => b.Insulin > 0))
        {
            sb.Append(b.Mills).Append(':').Append(b.Insulin).Append(':')
                .Append(BolusDelivery.Of(b)).Append(':')
                .Append(BolusDelivery.LatestEnd(b)).Append(':');
            AppendInsulinContext(sb, b.InsulinContext);
            sb.Append('|');
        }
        foreach (var c in carbIntakes.Where(c => c.Carbs > 0))
        {
            sb.Append(c.Mills).Append(':').Append(c.Carbs).Append(':')
                .Append(c.AbsorptionTime?.ToString() ?? "~").Append('|');
        }

        // Temp basals: what each delivers, and what StatisticsService.ClipOverlappingTempBasals
        // reads to choose between streams.
        if (tempBasals != null)
        {
            foreach (var tb in tempBasals)
            {
                sb.Append(tb.StartMills)
                    .Append(':')
                    .Append(tb.DeliveredRate()?.ToString() ?? "~")
                    .Append(':')
                    .Append(tb.EndMills?.ToString() ?? "~")
                    .Append(':')
                    .Append(tb.Origin)
                    .Append(':')
                    .Append(tb.ScheduledRate?.ToString() ?? "~")
                    .Append(':')
                    .Append(tb.ExtendedBolusRate?.ToString() ?? "~")
                    .Append(':');
                AppendInsulinContext(sb, tb.InsulinContext);
                sb.Append(':')
                    .Append(tb.DeviceId?.ToString() ?? "~")
                    .Append(':')
                    .Append(tb.Device ?? "~")
                    .Append(':')
                    .Append(tb.OriginEvidence?.ToString() ?? "~")
                    .Append(':')
                    .Append(tb.ApsSnapshotId?.ToString() ?? "~")
                    .Append(':')
                    .Append(tb.App ?? "~")
                    .Append('|');
            }
        }

        sb.Append('#');
        foreach (var s in suspensions.Until(nowTick + intervalMs))
            sb.Append(s.Id).Append(':').Append(s.StartMills).Append(':').Append(s.EndMills).Append('|');

        // Include APS snapshot data in cache key — a new snapshot changes the series. Null and 0
        // fingerprint differently ("~" vs "0"): null falls back to computed while 0 is a device
        // value, and sync-id upserts can flip one to the other without changing the timestamp.
        if (apsSnapshots != null)
        {
            foreach (var s in apsSnapshots)
            {
                sb.Append(s.Timestamp.Ticks)
                    .Append(':')
                    .Append(s.Iob?.ToString() ?? "~")
                    .Append(':')
                    .Append(s.Cob?.ToString() ?? "~")
                    .Append(':');
                if (ApsStoredColumns.DeviceCob(s.Cob, s.Timestamp.ToMills(), s.CobFacts) is { } deviceCob)
                    sb.Append(deviceCob.Cob).Append('@').Append(deviceCob.Mills);
                else
                    sb.Append('~');
                sb.Append(':')
                    .Append(s.IobMills?.ToString() ?? "~")
                    .Append(':')
                    .Append(s.CorrelationId?.ToString() ?? "~")
                    .Append(':')
                    .Append(s.CobFacts.Algorithm)
                    .Append('|');
            }
        }
        sb.Append('#');
        foreach (var o in overrides)
            sb.Append(o.Start).Append(':').Append(o.End).Append(':').Append(o.Factor).Append('|');
        sb.Append('#');
        if (pumpIobPoints != null)
        {
            foreach (var p in pumpIobPoints)
            {
                sb.Append(p.Timestamp.Ticks)
                    .Append(':')
                    .Append(p.Iob?.ToString() ?? "~")
                    .Append(':')
                    .Append(p.BolusIob?.ToString() ?? "~")
                    .Append(':')
                    .Append(p.CorrelationId?.ToString() ?? "~")
                    .Append('|');
            }
        }

        var segments = timeline.Segments;
        for (var i = 0; i < segments.Count; i++)
        {
            if (i > 0)
                sb.Append('@').Append(segments[i].StartMills).Append(':');
            segments[i].Snapshot.AppendFingerprint(sb);
        }
        sb.Append('#');
        foreach (var b in schedule)
            sb.Append(b.StartMills).Append(':').Append(b.EndMills).Append(':').Append(b.UnitsPerHour).Append('|');

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[
            ..16
        ]; // First 16 hex chars (64 bits) is sufficient

        return $"iobcob:{hash}:{startTime}:{lastTick}:{nowTick}:{intervalMinutes}";
    }

    private static void AppendInsulinContext(StringBuilder sb, TreatmentInsulinContext? context)
    {
        if (context is null)
            sb.Append('~');
        else
            sb.Append(context.Dia).Append('/').Append(context.Peak);
    }

}
