using Nocturne.API.Services.Caching;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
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
    IStateSpanRepository stateSpanRepository,
    IApsSnapshotRepository apsSnapshotRepository,
    IPumpSnapshotRepository pumpSnapshotRepository,
    ITenantCache cache,
    ScheduleConvention convention,
    ILogger<IobCobReader> logger
) : IIobCobReader, IIobCobSeriesReader
{
    private const int Limit = 1000;

    /// <summary>
    /// The most boluses, and the most carb intakes, a series reads; temp basals are read under
    /// <see cref="ChartDataService.TempBasalQueryLimit"/>. The read is ascending, so a window that
    /// holds more loses its newest records.
    /// </summary>
    private const int SeriesTreatmentLimit = 5000;

    private static readonly TimeSpan LiveCacheDuration = TimeSpan.FromMinutes(1);
    private string LiveCacheKey => $"iobcob:current:{convention.Reading}";

    /// <inheritdoc />
    public async Task<IobCobInputs> ReadInputsAsync(long at, CancellationToken ct = default)
    {
        var to = at.ToUtcDateTime();
        var insulinFrom = to.AddMilliseconds(-DailyProfileCalculator.ActingMs);

        var boluses = await bolusRepository.ReadActingAsync(insulinFrom, to, Limit, descending: false, ct);
        var tempBasals = await ReadTempBasalsAsync(insulinFrom, to, ct);
        var suspensions = await StatisticsService.ReadPumpSuspensionsAsync(
            stateSpanRepository, tempBasalRepository, bolusRepository, insulinFrom, to, ct);
        var carbIntakes = await carbIntakeRepository.GetAsync(
            from: to.AddHours(-IIobCobReader.CarbLookbackHours), to: to, device: null, source: null,
            limit: Limit, offset: 0, descending: false, ct: ct);

        return new IobCobInputs(boluses, tempBasals, carbIntakes.ToList(), suspensions);
    }

    private async Task<List<TempBasal>> ReadTempBasalsAsync(DateTime insulinFrom, DateTime to, CancellationToken ct) =>
        [.. await tempBasalRepository.GetAsync(
            from: StatisticsService.TempBasalReadStart(insulinFrom), to: to, device: null, source: null,
            limit: ChartDataService.TempBasalQueryLimit, offset: 0, descending: false, ct: ct)];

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
        var tempBasals = await ReadTempBasalsAsync(to.AddMilliseconds(-DailyProfileCalculator.ActingMs), to, ct);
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
        var iob = await iobCalculator.CalculateTotalAsync(
            inputs.Boluses, inputs.TempBasals, inputs.Suspensions, at, live: live, ct: ct);
        var windowStart = at - DailyProfileCalculator.ActingMs;
        var insulinInWindow = inputs.Boluses.Count > 0
            || inputs.TempBasals.Any(t => t.EndMills is null || t.EndMills >= windowStart)
            || inputs.Suspensions.Until(at).Any(s => s.EndMills >= windowStart);
        var (cob, cobMissingSettings) = await CobAsync(at, live, inputs, ct);
        return new IobCobReading(iob, cob, inputs)
        {
            At = at,
            InsulinInWindow = insulinInWindow,
            CobMissingSettings = cobMissingSettings,
        };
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
            return (cob, missing);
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

        var boluses = await bolusRepository.ReadActingAsync(insulinFrom, to, SeriesTreatmentLimit, descending: false, ct);
        List<TempBasal> tempBasals = [.. await tempBasalRepository.GetAsync(
            from: window.TempBasalReadStart.ToUtcDateTime(), to: to,
            device: null, source: null,
            limit: ChartDataService.TempBasalQueryLimit, offset: 0, descending: false, ct: ct)];
        var suspensions = await StatisticsService.ReadPumpSuspensionsAsync(
            stateSpanRepository, tempBasalRepository, bolusRepository, insulinFrom, to, ct);
        List<CarbIntake> carbIntakes = readCarbs
            ? [.. await carbIntakeRepository.GetAsync(
                from: insulinFrom, to: to, device: null, source: null,
                limit: SeriesTreatmentLimit, offset: 0, descending: false, ct: ct)]
            : [];

        var timeline = await therapyTimelineResolver.BuildAsync(window.TherapyStart, window.TimelineEnd, ct: ct);
        var scheduled = new ScheduledBasal(
            await basalSegments.GetSegmentsAsync(window.TherapyStart, window.TimelineEnd, ct).ToListAsync(ct),
            await ScheduledBasal.OverridesAsync(stateSpanRepository, window.TherapyStart, window.OverrideEnd, ct));

        var deviceFrom = window.DeviceReadStart.ToUtcDateTime();
        var deviceTo = window.DeviceReadEnd.ToUtcDateTime();
        var devices = DeviceReadings.Of(
            await apsSnapshotRepository.GetIobCobPointsAsync(deviceFrom, deviceTo, ct),
            await pumpSnapshotRepository.GetIobPointsAsync(deviceFrom, deviceTo, ct));

        var ticks = IobCobSeries.Build(
            iobCalculator, cobCalculator, boluses, carbIntakes, tempBasals, suspensions, timeline, scheduled, devices,
            window.FirstTick, window.LastTick, nowMills, window.IntervalMs, ct);

        return new IobCobSeriesReading(ticks, boluses, carbIntakes, tempBasals, suspensions, timeline, scheduled);
    }
}
