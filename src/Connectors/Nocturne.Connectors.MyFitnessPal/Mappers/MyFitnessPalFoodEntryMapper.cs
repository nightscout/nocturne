using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyFitnessPal.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.MyFitnessPal.Mappers;

/// <summary>
///     Maps MyFitnessPal diary entries to connector food entry imports for the meal matching pipeline.
/// </summary>
public class MyFitnessPalFoodEntryMapper(ILogger logger)
{
    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    ///     Maps the entries consumed within the requested window; entries outside it are dropped, and so
    ///     is one with no carbs value, which <see cref="ConnectorFoodEntryImport.Carbs"/> cannot hold as unknown.
    /// </summary>
    /// <param name="clock">What the entries' local dates and times are read with.</param>
    /// <param name="mealNames">
    ///     Entry id to meal name, from <see cref="MyFitnessPalMealAttributor"/>. Entries missing
    ///     from it are imported without a meal name.
    /// </param>
    /// <param name="storedMealNames">
    ///     Entry id to stored meal name, which an entry missing from <paramref name="mealNames"/> and
    ///     reported without a time takes its hour from (<see cref="ConnectorFoodEntryImport.StoredMealName"/>).
    /// </param>
    /// <param name="withoutCarbs">Takes the entries in the window that have no carbs value.</param>
    public List<ConnectorFoodEntryImport> Map(
        IEnumerable<MfpFoodDiaryEntryNode> entries,
        MyFitnessPalClock clock,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyDictionary<string, string>? mealNames = null,
        IReadOnlyDictionary<string, string>? storedMealNames = null,
        ICollection<FeedRecord>? withoutCarbs = null)
    {
        var imports = new List<ConnectorFoodEntryImport>();

        foreach (var entry in entries)
        {
            if (!DateOnly.TryParse(entry.Date, CultureInfo.InvariantCulture, out var date))
            {
                _logger.LogWarning("Could not parse date {Date} from MFP diary", entry.Date);
                continue;
            }

            var mealName = mealNames?.GetValueOrDefault(entry.Id);
            var storedMealName = mealName is null ? storedMealNames?.GetValueOrDefault(entry.Id) : null;
            var (consumedAt, isTimeInferred) = ResolveConsumedAt(entry, date, mealName ?? storedMealName, clock);
            if (consumedAt < from || consumedAt > to)
                continue;

            var nutrition = entry.ConsumedNutrientSet;
            var food = entry.Food;

            if (nutrition?.Carbs is not { } carbs)
            {
                withoutCarbs?.Add(new FeedRecord(KeyOf(entry.Id), consumedAt.UtcDateTime, IsUnread: true));
                continue;
            }

            imports.Add(new ConnectorFoodEntryImport
            {
                ConnectorSource = DataSources.MyFitnessPalConnector,
                ExternalEntryId = entry.Id,
                ExternalFoodId = food?.Id ?? string.Empty,
                ConsumedAt = consumedAt,
                LoggedAt = TryParseTimestamp(entry.LoggedAt),
                MealName = mealName,
                StoredMealName = isTimeInferred ? storedMealName : null,
                Carbs = carbs,
                Protein = nutrition.Protein ?? 0,
                Fat = nutrition.Fat ?? 0,
                Energy = ToKilojoules(nutrition.Calories),
                Servings = PortionsEaten(entry),
                ServingDescription = FormatServingDescription(entry.ServingSize, entry.Quantity),
                IsTimeInferred = isTimeInferred,
                Food = MapFood(entry),
            });
        }

        return imports;
    }

    /// <summary>The key of a diary entry that could not be read (<see cref="UnreadRecord.Key"/>).</summary>
    internal static string KeyOf(string entryId) => UnreadRecord.KeyOf("entry", entryId);

    /// <summary>
    ///     The catalogue food of an entry, with its nutrients and the serving they are for, or null when
    ///     the entry does not tell which serving that is.
    /// </summary>
    /// <remarks>
    ///     A food has one nutrient set and several serving sizes, and a serving size's
    ///     <see cref="MfpServingSize.NutritionMultiplier"/> says how many times that set it holds, so the set is
    ///     for the serving with multiplier 1. The food is stored with that serving whatever serving was logged:
    ///     the food lines of earlier meals count in portions of the food, so a portion that followed the latest
    ///     entry would change what they mean.
    /// </remarks>
    private ConnectorFoodImport? MapFood(MfpFoodDiaryEntryNode entry)
    {
        if (entry.Food is not { NutrientSet: { Carbs: { } carbs } nutrients } food)
            return null;

        if (BaseServing(entry.ServingSize, food.ServingSizes) is not { } serving || ContradictsMultiplier(entry))
        {
            _logger.LogWarning("Stored no food for MFP entry {EntryId}: the serving its nutrients are for is not known", entry.Id);
            return null;
        }

        return new ConnectorFoodImport
        {
            ExternalId = food.Id,
            Name = food.Description ?? string.Empty,
            BrandName = food.Brand,
            Carbs = carbs,
            Protein = nutrients.Protein ?? 0,
            Fat = nutrients.Fat ?? 0,
            Energy = ToKilojoules(nutrients.Calories),
            Portion = serving.Amount,
            Unit = serving.Unit,
        };
    }

    /// <summary>
    ///     The serving with multiplier 1: the logged one, else the first the food lists, else the logged one
    ///     scaled down to it. An entry logged in no serving size is in the food's own serving, which then has no
    ///     size to name. Null when a logged one has no amount, unit or multiplier and the food lists none to use.
    /// </summary>
    private static (decimal Amount, string Unit)? BaseServing(MfpServingSize? logged, List<MfpServingSize>? listed)
    {
        MfpServingSize?[] candidates = [logged, .. listed ?? []];
        var serving = candidates.FirstOrDefault(s => IsUsable(s) && s!.NutritionMultiplier == 1)
                      ?? (IsUsable(logged) ? logged : null);
        if (serving is not null)
            return (serving.Amount / serving.NutritionMultiplier, serving.Unit!);

        // A unit left out is stored as grams, or keeps that of the food stored before.
        return logged is null ? (1, "serving") : null;

        static bool IsUsable(MfpServingSize? s) =>
            s is { Amount: > 0, NutritionMultiplier: > 0 } && !string.IsNullOrWhiteSpace(s.Unit);
    }

    /// <summary>
    ///     Whether the carbs the entry consumed show that the food's carbs are for the logged serving itself, and
    ///     not for the one with multiplier 1. A gram or less is the rounding of either value.
    /// </summary>
    private static bool ContradictsMultiplier(MfpFoodDiaryEntryNode entry)
    {
        if (entry is not { ConsumedNutrientSet.Carbs: { } consumed, Food.NutrientSet.Carbs: { } foodCarbs })
            return false;

        var off = Math.Abs(consumed - foodCarbs * ServingsWithMultiplierOne(entry));
        return off > 1 && off > Math.Abs(consumed - foodCarbs * entry.Quantity);
    }

    /// <summary>
    ///     How many times the entry holds the food's nutrient set. The entry can be linked to a food stored
    ///     earlier although <see cref="MapFood"/> gives none, so this follows the same decision.
    /// </summary>
    private static decimal PortionsEaten(MfpFoodDiaryEntryNode entry) =>
        ContradictsMultiplier(entry) ? entry.Quantity : ServingsWithMultiplierOne(entry);

    private static decimal ServingsWithMultiplierOne(MfpFoodDiaryEntryNode entry) =>
        entry.ServingSize is { NutritionMultiplier: > 0 } serving
            ? entry.Quantity * serving.NutritionMultiplier
            : entry.Quantity;

    /// <summary>
    ///     The graph reports energy in kilocalories whatever unit the account displays.
    /// </summary>
    private static decimal ToKilojoules(decimal? kilocalories) =>
        (kilocalories ?? 0) * NutritionConstants.KilojoulesPerKilocalorieDecimal;

    /// <summary>
    ///     Resolves the consumed-at time for an entry, preferring the time MyFitnessPal reports over
    ///     one derived from the meal name. Users can rename meals, so an unrecognised name falls
    ///     back to midday.
    /// </summary>
    /// <remarks>
    ///     Production sends <c>consumedAt</c> as a bare local time of day — <c>"09:13:00"</c>, with
    ///     no date — for most entries, and null for the rest. It has to be combined with the entry's
    ///     own <paramref name="date"/>: handing a time-only string to
    ///     <see cref="DateTimeOffset.TryParse(string, IFormatProvider, out DateTimeOffset)"/> yields
    ///     that time on the *current* date, which silently redates the entire history to the day of
    ///     the sync. Confirmed against the live graph: an entry dated 2025-05-23 with
    ///     <c>consumedAt</c> 13:12:00 has <c>loggedAt</c> 2025-05-23T03:12:10Z, exactly 13:12 at the
    ///     account's +10 offset, so the pair is a local date and a local wall-clock time.
    /// </remarks>
    /// <returns>
    ///     The resolved time, and whether it was inferred rather than reported. A reported time is
    ///     never inferred; a meal-name derivation always is, and must not overwrite a stored value —
    ///     see <see cref="ConnectorFoodEntryImport.IsTimeInferred"/>.
    /// </returns>
    public static (DateTimeOffset ConsumedAt, bool IsTimeInferred) ResolveConsumedAt(
        MfpFoodDiaryEntryNode entry,
        DateOnly date,
        string? mealName,
        MyFitnessPalClock clock)
    {
        if (TryParseLocalTimeOfDay(entry.ConsumedAt, out var timeOfDay))
            return (clock.ToInstant(date, timeOfDay), false);

        // Not the shape production sends, but honour a full instant if it ever does.
        if (entry.ConsumedAt != null
            && UploaderTimestamp.TryParse(entry.ConsumedAt, out var parsed))
            return (parsed.ToUniversalTime(), false);

        var mealHour = mealName?.ToLowerInvariant() switch
        {
            "breakfast" => 8,
            "lunch" => 12,
            "dinner" => 18,
            "snack" or "snacks" => 15,
            _ => 12,
        };

        return (clock.ToInstant(date, new TimeOnly(mealHour, 0)), true);
    }

    /// <summary>
    ///     Matches only a bare time of day, so a full timestamp falls through to instant parsing.
    /// </summary>
    private static bool TryParseLocalTimeOfDay(string? value, out TimeOnly timeOfDay)
    {
        timeOfDay = default;
        return !string.IsNullOrEmpty(value)
               && TimeOnly.TryParseExact(
                   value,
                   ["HH:mm:ss", "HH:mm:ss.FFF", "HH:mm"],
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.None,
                   out timeOfDay);
    }

    private static DateTimeOffset? TryParseTimestamp(string? timestamp)
    {
        if (string.IsNullOrEmpty(timestamp))
            return null;

        return UploaderTimestamp.TryParse(timestamp, out var result)
            ? result.ToUniversalTime()
            : null;
    }

    public static string? FormatServingDescription(MfpServingSize? servingSize, decimal quantity)
    {
        if (servingSize == null)
            return null;

        return quantity == 1
            ? $"{servingSize.Amount} {servingSize.Unit}"
            : $"{quantity} x {servingSize.Amount} {servingSize.Unit}";
    }
}
