using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// <see cref="RecurringEventKind.LateRiseAfterMeal"/>: a logged meal of at least
/// <see cref="MinimumGrams"/>, in range at <see cref="InRangeAtMs"/> after it (the reading nearest
/// then, within <see cref="ReadingToleranceMs"/>), then above range from <see cref="FromMs"/> to
/// <see cref="ToMs"/> after it, with no further carb entry from <see cref="CarbFreeFromMs"/> to
/// <see cref="ToMs"/> after it. Each records its peak, the hours from the meal to it, and the fat and
/// protein logged with the meal. The breakdown is by meal slot.
/// </summary>
public static class LateRiseAfterMealDetector
{
    public const double MinimumGrams = 20;

    public const long InRangeAtMs = 2 * LocalSlotBinning.HourMs;

    public const long ReadingToleranceMs = 15 * LocalSlotBinning.MinuteMs;

    public const long FromMs = 3 * LocalSlotBinning.HourMs;

    public const long ToMs = 6 * LocalSlotBinning.HourMs;

    /// <summary>Exclusive: an entry this soon after the meal's first is part of the meal (<see cref="RecurringEventsCalculator.MealMergeMs"/>).</summary>
    public const long CarbFreeFromMs = RecurringEventsCalculator.MealMergeMs;

    internal static Detection Detect(RecurringEventsContext c)
    {
        var found = new List<Found>();
        foreach (var (meal, peak) in Find(c))
        {
            if (!c.Counts(meal.Mills) || meal.Mills + ToMs > c.Now)
                continue;
            var occurrence = c.Occurrence(meal.Mills);
            occurrence.Grams = SlotSummary.Round(meal.Grams);
            occurrence.FatGrams = meal.FatGrams is { } fat ? SlotSummary.Round(fat) : null;
            occurrence.ProteinGrams = meal.ProteinGrams is { } protein ? SlotSummary.Round(protein) : null;
            occurrence.Peak = SlotSummary.Round(peak.Mgdl);
            occurrence.HoursAfterMeal = SlotSummary.Round((peak.Mills - meal.Mills) / (double)LocalSlotBinning.HourMs);
            found.Add(new Found(meal.Mills, occurrence));
        }
        return new Detection(found, RecurringEventBreakdowns.MealSlot(c, found));
    }

    /// <summary>Every meal the rule finds, in the range or not, with its peak.</summary>
    internal static List<(LoggedMeal Meal, GlucoseSample Peak)> Find(RecurringEventsContext c)
    {
        var found = new List<(LoggedMeal, GlucoseSample)>();
        foreach (var meal in c.Meals)
        {
            if (meal.Grams < MinimumGrams
                || c.Nearest(meal.Mills + InRangeAtMs, ReadingToleranceMs) is not { } atTwoHours
                || atTwoHours.Mgdl < RecurringEventsCalculator.LowMgdl || atTwoHours.Mgdl > RecurringEventsCalculator.HighMgdl
                || c.AnyCarbs(meal.Mills + CarbFreeFromMs + 1, meal.Mills + ToMs)
                || c.Peak(meal.Mills + FromMs, meal.Mills + ToMs) is not { } peak
                || peak.Mgdl <= RecurringEventsCalculator.HighMgdl)
                continue;
            found.Add((meal, peak));
        }
        return found;
    }
}
