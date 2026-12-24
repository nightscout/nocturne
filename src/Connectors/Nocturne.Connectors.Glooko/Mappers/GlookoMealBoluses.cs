using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>The history meals whose carbs the pump has too, because a person entered them for a bolus as well.</summary>
/// <param name="BolusOfMeal">The legacy id of the carbs of the bolus, by the legacy id of the meal.</param>
/// <param name="Undecided">
///     The legacy ids of the meals and bolus carbs with no partner that lie so near the start or end of what was read that a
///     partner can lie outside it.
/// </param>
/// <remarks>
/// The same grams within <see cref="GlookoGraphCarbs.Near"/> are one entry, one meal to one bolus. A pump whose clock
/// differs more has no partner here, and both stay.
/// </remarks>
public sealed record GlookoMealBoluses(IReadOnlyDictionary<string, string> BolusOfMeal, IReadOnlySet<string> Undecided)
{
    public static GlookoMealBoluses Pair(
        IReadOnlyList<CarbIntake> meals, IReadOnlyList<CarbIntake> ofBoluses, DateTime from, DateTime to)
    {
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (meal, bolus) in
            from meal in meals
            from bolus in ofBoluses
            let distance = (meal.Timestamp - bolus.Timestamp).Duration()
            where distance <= GlookoGraphCarbs.Near && Math.Abs(meal.Carbs - bolus.Carbs) < 0.01
            orderby distance, meal.Timestamp, meal.LegacyId, bolus.LegacyId
            select (meal.LegacyId!, bolus.LegacyId!))
        {
            if (!pairs.ContainsKey(meal) && taken.Add(bolus))
                pairs[meal] = bolus;
        }

        return new GlookoMealBoluses(pairs, meals.Concat(ofBoluses)
            .Where(carbs => GlookoGraphCarbs.IsAtTheEdge(carbs, from, to)
                && !pairs.ContainsKey(carbs.LegacyId!) && !taken.Contains(carbs.LegacyId!))
            .Select(carbs => carbs.LegacyId!).ToHashSet(StringComparer.Ordinal));
    }
}
