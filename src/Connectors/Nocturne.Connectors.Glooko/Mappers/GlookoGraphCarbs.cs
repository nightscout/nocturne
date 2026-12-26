using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>What the points of the graph series carbAll are, beside the history meals and the carbs of boluses.</summary>
/// <param name="OfMeals">The points that are carbs of a meal.</param>
/// <param name="OfBoluses">The points that are carbs of a bolus, or of a meal and a bolus together.</param>
/// <param name="Alone">The other points.</param>
/// <param name="InTheMargin">The points of any kind that belong to another window (<see cref="IsInTheMargin"/>).</param>
/// <remarks>
/// No captured answer shows what the series holds, so this is a guess: a point belongs to the known carbs near it until
/// their grams are used up, and one with more grams than are left is an entry of its own.
/// </remarks>
public sealed record GlookoGraphCarbs(
    IReadOnlyList<CarbIntake> OfMeals, IReadOnlyList<CarbIntake> OfBoluses, IReadOnlyList<CarbIntake> Alone,
    IReadOnlyList<CarbIntake> InTheMargin)
{
    /// <summary>How far a point can be from the carbs it draws.</summary>
    public static readonly TimeSpan Near = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How far beyond a window a sync reads: twice <see cref="Near"/>, for the carbs near the edge and for those that
    /// compete for them.
    /// </summary>
    public static readonly TimeSpan Margin = 2 * Near;

    /// <summary>The grams a point can have beyond those left, since Glooko can round either.</summary>
    private const double Rounding = 1;

    public static GlookoGraphCarbs Sort(
        IReadOnlyList<CarbIntake> points, IReadOnlyList<CarbIntake> meals, IReadOnlyList<CarbIntake> ofBoluses,
        DateTime from, DateTime to)
    {
        List<Known> known =
            [.. meals.Select(meal => new Known(meal, IsMeal: true)), .. ofBoluses.Select(carbs => new Known(carbs, IsMeal: false))];
        List<CarbIntake> asMeal = [], asBolus = [], alone = [], margin = [];

        // The point with the grams of its carbs, then the nearest one, takes them first, so a snack before a lunch does
        // not use up the lunch. A point sent twice is one point: it is stored once.
        foreach (var point in points
            .DistinctBy(point => (point.Timestamp, point.Carbs))
            .OrderByDescending(point => known.Any(carbs => carbs.Distance(point) <= Near && carbs.HasGramsOf(point)))
            .ThenBy(point => known.Select(carbs => carbs.Distance(point)).DefaultIfEmpty(TimeSpan.MaxValue).Min())
            .ThenBy(point => point.Timestamp).ThenByDescending(point => point.Carbs))
        {
            var near = known.Where(carbs => carbs.Distance(point) <= Near)
                .OrderByDescending(carbs => carbs.HasGramsOf(point)).ThenBy(carbs => carbs.Distance(point)).ToList();
            var left = near.Sum(carbs => carbs.Left);
            if (left <= 0 || left + Rounding < point.Carbs)
            {
                (IsInTheMargin(point, from, to) ? margin : alone).Add(point);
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

            (IsInTheMargin(point, from, to) ? margin : ofMeal ? asMeal : asBolus).Add(point);
        }

        return new GlookoGraphCarbs(asMeal, asBolus, alone, margin);
    }

    /// <summary>
    /// Whether <paramref name="carbs"/> were read only to compare them with those of the window from
    /// <paramref name="from"/> to <paramref name="to"/>. What they are compared with can lie outside what was read.
    /// </summary>
    internal static bool IsInTheMargin(CarbIntake carbs, DateTime from, DateTime to) =>
        (carbs.Timestamp < from && carbs.Timestamp >= from - Margin) || (carbs.Timestamp > to && carbs.Timestamp <= to + Margin);

    private sealed record Known(CarbIntake Carbs, bool IsMeal)
    {
        public double Left { get; set; } = Carbs.Carbs;

        public bool HasGramsOf(CarbIntake point) => Left > 0 && Math.Abs(Left - point.Carbs) <= Rounding;

        public TimeSpan Distance(CarbIntake point) => (point.Timestamp - Carbs.Timestamp).Duration();
    }
}
