using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Treatments;

/// <summary>Carbs on board under settings that do not change, for a test that has one snapshot of them.</summary>
internal static class SteadyTherapyCob
{
    public static CobResult? FromCarbIntakes(
        this ICobCalculator calculator,
        List<CarbIntake> carbIntakes,
        List<Bolus>? boluses,
        List<TempBasal>? tempBasals,
        TherapySnapshot snapshot,
        Func<TempBasal, long, double?> scheduledUnder,
        long time,
        Action<IReadOnlyList<MissingTherapySetting>>? onUnknown = null) =>
        calculator.FromCarbIntakes(
            carbIntakes, boluses, tempBasals, new TherapyTimeline([new TherapySegment(0, long.MaxValue, snapshot)]),
            scheduledUnder, time, onUnknown);
}
