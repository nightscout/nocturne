using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>What the points of the graph series carbAll are, beside the history meals and the carbs of boluses.</summary>
/// <param name="OfMeals">The points that are carbs of a meal.</param>
/// <param name="OfBoluses">The points that are carbs of a bolus, or of a meal and a bolus together.</param>
/// <param name="Alone">The other points.</param>
/// <remarks>
/// No captured answer shows what the series holds, so this is a guess: a point belongs to the known carbs near it until
/// their grams are used up, and one with more grams than are left is an entry of its own.
/// </remarks>
public sealed record GlookoGraphCarbs(
    IReadOnlyList<CarbIntake> OfMeals, IReadOnlyList<CarbIntake> OfBoluses, IReadOnlyList<CarbIntake> Alone)
{
    /// <summary>How far a point can be from the carbs it draws.</summary>
    public static readonly TimeSpan Near = TimeSpan.FromMinutes(15);

    /// <summary>The grams a point can have beyond those left, since Glooko can round either.</summary>
    private const double Rounding = 1;

    public static GlookoGraphCarbs Sort(
        IReadOnlyList<CarbIntake> points, IReadOnlyList<CarbIntake> meals, IReadOnlyList<CarbIntake> ofBoluses)
    {
        List<Known> known =
            [.. meals.Select(meal => new Known(meal, IsMeal: true)), .. ofBoluses.Select(carbs => new Known(carbs, IsMeal: false))];
        List<CarbIntake> asMeal = [], asBolus = [], alone = [];

        // The point nearest to its carbs takes them first, so a snack before a lunch does not use up the lunch.
        foreach (var point in points
            .OrderBy(point => known.Select(carbs => carbs.Distance(point)).DefaultIfEmpty(TimeSpan.MaxValue).Min())
            .ThenBy(point => point.Timestamp).ThenByDescending(point => point.Carbs))
        {
            var near = known.Where(carbs => carbs.Distance(point) <= Near)
                .OrderBy(carbs => carbs.Distance(point)).ThenBy(carbs => Math.Abs(carbs.Left - point.Carbs)).ToList();
            if (near.Count == 0 || near.Sum(carbs => carbs.Left) + Rounding < point.Carbs)
            {
                alone.Add(point);
                continue;
            }

            var (rest, ofMeal) = (point.Carbs, true);
            foreach (var carbs in near.TakeWhile(_ => rest > 0))
            {
                var taken = Math.Min(carbs.Left, rest);
                carbs.Left -= taken;
                rest -= taken;
                ofMeal &= carbs.IsMeal || taken == 0;
            }

            (ofMeal ? asMeal : asBolus).Add(point);
        }

        return new GlookoGraphCarbs(asMeal, asBolus, alone);
    }

    private sealed record Known(CarbIntake Carbs, bool IsMeal)
    {
        public double Left { get; set; } = Carbs.Carbs;

        public TimeSpan Distance(CarbIntake point) => (point.Timestamp - Carbs.Timestamp).Duration();
    }
}
