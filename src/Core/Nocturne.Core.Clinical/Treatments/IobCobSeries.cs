using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Treatments;

/// <summary>IOB and COB at one tick, and where each came from.</summary>
/// <param name="BolusIob">The bolus part of a calculated <paramref name="Iob"/>; null on a device's.</param>
/// <param name="BasalIob">The net basal part of a calculated <paramref name="Iob"/>; null on a device's.</param>
/// <param name="Mills">The tick, in Unix milliseconds.</param>
/// <param name="Iob">Units; null when it is unknown (<see cref="IobResult.Iob"/>).</param>
/// <param name="IobSource">Device or calculated.</param>
/// <param name="Cob">Grams; null when it is unknown (<see cref="ICobCalculator.FromCarbIntakes"/>).</param>
/// <param name="CobSource">Device or calculated.</param>
/// <param name="CobMissingSettings">The settings whose absence made <paramref name="Cob"/> null; null when it is known, or hidden history does.</param>
/// <param name="ExtendedBolusCountedWhole">As <see cref="IobResult.ExtendedBolusCountedWhole"/>; false on a device's <paramref name="Iob"/>.</param>
/// <param name="IobNeedsHiddenHistory">Whether <paramref name="Iob"/> is null because of <see cref="VisibleHistory.InsulinReadableFrom"/>.</param>
public readonly record struct IobCobTick(
    long Mills,
    double? Iob,
    IobCobSource IobSource,
    double? Cob,
    IobCobSource CobSource,
    double? BolusIob = null,
    double? BasalIob = null,
    IReadOnlyList<MissingTherapySetting>? CobMissingSettings = null,
    bool ExtendedBolusCountedWhole = false,
    bool IobNeedsHiddenHistory = false);

/// <summary>
/// IOB and COB at every tick of a window, preferring the devices' own values.
/// </summary>
/// <remarks>
/// <para>
/// Its inputs are read over the bounds <see cref="IobCobSeriesWindow"/> gives.
/// Each tick takes, per component, the device value <see cref="DeviceReadings.At"/> chooses, as
/// every other IOB and COB reader does, and calculates the rest. The tick holding now is read live.
/// </para>
/// <para>
/// Treatments are kept in time-sorted arrays and the active window is tracked with two-pointer
/// indices that advance with each tick: only boluses and temp basals within DIA hours of the tick
/// contribute to IOB, and only carb intakes within <see cref="IIobCobReader.CarbLookbackHours"/> to COB, so the inner-loop work is
/// O(ticks + active window) rather than O(ticks × treatments). The window is the longest DIA in
/// play: the timeline's longest over <c>[startTime, endTime]</c> or the DIA of any bolus's or temp basal's own curve
/// (<see cref="LongestDiaMs"/>), which the calculator reads in preference. Temp basals and pump suspensions count as delivered
/// (<see cref="StatisticsService.ClipOverlappingTempBasals"/>), one still running up to now or the
/// window's end, whichever comes first, as an extended bolus is (<see cref="BolusDelivery.GivenBy"/>),
/// and each tick takes their net basal IOB up to the tick on the model
/// <see cref="IobCalculator.CalcNetBasal"/> describes. A piece counts until DIA after its end, so a
/// suspend that started more than DIA ago and still runs is counted, and an extended bolus counts until DIA after its end.
/// </para>
/// </remarks>
public static class IobCobSeries
{
    private const long CarbLookbackMs = IIobCobReader.CarbLookbackHours * LocalSlotBinning.HourMs;
    private const long InsulinLookbackMs = IIobCobReader.InsulinLookbackHours * LocalSlotBinning.HourMs;

    /// <param name="suspensions">Read beside the temp basals; see <see cref="StatisticsService.ClipOverlappingTempBasals"/>.</param>
    /// <param name="timeline">Covers <see cref="IobCobSeriesWindow.TherapyStart"/> to <see cref="IobCobSeriesWindow.TimelineEnd"/>: insulin on board reads it at the tick, and carbs on board as <see cref="ICobCalculator.FromCarbIntakes"/> says.</param>
    /// <param name="scheduled">Covers <see cref="IobCobSeriesWindow.TherapyStart"/> to <see cref="IobCobSeriesWindow.ScheduleEnd"/>: it is read under every chunk of temp basal still on board at a tick.</param>
    /// <param name="deviceReadings">The APS and pump snapshots from <see cref="DeviceReportedValues.RecencyThresholdMs"/> before <paramref name="startTime"/>; null for none.</param>
    /// <param name="nowMills">The present. A temp basal or suspension still running stops at it or at <paramref name="endTime"/>; see <see cref="StatisticsService.ClipOverlappingTempBasals"/>.</param>
    /// <returns>One tick at <paramref name="startTime"/> and every <paramref name="intervalMs"/> after it, up to and including <paramref name="endTime"/>.</returns>
    /// <param name="iobCalculator">Used for a tick no device reported.</param>
    /// <param name="cobCalculator">Used for a tick no device reported.</param>
    /// <param name="boluses">Boluses in any order; one of no units is ignored.</param>
    /// <param name="carbIntakes">Carb intakes in any order.</param>
    /// <param name="tempBasals">Temp basals as read, before clipping; null for none.</param>
    /// <param name="startTime">The first tick, in Unix milliseconds.</param>
    /// <param name="endTime">The last tick that can be reached, in Unix milliseconds.</param>
    /// <param name="intervalMs">The time between ticks in milliseconds.</param>
    /// <param name="ct">Cancels the build.</param>
    /// <param name="historyVisibleFrom">
    /// The edge of a history-clamped reader (<see cref="CategoryReadContextExtensions.HistoryVisibleFrom"/>), or null for
    /// any other. A calculated value is null where <see cref="VisibleHistory"/> gives the reader none; a device's stands. The
    /// wait takes the longest DIA of all the ticks, so it can be longer than for a reading at one time, never shorter.
    /// </param>
    public static List<IobCobTick> Build(
        IIobCalculator iobCalculator,
        ICobCalculator cobCalculator,
        IEnumerable<Bolus> boluses,
        IEnumerable<CarbIntake> carbIntakes,
        IEnumerable<TempBasal>? tempBasals,
        PumpSuspensions suspensions,
        TherapyTimeline timeline,
        ScheduledBasal scheduled,
        DeviceReadings? deviceReadings,
        long startTime,
        long endTime,
        long nowMills,
        long intervalMs,
        CancellationToken ct = default,
        long? historyVisibleFrom = null)
    {
        var ticks = new List<IobCobTick>();

        var given = boluses
            .Select(b => BolusDelivery.GivenBy(b, Math.Min(endTime, nowMills)))
            .Where(b => b.Insulin > 0)
            .Select(b => (Bolus: b, Delivery: BolusDelivery.Of(b)))
            .OrderBy(b => b.Bolus.Mills)
            .ToList();
        var sortedBoluses = given.Where(b => !GivenOverTime(b.Delivery)).Select(b => b.Bolus).ToList();
        // Apart, since they do not end in the order they start.
        var extendedBoluses = given.Where(b => GivenOverTime(b.Delivery))
            .Select(b => (b.Bolus, EndMills: BolusDelivery.LatestEnd(b.Bolus)))
            .ToList();
        var sortedCarbs = carbIntakes
            .Where(c => c.Carbs > 0)
            .OrderBy(c => c.Mills)
            .ToList();
        var sortedTempBasals = StatisticsService.ClipOverlappingTempBasals(tempBasals ?? [], suspensions, Math.Min(endTime, nowMills));

        TreatmentInsulinContext?[] contexts =
            [.. given.Select(b => b.Bolus.InsulinContext), .. sortedTempBasals.Select(p => p.InsulinContext)];
        var diaMs = LongestDiaMs(contexts, timeline, startTime, endTime);
        // The carb delay also reads the activity before the first tick, under the settings in force then.
        var settled = new SettledInsulinActivity(InsulinLookbackMs - LongestDiaMs(contexts, timeline, long.MinValue, endTime));

        var insulinReadableFrom = VisibleHistory.InsulinReadableFrom(
            historyVisibleFrom, LongestDiaMs(contexts, timeline, Math.Max(startTime, historyVisibleFrom ?? startTime), endTime));

        int insulinHi = 0,
            insulinLo = 0;
        int carbHi = 0,
            carbLo = 0;
        int basalHi = 0,
            basalLo = 0;
        int carbInsulinLo = 0,
            carbBasalLo = 0;

        for (long t = startTime; t <= endTime; t += intervalMs)
        {
            ct.ThrowIfCancellationRequested();

            var snapshot = timeline.SnapshotAt(t);

            while (insulinHi < sortedBoluses.Count && sortedBoluses[insulinHi].Mills <= t)
                insulinHi++;
            while (carbHi < sortedCarbs.Count && sortedCarbs[carbHi].Mills <= t)
                carbHi++;
            while (basalHi < sortedTempBasals.Count && sortedTempBasals[basalHi].StartMills <= t)
                basalHi++;

            while (insulinLo < insulinHi && sortedBoluses[insulinLo].Mills < t - diaMs)
                insulinLo++;
            while (carbLo < carbHi && sortedCarbs[carbLo].Mills < t - CarbLookbackMs)
                carbLo++;
            // Pieces do not overlap, so they end in the order they start.
            while (basalLo < basalHi && sortedTempBasals[basalLo].EndMills!.Value <= t - diaMs)
                basalLo++;
            while (carbInsulinLo < insulinHi && sortedBoluses[carbInsulinLo].Mills < t - InsulinLookbackMs)
                carbInsulinLo++;
            while (carbBasalLo < basalHi && sortedTempBasals[carbBasalLo].EndMills!.Value <= t - InsulinLookbackMs)
                carbBasalLo++;

            var device = deviceReadings?.At(t, live: t <= nowMills && nowMills < t + intervalMs);

            List<Bolus> BolusesSince(int lo, long since) =>
            [
                .. sortedBoluses.GetRange(lo, insulinHi - lo),
                .. extendedBoluses.Where(b => b.Bolus.Mills <= t && b.EndMills >= since).Select(b => b.Bolus),
            ];

            // The carb delay reads the activity while the carbs were absorbed, so insulin that acts no more at the
            // tick counts, as it does in a reading at one time.
            CobResult? CobOf(List<CarbIntake> intakes, Action<IReadOnlyList<MissingTherapySetting>>? onUnknown = null) =>
                cobCalculator.FromCarbIntakes(
                    intakes,
                    BolusesSince(carbInsulinLo, t - InsulinLookbackMs),
                    basalHi > carbBasalLo
                        ? sortedTempBasals.GetRange(carbBasalLo, basalHi - carbBasalLo)
                        : null,
                    timeline,
                    scheduled.Under,
                    t,
                    onUnknown,
                    settled);

            var actingBoluses = BolusesSince(insulinLo, t - diaMs);
            var basalCount = basalHi - basalLo;

            double? iob;
            IobCobSource iobSource;
            double? bolusIob = null,
                basalIob = null;
            var extendedCountedWhole = false;
            var iobNeedsHiddenHistory = false;
            if (device?.Iob?.Iob is { } deviceIob)
            {
                iob = deviceIob;
                iobSource = IobCobSource.Device;
            }
            else if (t < insulinReadableFrom)
            {
                iob = null;
                iobSource = IobCobSource.Calculated;
                iobNeedsHiddenHistory = true;
            }
            else
            {
                var fromBoluses = actingBoluses.Count > 0
                    ? iobCalculator.FromBoluses(actingBoluses, snapshot, t, t)
                    : null;
                var bolus = fromBoluses is null ? 0 : fromBoluses.Iob;
                extendedCountedWhole = fromBoluses?.ExtendedBolusCountedWhole == true;
                var basal = basalCount > 0
                    ? iobCalculator.FromTempBasals(sortedTempBasals.GetRange(basalLo, basalCount), snapshot, scheduled.Under, t, t) is { Iob: not null } known
                        ? known.BasalIob ?? 0
                        : (double?)null
                    : 0;

                iob = bolus + basal;
                (bolusIob, basalIob) = (bolus, basal);
                iobSource = IobCobSource.Calculated;
            }

            double? cob;
            IobCobSource cobSource;
            IReadOnlyList<MissingTherapySetting>? cobMissingSettings = null;
            if (device?.Cob?.Cob is { } deviceCob)
            {
                cob = deviceCob;
                cobSource = IobCobSource.Device;
            }
            else if (historyVisibleFrom is not null
                && !VisibleHistory.CarbsReadableAt(
                    t, insulinReadableFrom, sortedCarbs.GetRange(carbLo, carbHi - carbLo), before => CobOf(before)?.Cob))
            {
                cob = null;
                cobSource = IobCobSource.Calculated;
            }
            else
            {
                var carbCount = carbHi - carbLo;
                var cobResult = carbCount > 0
                    ? CobOf(sortedCarbs.GetRange(carbLo, carbCount), missing => cobMissingSettings = missing)
                    : new CobResult { Cob = 0 };
                cob = cobResult?.Cob;
                cobSource = IobCobSource.Calculated;
            }

            ticks.Add(new IobCobTick(t, iob, iobSource, cob, cobSource, bolusIob, basalIob, cobMissingSettings, extendedCountedWhole, iobNeedsHiddenHistory));
        }

        return ticks;
    }

    /// <summary>
    /// The longest DIA in play over the ticks from <paramref name="startTime"/> to <paramref name="endTime"/>: the
    /// timeline's, or that of a record's own curve (<see cref="IobCalculator.CurveDia"/>). Where the timeline has no DIA
    /// its part is <see cref="DailyProfileCalculator.ActingMs"/>, for as long as insulin with no curve leaves a tick
    /// unknown (<see cref="IobCalculator"/>).
    /// </summary>
    /// <param name="contexts">Those of the boluses and temp basals read.</param>
    /// <param name="timeline">The therapy settings over the ticks.</param>
    /// <param name="startTime">The first tick, in Unix milliseconds.</param>
    /// <param name="endTime">The last tick, in Unix milliseconds.</param>
    public static long LongestDiaMs(
        IEnumerable<TreatmentInsulinContext?> contexts, TherapyTimeline timeline, long startTime, long endTime)
    {
        const double actingHours = DailyProfileCalculator.ActingMs / (double)LocalSlotBinning.HourMs;
        var settings = timeline.Segments
            .Where(s => s.EndMills > startTime && s.StartMills <= endTime)
            .Select(s => s.Snapshot.Dia ?? actingHours)
            .DefaultIfEmpty(timeline.SnapshotAt(endTime).Dia ?? actingHours)
            .Max();
        return (long)(contexts.Select(c => IobCalculator.CurveDia(c, null) ?? 0).Append(settings).Max() * LocalSlotBinning.HourMs);
    }

    private static bool GivenOverTime(BolusDelivery delivery) => delivery.ExtendedMs > 0 || delivery.ShapeUnknown;
}
