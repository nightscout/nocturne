using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// <see cref="RecurringEventKind.RiseWithoutCarbs"/>: an unannounced rise (<see cref="UnannouncedRises"/>)
/// that goes above range within <see cref="AboveRangeWithinMs"/> of its start, other than one from
/// <see cref="LateRiseAfterMealDetector.InRangeAtMs"/> to <see cref="LateRiseAfterMealDetector.ToMs"/>
/// after a meal <see cref="LateRiseAfterMealDetector"/> finds, which is that meal's late rise. Each
/// records its manual bolus and automatic boluses (<see cref="RecurringEventsContext.DosesOf"/>).
/// </summary>
/// <remarks>
/// The breakdown is the share with a manual bolus when that is at least half, and by meal slot otherwise.
/// </remarks>
public static class RiseWithoutCarbsDetector
{
    public const long AboveRangeWithinMs = 2 * LocalSlotBinning.HourMs;

    internal static Detection Detect(RecurringEventsContext c)
    {
        var lateRises = LateRiseAfterMealDetector.Find(c).Select(m => m.Meal.Mills).ToList();
        var found = new List<Found>();
        var withBolus = 0;
        foreach (var rise in c.Rises)
        {
            if (!c.Counts(rise) || rise + AboveRangeWithinMs > c.Now
                || lateRises.Any(meal => rise >= meal + LateRiseAfterMealDetector.InRangeAtMs && rise <= meal + LateRiseAfterMealDetector.ToMs)
                || c.Peak(rise, rise + AboveRangeWithinMs) is not { } peak
                || peak.Mgdl <= RecurringEventsCalculator.HighMgdl)
                continue;

            var doses = c.DosesOf(rise);
            var occurrence = c.Occurrence(rise);
            occurrence.StartGlucose = c.Nearest(rise, EventEpisode.ReadingToleranceMs) is { } start ? SlotSummary.Round(start.Mgdl) : null;
            occurrence.Peak = SlotSummary.Round(peak.Mgdl);
            occurrence.AutomaticBolusUnits = SlotSummary.Round(doses.AutomaticUnits);
            if (doses.Bolus is { } bolus)
            {
                occurrence.ManualBolusUnits = SlotSummary.Round(bolus.Units);
                occurrence.ManualBolusMinutesBefore = SlotSummary.Round((rise - bolus.Mills) / (double)LocalSlotBinning.MinuteMs);
                withBolus++;
            }
            found.Add(new Found(rise, occurrence));
        }

        var breakdown = withBolus > 0 && withBolus * 2 >= found.Count
            ? RecurringEventBreakdowns.Single(RecurringEventBreakdownKind.ManualBolusBefore, withBolus, found.Count)
            : RecurringEventBreakdowns.MealSlot(c, found);
        return new Detection(found, breakdown);
    }
}
