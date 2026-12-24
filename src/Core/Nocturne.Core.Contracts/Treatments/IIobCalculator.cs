using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Treatments;

/// <summary>Basal delivered over <c>[Start, End)</c>, in Unix milliseconds, against what was scheduled.</summary>
/// <param name="Start">Inclusive start, in Unix milliseconds.</param>
/// <param name="End">Exclusive end, in Unix milliseconds.</param>
/// <param name="AboveSchedule">The delivered rate less the scheduled one in U/h; below zero where basal was withheld.</param>
public readonly record struct NetBasalStep(long Start, long End, double AboveSchedule)
{
    public double Minutes => (End - Start) / 60_000.0;

    /// <summary>The insulin above the schedule, in units.</summary>
    public double Units => AboveSchedule * (End - Start) / 3_600_000.0;
}

public interface IIobCalculator
{
    /// <summary>
    /// Total IOB at <paramref name="time"/>: a recent device's own, else the boluses plus the net basal
    /// IOB of the temp basals and <paramref name="suspensions"/> as delivered
    /// (<c>StatisticsService.ClipOverlappingTempBasals</c>), on the model <c>IobCalculator.CalcNetBasal</c>
    /// describes.
    /// </summary>
    /// <param name="suspensions">Time in them that no temp basal covers delivers no basal.</param>
    /// <param name="deliveredUntil">When temp basals and extended boluses stop delivering; <paramref name="time"/>
    /// when null or later. A reading after the present, such as the carb delay's activity at a future decay time,
    /// passes the present so a running one does not deliver into the future.</param>
    /// <param name="live">Whether <paramref name="time"/> is the newest instant, as a live endpoint reads
    /// it; see <c>DeviceReportedValues</c>.</param>
    /// <param name="boluses">Boluses that may still be active at <paramref name="time"/>.</param>
    /// <param name="tempBasals">Temp basals read beside the boluses; null for none.</param>
    /// <param name="time">The instant IOB is read at, in Unix milliseconds.</param>
    /// <param name="ct">Cancels the calculation.</param>
    Task<IobResult> CalculateTotalAsync(
        List<Bolus> boluses,
        List<TempBasal>? tempBasals,
        PumpSuspensions suspensions,
        long time,
        long? deliveredUntil = null,
        bool live = false,
        CancellationToken ct = default);

    /// <summary>
    /// The calculated total at <paramref name="time"/>, as <see cref="CalculateTotalAsync"/> gives it when
    /// no device snapshot is recent, whether or not one is.
    /// </summary>
    Task<IobResult> CalculateFromTreatmentsAsync(
        List<Bolus> boluses, List<TempBasal>? tempBasals, PumpSuspensions suspensions, long time, CancellationToken ct = default);

    /// <summary>
    /// The device's own IOB that <see cref="CalculateTotalAsync"/> prefers at <paramref name="time"/>; null where
    /// the calculation holds.
    /// </summary>
    Task<IobResult?> GetDeviceIobAsync(long time, bool live, CancellationToken ct = default);

    /// <summary>
    /// The steps net basal IOB at <paramref name="time"/> is worked out from, each measured against the schedule as
    /// <see cref="CalculateFromTreatmentsAsync"/> measures it, in start order. A step of
    /// unknown rate, with nothing scheduled under it, or that starts before <paramref name="since"/> (Unix
    /// milliseconds), is not among them.
    /// </summary>
    Task<IReadOnlyList<NetBasalStep>> NetBasalStepsAsync(
        List<TempBasal> tempBasals, PumpSuspensions suspensions, long time, long since, CancellationToken ct = default);

    /// <summary>
    /// The IOB at <paramref name="currentTime"/> of what <paramref name="boluses"/> had given by then: an extended
    /// bolus counts in parts over its duration (<c>BolusDelivery</c>).
    /// </summary>
    IobResult FromBoluses(List<Bolus> boluses, long currentTime);

    /// <summary>
    /// What remains at <paramref name="currentTime"/> of what <paramref name="bolus"/> had given by then; null when
    /// it has no curve of its own and no insulin action time is set.
    /// </summary>
    IobContribution? CalcBolus(Bolus bolus, long currentTime);

    // --- Async-free overloads for the chart IOB/COB tick loop ---
    // These resolve DIA, peak and sensitivity from a pre-built, in-memory <see cref="TherapySnapshot"/>
    // instead of awaiting profile resolvers per call. The chart computes one snapshot per tick
    // (TherapyTimeline.SnapshotAt) and evaluates hundreds of treatments against it without any DB
    // round trip; see IobCobSeries.

    /// <inheritdoc cref="CalcBolus(Bolus, long)"/>
    IobContribution? CalcBolus(Bolus bolus, TherapySnapshot snapshot, long time);

    /// <inheritdoc cref="FromBoluses(List{Bolus}, long)"/>
    /// <param name="deliveredUntil">When extended boluses stop delivering, in Unix milliseconds.</param>
    /// <param name="snapshot">The therapy settings in force at <paramref name="time"/>.</param>
    /// <param name="time">The instant IOB is read at, in Unix milliseconds.</param>
    /// <param name="boluses">Boluses that may still be active at <paramref name="time"/>.</param>
    IobResult FromBoluses(List<Bolus> boluses, TherapySnapshot snapshot, long time, long deliveredUntil);

    /// <summary>
    /// Net basal IOB at <paramref name="time"/> of temp basals delivered up to
    /// <paramref name="deliveredUntil"/>, on the model <c>IobCalculator.CalcNetBasal</c> describes.
    /// </summary>
    /// <param name="pieces">As <c>StatisticsService.ClipOverlappingTempBasals</c> returns them. This
    /// does not clip, since the tick loop calls it for every tick over the same pieces.</param>
    /// <param name="scheduledUnder">The scheduled rate under a piece at an instant, as
    /// <c>ScheduledBasal.Under</c> gives it. It is read under every chunk delivered before
    /// <paramref name="deliveredUntil"/>; null where no schedule is in force, and that chunk then adds
    /// no net basal (see <c>IobCalculator.CalcNetBasal</c>).</param>
    /// <param name="snapshot">The therapy settings in force at <paramref name="time"/>.</param>
    /// <param name="time">The instant IOB is read at, in Unix milliseconds.</param>
    /// <param name="deliveredUntil">When delivery stops, in Unix milliseconds.</param>
    IobResult FromTempBasals(
        List<TempBasal> pieces,
        TherapySnapshot snapshot,
        Func<TempBasal, long, double?> scheduledUnder,
        long time,
        long deliveredUntil);
}
