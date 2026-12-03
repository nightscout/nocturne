using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// <see cref="RecurringEventKind.RiseWithoutCarbs"/>: an unannounced rise (<see cref="UnannouncedRises"/>)
/// that goes above range within <see cref="AboveRangeWithinMs"/> of its start, other than one from
/// <see cref="LateRiseAfterMealDetector.InRangeAtMs"/> to <see cref="LateRiseAfterMealDetector.ToMs"/>
/// after a meal that <see cref="LateRiseAfterMealDetector"/> counts, which is that meal's late rise.
/// Each records its manual bolus and automatic boluses (<see cref="RecurringEventsContext.DosesOf"/>).
/// </summary>
/// <remarks>
/// <para>
/// A meal excludes a rise only where the late-rise rule counts it, so no rise falls out of both: the
/// rule is checked, the meal's six hours have passed, and the meal is in the analysed time or before
/// the range, where its late rise can still reach into the range.
/// </para>
/// <para>
/// The breakdown is the share with a manual bolus when that is at least half, and by meal slot otherwise.
/// </para>
/// </remarks>
public static class RiseWithoutCarbsDetector
{
    public const long AboveRangeWithinMs = 2 * LocalSlotBinning.HourMs;

    internal static Detection Detect(RecurringEventsContext c)
    {
        List<long> lateRises = c.MealRulesChecked
            ? LateRiseAfterMealDetector.Find(c)
                .Select(m => m.Meal.Mills)
                .Where(meal => meal + LateRiseAfterMealDetector.ToMs <= c.Now && (meal < c.From || c.Counts(meal)))
                .ToList()
            : [];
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
                occurrence.ManualBolusMinutesFromRise = SlotSummary.Round((bolus.Mills - rise) / (double)LocalSlotBinning.MinuteMs);
                withBolus++;
            }
            found.Add(new Found(rise, occurrence));
        }

        var breakdown = withBolus > 0 && withBolus * 2 >= found.Count
            ? RecurringEventBreakdowns.Single(RecurringEventBreakdownKind.ManualBolusNearRise, withBolus, found.Count)
            : RecurringEventBreakdowns.MealSlot(c, found);
        return new Detection(found, breakdown);
    }
}
