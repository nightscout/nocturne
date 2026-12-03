using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// How a range's meals reached the loop: the meals logged with carbs, and the meal-like rises that
/// <see cref="UnannouncedRises"/> finds with no carbs logged, each per day of analysed time.
/// </summary>
public static class MealAnnouncement
{
    /// <summary>Carb entries this close to the one before are one meal: a meal logged food by food, or a second helping.</summary>
    public const long MealMergeMs = 30 * LocalSlotBinning.MinuteMs;

    /// <summary>The fewest grams a meal holds; below it, an entry is a hypo treatment or a nibble.</summary>
    public const double MinimumMealGrams = 10;

    /// <summary>How long before a rise starts a manual bolus is still the rise's.</summary>
    public const long BolusBeforeRiseMs = 60 * LocalSlotBinning.MinuteMs;

    /// <summary>How long after a rise starts a manual bolus is still the rise's.</summary>
    public const long BolusAfterRiseMs = 15 * LocalSlotBinning.MinuteMs;

    /// <summary>
    /// The fewest logged meals a day for <see cref="MealAnnouncementStyle.Announced"/>. Provisional:
    /// taken from the cut-offs of Trio's Settings Analysis prototype, not fitted to Nocturne's data.
    /// </summary>
    public const double AnnouncedMealsPerDay = 2.0;

    /// <summary>
    /// Below this many logged meals a day, <see cref="MealAnnouncementStyle.Unannounced"/>; between
    /// it and <see cref="AnnouncedMealsPerDay"/>, <see cref="MealAnnouncementStyle.Partial"/>.
    /// Provisional, from the same prototype.
    /// </summary>
    public const double UnannouncedMealsPerDay = 0.3;

    private const long DayMs = 24 * LocalSlotBinning.HourMs;

    /// <summary>
    /// How far before a rise what decides it reaches: the carbs that announce it, and the climb it
    /// would be merged into, found only after a stable stretch.
    /// </summary>
    public static readonly long LookbackMs = Math.Max(
        UnannouncedRises.CarbsBeforeMs,
        Math.Max(UnannouncedRises.MergeMs + UnannouncedRises.StableMs, BolusBeforeRiseMs));

    /// <summary>
    /// The profile over <paramref name="analysed"/>, finding the rises itself, uncorroborated, as the
    /// Settings evidence page does; null where no time is analysed. For a history-clamped caller the
    /// analysed time starts <see cref="LookbackMs"/> after the visible edge, since before it a rise
    /// could not be told from a meal.
    /// </summary>
    /// <param name="series">Must reach <see cref="LookbackMs"/> before the analysed time.</param>
    /// <param name="exclusions">Data exclusions, whose readings never qualify.</param>
    public static MealAnnouncementProfile? Profile(DailyProfileInputs series, IntervalSet exclusions, IntervalSet analysed)
    {
        var readable = VisibleHistory.ReadableFrom(series.HistoryVisibleFrom, LookbackMs);
        if (readable != long.MinValue)
            analysed = analysed.Intersect(IntervalSet.Of(readable, long.MaxValue));
        var events = new EventSeries(series, exclusions);
        var rises = UnannouncedRises.Find(
            events.Readings, exclusions, series.Carbs, events.Insulin, requireCorroboration: false, events.CobAt);
        return Profile(series.Carbs, events.Insulin.Doses, rises.Anchors, analysed);
    }

    /// <summary>
    /// The profile over <paramref name="analysed"/>: the meals and rises that start in it, per day of
    /// it; null where it is empty.
    /// </summary>
    /// <param name="rises">The <see cref="RiseSearch.Anchors"/> of <see cref="UnannouncedRises.Find"/>.</param>
    public static MealAnnouncementProfile? Profile(
        IEnumerable<CarbEvent> carbs,
        IEnumerable<InsulinDose> doses,
        IEnumerable<EventAnchor> rises,
        IntervalSet analysed)
    {
        if (analysed.TotalMs <= 0)
            return null;

        var meals = Meals(carbs).Count(m => analysed.Contains(m));
        long[] manual = [.. doses.Where(d => !d.Automatic && d.Units > 0).Select(d => d.Mills).Order()];
        var inRange = rises.Where(r => analysed.Contains(r.Mills)).ToList();
        var withBolus = inRange.Count(r => EventAnchors.AnyWithin(manual, r.Mills - BolusBeforeRiseMs, r.Mills + BolusAfterRiseMs));

        var days = analysed.TotalMs / (double)DayMs;
        var mealsPerDay = meals / days;
        return new MealAnnouncementProfile
        {
            LoggedMeals = meals,
            UnannouncedRises = inRange.Count,
            UnannouncedRisesWithManualBolus = withBolus,
            Days = days,
            LoggedMealsPerDay = mealsPerDay,
            UnannouncedRisesPerDay = inRange.Count / days,
            Style = StyleOf(mealsPerDay),
        };
    }

    public static MealAnnouncementStyle StyleOf(double loggedMealsPerDay) =>
        loggedMealsPerDay >= AnnouncedMealsPerDay ? MealAnnouncementStyle.Announced
        : loggedMealsPerDay < UnannouncedMealsPerDay ? MealAnnouncementStyle.Unannounced
        : MealAnnouncementStyle.Partial;

    /// <summary>
    /// The start of each meal: carb entries with carbs, each within <see cref="MealMergeMs"/> of the
    /// one before, summed, kept at <see cref="MinimumMealGrams"/> or more.
    /// </summary>
    internal static List<long> Meals(IEnumerable<CarbEvent> carbs)
    {
        var starts = new List<long>();
        long start = 0, last = long.MinValue;
        double grams = 0;
        foreach (var carb in carbs.Where(c => c.Grams > 0).OrderBy(c => c.Mills))
        {
            if (last != long.MinValue && carb.Mills - last > MealMergeMs)
            {
                if (grams >= MinimumMealGrams)
                    starts.Add(start);
                grams = 0;
            }
            if (grams == 0)
                start = carb.Mills;
            grams += carb.Grams;
            last = carb.Mills;
        }
        if (last != long.MinValue && grams >= MinimumMealGrams)
            starts.Add(start);
        return starts;
    }
}
