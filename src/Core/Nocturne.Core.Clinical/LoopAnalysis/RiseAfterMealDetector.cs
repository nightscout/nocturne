using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// <see cref="RecurringEventKind.RiseAfterMeal"/>: a logged meal of at least
/// <see cref="MinimumGrams"/> (<see cref="RecurringEventsCalculator.MealMergeMs"/>), then a rise of more
/// than <see cref="RiseMgdl"/> above range within <see cref="WindowMs"/>. The rise is measured from
/// the last reading from <see cref="StartReadingMs"/> before the meal to the meal; a meal with none
/// is not checked. The breakdown is by meal slot.
/// </summary>
public static class RiseAfterMealDetector
{
    /// <summary>Less is a snack or a hypo treatment, not a meal.</summary>
    public const double MinimumGrams = 10;

    public const double RiseMgdl = 60;

    public const long WindowMs = 2 * LocalSlotBinning.HourMs;

    public const long StartReadingMs = 20 * LocalSlotBinning.MinuteMs;

    internal static Detection Detect(RecurringEventsContext c)
    {
        var found = new List<Found>();
        foreach (var meal in c.Meals)
        {
            if (meal.Grams < MinimumGrams || !c.Counts(meal.Mills) || meal.Mills + WindowMs > c.Now
                || c.LastReading(meal.Mills - StartReadingMs, meal.Mills) is not { } start
                || c.Peak(meal.Mills + 1, meal.Mills + WindowMs) is not { } peak
                || peak.Mgdl <= RecurringEventsCalculator.HighMgdl
                || peak.Mgdl - start.Mgdl <= RiseMgdl)
                continue;

            var occurrence = c.Occurrence(meal.Mills);
            occurrence.Grams = SlotSummary.Round(meal.Grams);
            occurrence.StartGlucose = SlotSummary.Round(start.Mgdl);
            occurrence.Peak = SlotSummary.Round(peak.Mgdl);
            occurrence.Rise = SlotSummary.Round(peak.Mgdl - start.Mgdl);
            found.Add(new Found(meal.Mills, occurrence));
        }
        return new Detection(found, RecurringEventBreakdowns.MealSlot(c, found));
    }
}
