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

    private static readonly TwiistUnnamedRecords<TwiistMeal, CarbIntake> Unnamed = new(
        (start, place) => place == 1 ? LegacyIds.Of("meal", start.ToMills()) : LegacyIds.Of("meal", start.ToMills(), place),
        meal => (double)meal.Grams!.Value,
        row => row.Carbs,
        row => ((IPersonEditable)row).HoldsEdit(nameof(CarbIntake.Carbs)));

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <param name="meals">The meals.</param>
    /// <param name="stored">The rows held under <see cref="StoredIds"/>, by legacy id.</param>
    public IEnumerable<CarbIntake> MapMeals(
        List<TwiistMeal>? meals, IReadOnlyDictionary<string, CarbIntake>? stored = null) =>
        ByStart(meals)
            .SelectMany(sameStart => Unnamed.Named(sameStart.Key, sameStart.Value, stored ?? new Dictionary<string, CarbIntake>())
                .Select(meal => ConvertMeal(meal.Record, sameStart.Key, meal.Id)))
            .Where(c => c != null)
            .Cast<CarbIntake>()
            .OrderBy(c => c.Mills)
            .ToList();

    /// <summary>The ids meals of these start times can be stored under.</summary>
    public IReadOnlyList<string> StoredIds(List<TwiistMeal>? meals) =>
        [.. ByStart(meals).SelectMany(sameStart => Unnamed.StoredIdsAt(sameStart.Key, sameStart.Value.Count))];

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
                .Concat(unread.SelectMany(start => Unnamed.StoredIdsAt(start, byStart.GetValueOrDefault(start)?.Count ?? 0)))
                .ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>How long before it starts a meal is taken to be entered at the most.</summary>
    private static readonly TimeSpan EnteredAhead = TimeSpan.FromHours(1);

    private static DateTime Newest(TwiistMeal meal) =>
        meal.AddedDate?.ToUniversalTime() is { } added && added > StartOf(meal) ? added : StartOf(meal)!.Value;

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
