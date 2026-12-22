using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Treatments;

/// <summary>Basal delivered at one rate over <c>[Start, End)</c>, in Unix milliseconds.</summary>
public readonly record struct DeliveredBasalStep(long Start, long End, double Rate)
{
    public double Minutes => (End - Start) / 60_000.0;
}

/// <summary>
/// The delivered basal that net basal insulin on board is worked out from, for <see cref="IobCalculator"/> and for
/// the server forecast, whose oref library works it out itself from what it is handed.
/// </summary>
public static class NetBasalPieces
{
    /// <summary>The time each step of a piece is delivered over; the insulin of a step decays from the step's start.</summary>
    public const long StepMs = 5 * 60 * 1000;

    /// <summary>
    /// What was delivered up to <paramref name="cutoff"/>, each minute once: the pieces of
    /// <see cref="StatisticsService.ClipOverlappingTempBasals"/> in steps of <see cref="StepMs"/> from each piece's
    /// start, the last one partial. A piece of unknown rate gives none.
    /// </summary>
    /// <remarks>
    /// oref skips a record that started longer ago than its insulin action time, even one still running, so a long piece
    /// handed over whole would lose the part that still acts.
    /// </remarks>
    public static IEnumerable<DeliveredBasalStep> StepsUntil(
        long cutoff, IEnumerable<TempBasal> tempBasals, PumpSuspensions suspensions)
    {
        foreach (var piece in StatisticsService.ClipOverlappingTempBasals(tempBasals, suspensions, cutoff))
        {
            if (piece.DeliveredRate() is not { } rate)
                continue;

            var end = Math.Min(piece.EndMills!.Value, cutoff);
            for (var start = piece.StartMills; start < end; start += StepMs)
                yield return new DeliveredBasalStep(start, Math.Min(start + StepMs, end), rate);
        }
    }
}
