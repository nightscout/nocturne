using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>The history meals whose carbs the pump has too, because a person entered them for a bolus as well.</summary>
/// <param name="BolusOfMeal">
///     The id of the carbs of the bolus, by the legacy id of the meal. It is the sync key (<see cref="KeyOf"/>) until
///     <see cref="FollowStored"/> makes it the legacy id.
/// </param>
/// <param name="InTheMargin">
///     The keys (<see cref="KeyOf"/>) of the meals and bolus carbs that belong to another window, alone or with their partner
///     (<see cref="GlookoGraphCarbs.IsInTheMargin"/>).
/// </param>
/// <remarks>
/// The same grams within <see cref="GlookoGraphCarbs.Near"/> are one entry, one meal to one bolus. A pump whose clock
/// differs more has no partner here, and both stay. A bolus whose amount Glooko changed keeps the row and the legacy id
/// it had (<see cref="GlookoChangedDoses"/>), so only its sync key names it in every sync.
/// </remarks>
public sealed record GlookoMealBoluses(IReadOnlyDictionary<string, string> BolusOfMeal, IReadOnlySet<string> InTheMargin)
{
    public static GlookoMealBoluses Pair(
        IReadOnlyList<CarbIntake> meals, IReadOnlyList<CarbIntake> ofBoluses, DateTime from, DateTime to)
    {
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var margin = meals.Concat(ofBoluses).Where(carbs => GlookoGraphCarbs.IsInTheMargin(carbs, from, to))
            .Select(KeyOf).ToHashSet(StringComparer.Ordinal);
        foreach (var (meal, bolus) in
            from meal in meals
            from bolus in ofBoluses
            let distance = (meal.Timestamp - bolus.Timestamp).Duration()
            where distance <= GlookoGraphCarbs.Near && Math.Abs(meal.Carbs - bolus.Carbs) < 0.01
            orderby distance, meal.Timestamp, KeyOf(meal), KeyOf(bolus)
            select (KeyOf(meal), KeyOf(bolus)))
        {
            if (!pairs.ContainsKey(meal) && taken.Add(bolus))
                pairs[meal] = bolus;
        }

        foreach (var (meal, bolus) in pairs.Where(pair => margin.Contains(pair.Key) != margin.Contains(pair.Value)))
            margin.ExceptWith([meal, bolus]);

        return new GlookoMealBoluses(pairs, margin);
    }

    /// <summary>What names a meal, which has a legacy id alone, or the carbs of a bolus.</summary>
    public static string KeyOf(CarbIntake carbs) => carbs.SyncIdentifier ?? carbs.LegacyId!;

    /// <summary>
    /// The pairs with each bolus under the legacy id its carbs have in the store, which the record in
    /// <paramref name="carbs"/> takes too. A meal whose bolus has no such id, or was taken out of
    /// <paramref name="carbs"/> because the store did not take its change, is taken out as well: it could not be told
    /// that the two are one, and the next sync tries again.
    /// </summary>
    public GlookoMealBoluses FollowStored(List<CarbIntake> carbs, IEnumerable<CarbIntake> stored)
    {
        var storedIds = stored.Where(row => row is { SyncIdentifier: not null, LegacyId: not null })
            .GroupBy(row => row.SyncIdentifier!, StringComparer.Ordinal)
            .ToDictionary(rows => rows.Key, rows => rows.First().LegacyId!, StringComparer.Ordinal);
        var followed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (meal, bolus) in BolusOfMeal)
        {
            var record = carbs.Find(intake => intake.SyncIdentifier == bolus);
            if (record is not null && storedIds.TryGetValue(bolus, out var storedId))
                record.LegacyId = storedId;
            if (record?.LegacyId is { } id)
                followed[meal] = id;
            else
                carbs.RemoveAll(intake => KeyOf(intake) == meal);
        }

        return this with { BolusOfMeal = followed };
    }

    /// <summary>Takes both halves of every pair out of <paramref name="carbs"/>, for a run that cannot settle them.</summary>
    public GlookoMealBoluses TakeOut(List<CarbIntake> carbs)
    {
        carbs.RemoveAll(intake => KeyOf(intake) is var key && (BolusOfMeal.ContainsKey(key) || BolusOfMeal.Values.Contains(key)));
        return this with { BolusOfMeal = new Dictionary<string, string>() };
    }
}
