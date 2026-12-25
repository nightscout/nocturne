using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Twiist.Configurations;
using Nocturne.Connectors.Twiist.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Twiist.Mappers;

/// <summary>
/// Maps Twiist meal history to V4 CarbIntake models.
/// </summary>
public class TwiistMealMapper(ILogger logger)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<TwiistConnectorConfiguration>();

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <param name="meals">The meals.</param>
    /// <param name="stored">The rows held under <see cref="StoredIds"/>, by legacy id.</param>
    public IEnumerable<CarbIntake> MapMeals(
        List<TwiistMeal>? meals, IReadOnlyDictionary<string, CarbIntake>? stored = null) =>
        ByStart(meals)
            .SelectMany(sameStart => Named(sameStart.Key, sameStart.Value, stored ?? new Dictionary<string, CarbIntake>()))
            .Where(c => c != null)
            .Cast<CarbIntake>()
            .OrderBy(c => c.Mills)
            .ToList();

    /// <summary>
    /// The ids meals of these start times can be stored under. More than twiist sends now, since a meal it no longer
    /// sends stays stored.
    /// </summary>
    public IReadOnlyList<string> StoredIds(List<TwiistMeal>? meals) =>
        [.. ByStart(meals).SelectMany(sameStart => IdsAt(sameStart.Key, sameStart.Value.Count + MostRemoved))];

    /// <summary>
    /// What the history says of the stored meals, or null when it says nothing. <paramref name="mapped"/> are its meals as
    /// <see cref="MapMeals"/> names them, and <paramref name="lastDose"/> is the newest dose of the same package.
    /// </summary>
    /// <remarks>
    /// Its end is the newest time in the package: twiist lets go of old meals, so a newer one that is missing was removed.
    /// Nothing says whether it lets them go by the time they start at or were entered at. The range therefore begins at the
    /// later of the two for the oldest meal, and <see cref="EnteredAhead"/> after it, since a meal entered late or ahead
    /// would else have a range reach back past ones that are gone. At a start time with a meal that was not mapped, any
    /// stored one can be that meal, so all of them are named.
    /// </remarks>
    public SourceAnswer? AnswerOf(
        List<TwiistMeal>? meals, IReadOnlyList<CarbIntake> mapped, DateTime? lastDose)
    {
        if (meals is not { Count: > 0 } || meals.Exists(m => StartOf(m) is null))
            return null;

        var byStart = ByStart(meals);
        var unread = meals.Where(m => m.Grams is null).Select(m => StartOf(m)!.Value)
            .Concat(byStart.Where(sameStart => mapped.Count(c => c.Timestamp == sameStart.Key) < sameStart.Value.Count)
                .Select(sameStart => sameStart.Key))
            .Distinct();
        return new SourceAnswer(
            meals.Min(Newest) + EnteredAhead,
            new[] { lastDose, meals.Max(Newest) }.Max()!.Value.AddMilliseconds(1),
            mapped.Select(c => c.LegacyId!)
                .Concat(unread.SelectMany(start => IdsAt(start, (byStart.GetValueOrDefault(start)?.Count ?? 0) + MostRemoved)))
                .ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>How long before it starts a meal is taken to be entered at the most.</summary>
    private static readonly TimeSpan EnteredAhead = TimeSpan.FromHours(1);

    private static DateTime Newest(TwiistMeal meal) =>
        meal.AddedDate?.ToUniversalTime() is { } added && added > StartOf(meal) ? added : StartOf(meal)!.Value;

    /// <summary>A guess of how many meals of one start time are ever removed. One stored past it is not found again.</summary>
    private const int MostRemoved = 3;

    private static Dictionary<DateTime, List<TwiistMeal>> ByStart(List<TwiistMeal>? meals) =>
        (meals ?? [])
            .Where(m => m.Grams is > 0 && StartOf(m) is not null)
            .GroupBy(m => StartOf(m)!.Value)
            .ToDictionary(sameStart => sameStart.Key, sameStart => WithoutRepeats(sameStart).OrderBy(m => m.AddedDate).ToList());

    private static DateTime? StartOf(TwiistMeal meal) => (meal.StartDate ?? meal.AddedDate)?.ToUniversalTime();

    /// <summary>Meals alike in everything, the time they were entered included, are one entry listed twice.</summary>
    private static IEnumerable<TwiistMeal> WithoutRepeats(IEnumerable<TwiistMeal> meals) =>
        meals.GroupBy(m => m.AddedDate is null ? (object)m : (m.AddedDate, m.Grams, m.AbsorptionTimeSeconds, m.FoodType))
            .Select(repeats => repeats.First());

    /// <summary>
    /// The ids of <paramref name="count"/> meals that start at <paramref name="start"/>. Twiist gives a meal no id, so the
    /// first is the start time alone and each further one adds its number.
    /// </summary>
    private static IEnumerable<string> IdsAt(DateTime start, int count) =>
        Enumerable.Range(1, count).Select(place => place == 1
            ? LegacyIds.Of("meal", start.ToMills())
            : LegacyIds.Of("meal", start.ToMills(), place));

    /// <summary>
    /// The meals of one start time, each under the id that holds its carbs in <paramref name="stored"/>. A meal that no row
    /// holds is one twiist changed when as many are stored as are sent, and is written over the row that is left.
    /// Otherwise nothing says which row it was, so it takes an id that is free.
    /// </summary>
    /// <remarks>
    /// Carbs a person changed match no meal. When the counts differ, their row goes first to one that is left, which the store then does not
    /// write over them. Added beside them, the meal would count twice. A gap in the ids is a meal that a person
    /// deleted, which must not come back in the row of another.
    /// </remarks>
    private IEnumerable<CarbIntake?> Named(
        DateTime start, List<TwiistMeal> meals, IReadOnlyDictionary<string, CarbIntake> stored)
    {
        var rows = IdsAt(start, meals.Count + MostRemoved).Where(stored.ContainsKey).ToList();
        var sameCount = rows.SequenceEqual(IdsAt(start, meals.Count));
        var free = IdsAt(start, rows.Count > meals.Count ? meals.Count + MostRemoved : meals.Count)
            .Where(id => !stored.ContainsKey(id)).ToList();
        var ids = new Dictionary<TwiistMeal, string>(ReferenceEqualityComparer.Instance);
        foreach (var meal in meals)
            if (rows.Find(id => stored[id] is var row
                    && !HasCarbsOfPerson(row)
                    && row.Carbs == (double)meal.Grams!.Value) is { } held)
            {
                ids[meal] = held;
                rows.Remove(held);
            }

        var left = new Queue<string>(sameCount ? rows : [.. rows.Where(id => HasCarbsOfPerson(stored[id])), .. free]);
        foreach (var meal in meals.Where(meal => !ids.ContainsKey(meal)))
            if (left.TryDequeue(out var id))
                ids[meal] = id;

        return meals.Where(ids.ContainsKey).Select(meal => ConvertMeal(meal, start, ids[meal]));
    }

    private static bool HasCarbsOfPerson(CarbIntake row) => row.EditedFields?.Contains(nameof(CarbIntake.Carbs)) == true;

    private CarbIntake? ConvertMeal(TwiistMeal meal, DateTime start, string legacyId)
    {
        try
        {
            var absorptionMinutes = meal.AbsorptionTimeSeconds.HasValue
                ? (int)(meal.AbsorptionTimeSeconds.Value / 60m)
                : (int?)null;

            return new CarbIntake
            {
                Timestamp = start,
                LegacyId = legacyId,
                SyncIdentifier = legacyId,
                Device = DataSources.TwiistConnector,
                Carbs = (double)meal.Grams!.Value,
                AbsorptionTime = absorptionMinutes,
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OverflowException)
        {
            _logger.LogWarning(ex, "Error converting Twiist meal at {Date}", meal.StartDate);
            return null;
        }
    }
}
