using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Treatments;

public interface ICobCalculator
{
    /// <summary>
    /// Carbs on board at <paramref name="time"/>: a device's own value, else the calculation. Null when
    /// carbs on board need a value that is unknown: the absorption rate their decay runs at, or, for
    /// the carb delay, the carb ratio or the activity of insulin whose IOB is unknown
    /// (<see cref="IobResult.Iob"/>).
    /// </summary>
    /// <param name="suspensions">As for <see cref="IIobCalculator.CalculateTotalAsync"/>.</param>
    /// <param name="live">As for <see cref="IIobCalculator.CalculateTotalAsync"/>.</param>
    /// <param name="carbIntakes">Carb intakes that may still be absorbing at <paramref name="time"/>.</param>
    /// <param name="boluses">Boluses that set the insulin activity behind the carb delay; null for none.</param>
    /// <param name="tempBasals">Temp basals read beside the boluses; null for none.</param>
    /// <param name="time">The instant COB is read at, in Unix milliseconds.</param>
    /// <param name="onUnknown">Called, when the result is null, with every setting that made it so.</param>
    /// <param name="ct">Cancels the calculation.</param>
    Task<CobResult?> CalculateTotalAsync(
        List<CarbIntake> carbIntakes,
        List<Bolus>? boluses,
        List<TempBasal>? tempBasals,
        PumpSuspensions suspensions,
        long time,
        bool live = false,
        Action<IReadOnlyList<MissingTherapySetting>>? onUnknown = null,
        CancellationToken ct = default);

    /// <summary>
    /// The calculation <see cref="CalculateTotalAsync"/> falls back to, run even where a device reports its
    /// own COB. Null as for <see cref="CalculateTotalAsync"/>.
    /// </summary>
    Task<CobResult?> CalculateFromTreatmentsAsync(
        List<CarbIntake> carbIntakes,
        List<Bolus>? boluses,
        List<TempBasal>? tempBasals,
        PumpSuspensions suspensions,
        long time,
        Action<IReadOnlyList<MissingTherapySetting>>? onUnknown = null,
        CancellationToken ct = default);

    /// <summary>
    /// The device's own COB that <see cref="CalculateTotalAsync"/> prefers at <paramref name="time"/>; null where
    /// the calculation holds.
    /// </summary>
    Task<CobResult?> GetDeviceCobAsync(long time, bool live, CancellationToken ct = default);

    /// <summary>
    /// Async-free overload for the chart COB tick loop. Resolves carb absorption, sensitivity and
    /// carb ratio from the in-memory <paramref name="timeline"/>, and derives insulin activity for
    /// the dynamic carb-delay calculation from the boluses and net basal via the snapshot-based IOB
    /// path, so no profile resolver or device-snapshot DB query is issued per carb per tick. See
    /// IobCobSeries. Null as for <see cref="CalculateTotalAsync"/>.
    /// </summary>
    /// <param name="tempBasals">Pieces, as for <see cref="IIobCalculator.FromTempBasals"/>.</param>
    /// <param name="scheduledUnder">As for <see cref="IIobCalculator.FromTempBasals"/>.</param>
    /// <param name="carbIntakes">Carb intakes that may still be absorbing at <paramref name="time"/>.</param>
    /// <param name="boluses">Boluses that set the insulin activity behind the carb delay; null for none.</param>
    /// <param name="timeline">
    /// The therapy settings over time. Each carb entry absorbs by those in force when it was eaten, insulin acts by
    /// those in force when it acts, and the carb impact is read by those at <paramref name="time"/>.
    /// </param>
    /// <param name="time">The instant COB is read at, in Unix milliseconds.</param>
    /// <param name="onUnknown">Called, when the result is null, with every setting that made it so.</param>
    /// <param name="settled">Shared by the ticks of one series, over the same insulin; null calculates every activity.</param>
    CobResult? FromCarbIntakes(
        List<CarbIntake> carbIntakes,
        List<Bolus>? boluses,
        List<TempBasal>? tempBasals,
        TherapyTimeline timeline,
        Func<TempBasal, long, double?> scheduledUnder,
        long time,
        Action<IReadOnlyList<MissingTherapySetting>>? onUnknown = null,
        SettledInsulinActivity? settled = null);
}
