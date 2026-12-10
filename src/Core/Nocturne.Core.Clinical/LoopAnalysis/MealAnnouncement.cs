using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// How a range's meals reached the loop: the meals logged with carbs, and the meal-like rises that
/// <see cref="UnannouncedRises"/> finds with no carbs logged, each per day of analysed time.
/// </summary>
public static class MealAnnouncement
{
    /// <summary>
    /// Carb entries this close to a meal's first entry are part of it: a meal logged food by food, or
    /// a second helping. Measured from the first entry, so entries logged through a long grazing
    /// session do not chain into one meal.
    /// </summary>
    public const long MealMergeMs = 30 * LocalSlotBinning.MinuteMs;

    /// <summary>The fewest grams a meal holds; below it, an entry is a hypo treatment or a nibble.</summary>
    public const double MinimumMealGrams = 10;

    /// <summary>How long before a rise starts a manual bolus is still the rise's.</summary>
    public const long BolusBeforeRiseMs = 60 * LocalSlotBinning.MinuteMs;

    /// <summary>How long after a rise starts a manual bolus is still the rise's.</summary>
    public const long BolusAfterRiseMs = 15 * LocalSlotBinning.MinuteMs;

    /// <summary>
    /// The least analysed time the per-day rates and the style are given for: a day. Over less, a
    /// single meal reads as many a day. The counts are given over any analysed time, since a
    /// history-clamped caller can analyse at most a day less the look-back.
    /// </summary>
    public const long MinimumAnalysedMs = DayMs;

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
    /// How far before a rise what decides it reaches: the carbs that announce it, the climb it would
    /// be merged into, found only after a stable stretch, and the bolus that counts as its.
    /// </summary>
    public static readonly long LookbackMs = Math.Max(
        UnannouncedRises.CarbsBeforeMs,
        Math.Max(UnannouncedRises.MergeMs + UnannouncedRises.StableMs, BolusBeforeRiseMs));

    /// <summary>The thresholds this profile and its rises apply.</summary>
    public static MealAnnouncementRules Rules() => new()
    {
        MealMergeMs = MealMergeMs,
        MinimumMealGrams = MinimumMealGrams,
        BolusBeforeRiseMs = BolusBeforeRiseMs,
        BolusAfterRiseMs = BolusAfterRiseMs,
        MinimumAnalysedMs = MinimumAnalysedMs,
        StableMs = UnannouncedRises.StableMs,
        RiseMgdl = UnannouncedRises.RiseMgdl,
        RiseWindowMs = UnannouncedRises.RiseWindowMs,
        CarbsBeforeMs = UnannouncedRises.CarbsBeforeMs,
        CarbsAfterMs = UnannouncedRises.CarbsAfterMs,
    };

    /// <summary>
    /// The profile over <paramref name="analysed"/>, finding the rises itself; null where nothing is
    /// analysed. For a history-clamped caller the analysed time
    /// starts <see cref="LookbackMs"/> after the visible edge, since before it a rise could not be
    /// told from a meal.
    /// </summary>
    /// <param name="series">Must reach <see cref="LookbackMs"/> before the analysed time.</param>
    /// <param name="exclusions">Data exclusions, whose readings never qualify.</param>
    /// <param name="requireCorroboration">
    /// Count only the rises the loop answered (<see cref="UnannouncedRises.CorroborationBasalHours"/>),
    /// for a page whose own rises are read that way.
    /// </param>
    public static MealAnnouncementProfile? Profile(
        DailyProfileInputs series, IntervalSet exclusions, IntervalSet analysed, bool requireCorroboration = false)
    {
        var readable = VisibleHistory.ReadableFrom(series.HistoryVisibleFrom, LookbackMs);
        if (readable != long.MinValue)
            analysed = analysed.Intersect(IntervalSet.Of(readable, long.MaxValue));
        var events = new EventSeries(series, exclusions);
        var rises = UnannouncedRises.Find(
            events.Readings, exclusions, series.Carbs, events.Insulin, requireCorroboration, events.CobAt);
        return Profile(series.Carbs, events.Insulin.Doses, rises.Anchors, analysed);
    }

    /// <summary>
    /// The profile over <paramref name="analysed"/>: the meals and rises that start in it, and per day
    /// of it where at least <see cref="MinimumAnalysedMs"/> is analysed; null where nothing is.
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
        var rated = analysed.TotalMs >= MinimumAnalysedMs;
        double? mealsPerDay = rated ? meals / days : null;
        return new MealAnnouncementProfile
        {
            LoggedMeals = meals,
            UnannouncedRises = inRange.Count,
            UnannouncedRisesWithManualBolus = withBolus,
            Days = days,
            LoggedMealsPerDay = mealsPerDay,
            UnannouncedRisesPerDay = rated ? inRange.Count / days : null,
            Style = mealsPerDay is { } perDay ? StyleOf(perDay) : null,
        };
    }

    public static MealAnnouncementStyle StyleOf(double loggedMealsPerDay) =>
        loggedMealsPerDay >= AnnouncedMealsPerDay ? MealAnnouncementStyle.Announced
        : loggedMealsPerDay < UnannouncedMealsPerDay ? MealAnnouncementStyle.Unannounced
        : MealAnnouncementStyle.Partial;

    /// <summary>
    /// The start of each meal: carb entries with carbs, each within <see cref="MealMergeMs"/> of the
    /// meal's first entry, summed, kept at <see cref="MinimumMealGrams"/> or more.
    /// </summary>
    internal static List<long> Meals(IEnumerable<CarbEvent> carbs) =>
        [.. GroupIntoMeals(carbs.Where(c => c.Grams > 0).OrderBy(c => c.Mills), c => c.Mills)
            .Where(meal => meal.Sum(c => c.Grams) >= MinimumMealGrams)
            .Select(meal => meal[0].Mills)];

    /// <summary>
    /// Carb entries grouped into meals: an entry within <see cref="MealMergeMs"/> of the open meal's
    /// first entry joins it, and any later one starts the next meal.
    /// </summary>
    /// <param name="entries">In time order.</param>
    internal static IEnumerable<List<T>> GroupIntoMeals<T>(IEnumerable<T> entries, Func<T, long> millsOf)
    {
        List<T>? meal = null;
        foreach (var entry in entries)
        {
            if (meal is not null && millsOf(entry) - millsOf(meal[0]) > MealMergeMs)
            {
                yield return meal;
                meal = null;
            }
            (meal ??= []).Add(entry);
        }
        if (meal is not null)
            yield return meal;
    }
}
