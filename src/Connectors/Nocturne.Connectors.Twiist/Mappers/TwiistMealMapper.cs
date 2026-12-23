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

    public IEnumerable<CarbIntake> MapMeals(List<TwiistMeal>? meals)
    {
        if (meals == null || meals.Count == 0) return [];

        return meals
            .Where(m => m.Grams is > 0)
            .GroupBy(StartOf)
            .SelectMany(sameStart => WithoutRepeats(sameStart)
                .OrderBy(m => m.AddedDate)
                .Select((m, i) => ConvertMeal(m, i + 1)))
            .Where(c => c != null)
            .Cast<CarbIntake>()
            .OrderBy(c => c.Mills)
            .ToList();
    }

    private static DateTime? StartOf(TwiistMeal meal) => (meal.StartDate ?? meal.AddedDate)?.ToUniversalTime();

    /// <summary>Meals alike in everything, the time they were entered included, are one entry listed twice.</summary>
    private static IEnumerable<TwiistMeal> WithoutRepeats(IEnumerable<TwiistMeal> meals) =>
        meals.GroupBy(m => m.AddedDate is null ? (object)m : (m.AddedDate, m.Grams, m.AbsorptionTimeSeconds, m.FoodType))
            .Select(repeats => repeats.First());

    /// <param name="meal">The meal.</param>
    /// <param name="place">
    /// Its place, from 1, among the meals with its start time, in the order they were entered. Twiist gives a meal no id,
    /// so the id is its start time, and from the second meal on also this place.
    /// </param>
    private CarbIntake? ConvertMeal(TwiistMeal meal, int place)
    {
        try
        {
            var timestamp = StartOf(meal);
            if (timestamp == null || meal.Grams == null)
                return null;

            var absorptionMinutes = meal.AbsorptionTimeSeconds.HasValue
                ? (int)(meal.AbsorptionTimeSeconds.Value / 60m)
                : (int?)null;

            return new CarbIntake
            {
                Timestamp = timestamp.Value,
                LegacyId = place == 1
                    ? LegacyIds.Of("meal", timestamp.Value.ToMills())
                    : LegacyIds.Of("meal", timestamp.Value.ToMills(), place),
                Device = DataSources.TwiistConnector,
                Carbs = (double)meal.Grams.Value,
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
