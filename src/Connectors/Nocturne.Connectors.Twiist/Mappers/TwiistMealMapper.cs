using Microsoft.Extensions.Logging;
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
    /// <param name="stored">The rows held under <see cref="SharedStartIds"/>, by legacy id.</param>
    public IEnumerable<CarbIntake> MapMeals(
        List<TwiistMeal>? meals, IReadOnlyDictionary<string, CarbIntake>? stored = null) =>
        ByStart(meals)
            .SelectMany(sameStart => Named(sameStart.Key, sameStart.Value, stored ?? new Dictionary<string, CarbIntake>()))
            .Where(c => c != null)
            .Cast<CarbIntake>()
            .OrderBy(c => c.Mills)
            .ToList();

    /// <summary>The ids the meals that share their start time with another can be stored under.</summary>
    public IReadOnlyList<string> SharedStartIds(List<TwiistMeal>? meals) =>
        [.. ByStart(meals).Where(sameStart => sameStart.Value.Count > 1)
            .SelectMany(sameStart => IdsAt(sameStart.Key, sameStart.Value.Count))];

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
    /// The meals of one start time, each under the id that holds its carbs in <paramref name="stored"/> or, for a meal not
    /// stored or changed since, the next one left. The store writes a meal over the one of its id, so one given the id of
    /// another replaces it. Carbs a person changed say nothing of which meal of twiist they were.
    /// </summary>
    private IEnumerable<CarbIntake?> Named(
        DateTime start, List<TwiistMeal> meals, IReadOnlyDictionary<string, CarbIntake> stored)
    {
        var free = IdsAt(start, meals.Count).ToList();
        var ids = new Dictionary<TwiistMeal, string>(ReferenceEqualityComparer.Instance);
        foreach (var meal in meals)
            if (free.Find(id => stored.TryGetValue(id, out var row)
                    && row.EditedFields?.Contains(nameof(CarbIntake.Carbs)) != true
                    && row.Carbs == (double)meal.Grams!.Value) is { } held)
            {
                ids[meal] = held;
                free.Remove(held);
            }

        foreach (var meal in meals.Where(meal => !ids.ContainsKey(meal)))
        {
            ids[meal] = free[0];
            free.RemoveAt(0);
        }

        return meals.Select(meal => ConvertMeal(meal, start, ids[meal]));
    }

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
