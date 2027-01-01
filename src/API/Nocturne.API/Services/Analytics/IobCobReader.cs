using Nocturne.API.Services.Caching;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <inheritdoc cref="IIobCobReader"/>
/// <remarks>
/// A live reading is held in the local tier of <see cref="ITenantCache"/> for a minute, so a
/// history-clamped reader, which has no cache partition, always computes it. It is keyed by the
/// scope's <see cref="ScheduleConvention.Reading"/>, which the scheduled basal and sensitivity it
/// reads depend on. A reading at a past
/// instant (replay, a requested time) is never cached: the key names only the present. A series is
/// never cached.
/// </remarks>
public sealed class IobCobReader(
    IIobCalculator iobCalculator,
    ICobCalculator cobCalculator,
    IBolusRepository bolusRepository,
    ITempBasalRepository tempBasalRepository,
    ICarbIntakeRepository carbIntakeRepository,
    ITherapyTimelineResolver therapyTimelineResolver,
    IBasalSegmentService basalSegments,
    IExtendedBolusSchedule extendedBolusSchedule,
    IStateSpanRepository stateSpanRepository,
    IApsSnapshotRepository apsSnapshotRepository,
    IPumpSnapshotRepository pumpSnapshotRepository,
    ITenantCache cache,
    ScheduleConvention convention,
    ICategoryReadContext readContext,
    TimeProvider timeProvider,
    ILogger<IobCobReader> logger
) : IIobCobReader, IIobCobSeriesReader
{
    private static readonly TimeSpan LiveCacheDuration = TimeSpan.FromMinutes(1);
    private string LiveCacheKey => $"iobcob:current:{convention.Reading}";

    /// <inheritdoc />
    public async Task<IobCobInputs> ReadInputsAsync(long at, CancellationToken ct = default)
    {
        var to = at.ToUtcDateTime();
        var insulinFrom = to.AddHours(-IIobCobReader.InsulinLookbackHours);

        var boluses = await bolusRepository.ReadActingAsync(insulinFrom, to, IobCobSeriesWindow.MinimumTreatmentLimit, descending: false, ct);
        var copies = await ReadTempBasalsAsync(insulinFrom, to, ct);
        var suspensions = await StatisticsService.ReadPumpSuspensionsAsync(
            stateSpanRepository, tempBasalRepository, bolusRepository, pumpSnapshotRepository, insulinFrom, to, ct);
        var carbIntakes = await carbIntakeRepository.GetAsync(
            from: to.AddHours(-IIobCobReader.CarbLookbackHours), to: to, device: null, source: null,
            limit: IobCobSeriesWindow.MinimumTreatmentLimit, offset: 0, descending: false, ct: ct);

        var inputs = new IobCobInputs(copies.Split(boluses), copies.TempBasals, carbIntakes.ToList(), suspensions);
        return readContext.HistoryVisibleFrom(timeProvider.GetUtcNow().ToUnixTimeMilliseconds()) is { } edge
            ? await MarkHiddenAsync(inputs, edge, at, ct)
            : inputs;
    }

    private async Task<IobCobInputs> MarkHiddenAsync(IobCobInputs inputs, long edge, long at, CancellationToken ct)
    {
        var timeline = await therapyTimelineResolver.BuildAsync(at, at + 1, ct: ct);
        var readableFrom = VisibleHistory.InsulinReadableFrom(edge, IobCobSeries.LongestDiaMs(
            inputs.Boluses.Select(b => b.InsulinContext).Concat(inputs.TempBasals.Select(t => t.InsulinContext)), timeline, at, at));
        var before = at < readableFrom ? [] : inputs.CarbIntakes.Where(c => c.Mills < readableFrom).ToList();
        var onBoard = before.Count > 0 ? await CobOfAsync(before) : 0;
        return inputs with
        {
            LacksHiddenInsulin = at < readableFrom,
            LacksHiddenCarbs = !VisibleHistory.CarbsReadableAt(at, readableFrom, inputs.CarbIntakes, _ => onBoard),
        };

        async Task<double?> CobOfAsync(List<CarbIntake> intakes)
        {
            try
            {
                return (await cobCalculator.CalculateFromTreatmentsAsync(
                    intakes, inputs.Boluses, inputs.TempBasals, inputs.Suspensions, at, ct: ct))?.Cob;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "COB calculation failed at {At}; carbs on board stay unknown", at);
                return null;
            }
        }
    }

    private async Task<ExtendedBolusCopies> ReadTempBasalsAsync(DateTime insulinFrom, DateTime to, CancellationToken ct) =>
        await ExtendedBolusCopies.ReadAsync(
            await tempBasalRepository.GetAsync(
                from: StatisticsService.TempBasalReadStart(insulinFrom), to: to, device: null, source: null,
                limit: ChartDataService.TempBasalQueryLimit, offset: 0, descending: false, ct: ct),
            bolusRepository, extendedBolusSchedule, null, to, ct);

    /// <inheritdoc />
    public Task<IobCobReading> ReadTotalAsync(long at, bool live, CancellationToken ct = default) =>
        live
            ? cache.GetOrCreateLocalAsync(LiveCacheKey, () => ComputeLiveAsync(at, ct), LiveCacheDuration, ct)
            : ComputeAsync(at, live: false, ct);

    /// <inheritdoc />
    public async Task<IobCobReading> ReadFreshTotalAsync(long now, CancellationToken ct = default)
    {
        var reading = await ComputeAsync(now, live: true, ct);
        if (LaterHeld(now) is null)
            cache.SetLocal(LiveCacheKey, reading, LiveCacheDuration);
        return reading;
    }

    /// <inheritdoc />
    public async Task<IobCobReading> ReadDeviceTotalsAsync(long now, CancellationToken ct = default)
    {
        var to = now.ToUtcDateTime();
        var tempBasals = (await ReadTempBasalsAsync(to.AddHours(-IIobCobReader.InsulinLookbackHours), to, ct)).TempBasals;
        var iob = await iobCalculator.GetDeviceIobAsync(now, live: true, ct);
        var cob = await cobCalculator.GetDeviceCobAsync(now, live: true, ct);
        return new IobCobReading(iob ?? new IobResult { Iob = 0 }, cob, new IobCobInputs([], tempBasals, [], PumpSuspensions.None))
        {
            At = now,
        };
    }

    /// <summary>The live reading at <paramref name="at"/>, or the one of a later instant that was cached while it was calculated.</summary>
    private async Task<IobCobReading> ComputeLiveAsync(long at, CancellationToken ct)
    {
        var reading = await ComputeAsync(at, live: true, ct);
        return LaterHeld(at) ?? reading;
    }

    private IobCobReading? LaterHeld(long at) =>
        cache.TryGetLocal<IobCobReading>(LiveCacheKey, out var held) && held!.At > at ? held : null;

    private async Task<IobCobReading> ComputeAsync(long at, bool live, CancellationToken ct)
    {
        var inputs = await ReadInputsAsync(at, ct);
        var iob = inputs.Whole(await iobCalculator.CalculateTotalAsync(
            inputs.Boluses, inputs.TempBasals, inputs.Suspensions, at, live: live, ct: ct));
        var (cob, cobMissingSettings) = await CobAsync(at, live, inputs, ct);
        return new IobCobReading(iob, cob, inputs)
        {
            At = at,
            InsulinInWindow = IsInsulinInWindow(iob, inputs, at),
            CobMissingSettings = cobMissingSettings,
        };
    }

    /// <summary><see cref="IobCobReading.InsulinInWindow"/> of <paramref name="iob"/>, the total of <paramref name="inputs"/> at <paramref name="at"/>.</summary>
    internal static bool IsInsulinInWindow(IobResult iob, IobCobInputs inputs, long at)
    {
        var windowStart = at - DailyProfileCalculator.ActingMs;
        return iob.BolusIob is not (null or 0) || iob.BasalIob is not (null or 0)
            || inputs.Boluses.Any(b => BolusDelivery.LatestEnd(b) >= windowStart)
            || inputs.TempBasals.Any(t => t.EndMills is null || t.EndMills >= windowStart)
            || inputs.Suspensions.Until(at).Any(s => s.EndMills >= windowStart);
    }

    private async Task<(CobResult? Cob, IReadOnlyList<MissingTherapySetting>? Missing)> CobAsync(
        long at, bool live, IobCobInputs inputs, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<MissingTherapySetting>? missing = null;
            var cob = await cobCalculator.CalculateTotalAsync(
                inputs.CarbIntakes, inputs.Boluses, inputs.TempBasals, inputs.Suspensions, at,
                live: live, ct: ct, onUnknown: unknown => missing = unknown);
            return (inputs.Whole(cob), inputs.LacksHiddenCarbs ? null : missing);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "COB calculation failed at {At}; reporting IOB without it", at);
            return (null, null);
        }
    }

    /// <inheritdoc />
    public async Task<IobCobSeriesReading> ReadSeriesAsync(
        IobCobSeriesWindow window, long nowMills, bool readCarbs, CancellationToken ct = default)
    {
        var to = window.ReadEnd.ToUtcDateTime();
        var insulinFrom = window.InsulinReadStart.ToUtcDateTime();

        var copies = await ReadTempBasalsAsync(insulinFrom, to, ct);
        var tempBasals = copies.TempBasals;
        var boluses = copies.Split(
            await bolusRepository.ReadActingAsync(insulinFrom, to, window.TreatmentLimit, descending: false, ct));
        var suspensions = await StatisticsService.ReadPumpSuspensionsAsync(
            stateSpanRepository, tempBasalRepository, bolusRepository, pumpSnapshotRepository, insulinFrom, to, ct);
        List<CarbIntake> carbIntakes = readCarbs
            ? [.. await carbIntakeRepository.GetAsync(
                from: window.CarbReadStart.ToUtcDateTime(), to: to, device: null, source: null,
                limit: window.TreatmentLimit, offset: 0, descending: false, ct: ct)]
            : [];

        var timeline = await therapyTimelineResolver.BuildAsync(window.TherapyStart, window.TimelineEnd, ct: ct);
        var scheduled = new ScheduledBasal(
            await basalSegments.GetSegmentsAsync(window.TherapyStart, window.ScheduleEnd, ct).ToListAsync(ct),
            await ScheduledBasal.OverridesAsync(stateSpanRepository, window.TherapyStart, window.OverrideEnd, ct));

        var deviceFrom = window.DeviceReadStart.ToUtcDateTime();
        var deviceTo = window.DeviceReadEnd.ToUtcDateTime();
        var devices = DeviceReadings.Of(
            await apsSnapshotRepository.GetIobCobPointsAsync(deviceFrom, deviceTo, ct),
            await pumpSnapshotRepository.GetIobPointsAsync(deviceFrom, deviceTo, ct));

        var ticks = IobCobSeries.Build(
            iobCalculator, cobCalculator, boluses, carbIntakes, tempBasals, suspensions, timeline, scheduled, devices,
            window.FirstTick, window.LastTick, nowMills, window.IntervalMs, ct,
            readContext.HistoryVisibleFrom(nowMills));

        return new IobCobSeriesReading(ticks, boluses, carbIntakes, tempBasals, suspensions, timeline, scheduled);
    }
}
