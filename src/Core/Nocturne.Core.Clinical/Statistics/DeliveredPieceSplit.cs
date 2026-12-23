using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// How the insulin of a delivered temp basal piece (<see cref="StatisticsService.ClipOverlappingTempBasals"/>)
/// divides into scheduled basal, additional basal and bolus. Every figure that splits delivery reads it here.
/// </summary>
/// <remarks>
/// A temp below its scheduled rate reduces the scheduled part only, and one above it adds the excess to additional
/// basal, never netted against a rising temp. A <see cref="TempBasalOrigin.ExtendedBolus"/> runs at its schedule plus
/// the bolus, so what lies above the schedule is bolus. One given beside the basal states its own rate
/// (<see cref="TempBasal.ExtendedBolusRate"/>), whatever basal ran under it. A piece with no schedule in force has no split
/// (<see cref="Known"/> is false) and all of it counts as basal.
/// </remarks>
internal readonly record struct DeliveredPieceSplit(
    double Insulin, double Scheduled, double Additional, double Bolus, bool Known)
{
    public double Basal => Insulin - Bolus;

    /// <summary>The split of <paramref name="piece"/>; <see cref="Insulin"/> is 0 when it has no rate.</summary>
    public static DeliveredPieceSplit Of(TempBasal piece)
    {
        var insulin = StatisticsService.GetTempBasalInsulin(piece) ?? 0;
        if (piece.ScheduledRate is { } rate)
        {
            var hours = (piece.EndMills!.Value - piece.StartMills) / (1000.0 * 60 * 60);
            if (piece.ExtendedBolusRate is { } extended)
            {
                var bolus = Math.Min(insulin, extended * hours);
                var beside = Math.Min(insulin - bolus, rate * hours);
                return new(insulin, beside, insulin - bolus - beside, bolus, true);
            }

            var scheduled = Math.Min(insulin, rate * hours);
            var excess = insulin - scheduled;
            return piece.Origin == TempBasalOrigin.ExtendedBolus
                ? new(insulin, scheduled, 0, excess, true)
                : new(insulin, scheduled, excess, 0, true);
        }

        // The schedule under the temp basal beside it is not known, but the bolus is
        if (piece.KnownBolusRate is { } known)
            return new(insulin, 0, 0, Math.Min(insulin, known * (piece.EndMills!.Value - piece.StartMills) / (1000.0 * 60 * 60)), false);

        return piece.Origin == TempBasalOrigin.Scheduled
            ? new(insulin, insulin, 0, 0, true)
            : new(insulin, 0, 0, 0, false);
    }
}
