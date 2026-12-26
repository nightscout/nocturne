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
    ///     Maps the entries consumed within the requested window; entries outside it are dropped.
    ///     A nutrient MyFitnessPal does not send is unknown, not 0.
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
    /// <param name="moved">
    ///     Ids of the entries stored on another local day than the diary has them on. The hour of one with no time
    ///     is a guess, so it is kept when any part of its day is in the window.
    /// </param>
    public List<ConnectorFoodEntryImport> Map(
        IEnumerable<MfpFoodDiaryEntryNode> entries,
        MyFitnessPalClock clock,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyDictionary<string, string>? mealNames = null,
        IReadOnlyDictionary<string, string>? storedMealNames = null,
        IReadOnlySet<string>? moved = null)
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
            var goesToItsDay = isTimeInferred && moved?.Contains(entry.Id) == true && clock.Overlaps(date, from, to);
            if ((consumedAt < from || consumedAt > to) && !goesToItsDay)
                continue;

            var nutrition = entry.ConsumedNutrientSet;
            var food = entry.Food;

            imports.Add(new ConnectorFoodEntryImport
            {
                ConnectorSource = DataSources.MyFitnessPalConnector,
                ExternalEntryId = entry.Id,
                ExternalFoodId = food?.Id ?? string.Empty,
                ConsumedAt = consumedAt,
                LoggedAt = TryParseTimestamp(entry.LoggedAt),
                MealName = mealName,
                StoredMealName = isTimeInferred ? storedMealName : null,
                Carbs = nutrition?.Carbs,
                Protein = nutrition?.Protein,
                Fat = nutrition?.Fat,
                Energy = ToKilojoules(nutrition?.Calories),
                Servings = PortionsEaten(entry) ?? 0,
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
    ///     The key of a diary entry with no usable date. Any date ends it, also one outside the window, where
    ///     <see cref="KeyOf"/> stands until the entry is imported.
    /// </summary>
    internal static string UndatedKeyOf(string entryId) => UnreadRecord.KeyOf("undated", entryId);

    /// <summary>
    ///     Stands for the <paramref name="count"/> diary entries that came with no id. Nothing tells one of them from
    ///     another, so each is only a number. A read of the whole diary that has none ends them all.
    /// </summary>
    internal static List<FeedRecord> WithoutId(int count) =>
        [.. Enumerable.Range(1, count).Select(n => new FeedRecord(UnreadRecord.KeyOf("entry-without-id", n), At: null, IsUnread: true))];

    /// <summary>
    ///     The catalogue food of an entry, with its nutrients and the serving they are for. It has only a name
    ///     when the entry does not tell which serving that is or how many of it were eaten, or the food has no carbs value.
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
        if (entry.Food is not { } food)
            return null;

        var named = new ConnectorFoodImport
        {
            ExternalId = food.Id,
            Name = food.Description ?? string.Empty,
            BrandName = food.Brand,
        };
        if (food.NutrientSet is not { Carbs: not null } nutrients)
            return named;

        if (ServingsWithMultiplierOne(entry) is null
            || BaseServing(entry.ServingSize, food.ServingSizes) is not { } serving
            || ContradictsMultiplier(entry))
        {
            _logger.LogWarning("Stored no food for MFP entry {EntryId}: the serving its nutrients are for is not known", entry.Id);
            return named;
        }

        named.Carbs = nutrients.Carbs;
        named.Protein = nutrients.Protein;
        named.Fat = nutrients.Fat;
        named.Energy = ToKilojoules(nutrients.Calories);
        named.Portion = serving.Amount;
        named.Unit = serving.Unit;
        return named;
    }

    /// <summary>
    ///     The serving with multiplier 1: the logged one, else the first the food lists, else the logged one
    ///     scaled down to it. An entry logged in no serving size is in the food's own serving, which then has no
    ///     size to name. Null when a logged one has no amount, unit or multiplier and the food lists none to use.
    /// </summary>
    private static (decimal Amount, string Unit)? BaseServing(MfpServingSize? logged, List<MfpServingSize>? listed)
    {
        MfpServingSize?[] candidates = [logged, .. listed ?? []];
        var usable = candidates
            .Where(s => s is { Amount: > 0, NutritionMultiplier: > 0 } && !string.IsNullOrWhiteSpace(s.Unit))
            .ToList();
        var serving = usable.FirstOrDefault(s => s!.NutritionMultiplier == 1) ?? usable.FirstOrDefault(s => s == logged);
        if (serving is { Amount: { } amount, NutritionMultiplier: { } multiplier, Unit: { } unit })
            return (amount / multiplier, unit);

        // A unit left out is stored as grams, or keeps that of the food stored before.
        return logged is null ? (1, "serving") : null;
    }

    /// <summary>
    ///     Whether the carbs the entry consumed show that the food's carbs are for the logged serving itself, and
    ///     not for the one with multiplier 1. A gram or less is the rounding of either value.
    /// </summary>
    private static bool ContradictsMultiplier(MfpFoodDiaryEntryNode entry)
    {
        if (entry is not { ConsumedNutrientSet.Carbs: { } consumed, Food.NutrientSet.Carbs: { } foodCarbs, Quantity: { } quantity }
            || ServingsWithMultiplierOne(entry) is not { } servings)
            return false;

        var off = Math.Abs(consumed - foodCarbs * servings);
        return off > 1 && off > Math.Abs(consumed - foodCarbs * quantity);
    }

    /// <summary>
    ///     How many times the entry holds the food's nutrient set. The entry can be linked to a food stored
    ///     earlier although <see cref="MapFood"/> gives none, so this follows the same decision. Null when the
    ///     entry does not tell.
    /// </summary>
    private static decimal? PortionsEaten(MfpFoodDiaryEntryNode entry) =>
        ContradictsMultiplier(entry) ? entry.Quantity : ServingsWithMultiplierOne(entry);

    private static decimal? ServingsWithMultiplierOne(MfpFoodDiaryEntryNode entry) =>
        entry.ServingSize switch
        {
            null => entry.Quantity,
            { NutritionMultiplier: > 0 and var multiplier } => entry.Quantity * multiplier,
            _ => null,
        };

    /// <summary>
    ///     The graph reports energy in kilocalories whatever unit the account displays.
    /// </summary>
    private static decimal? ToKilojoules(decimal? kilocalories) =>
        kilocalories * NutritionConstants.KilojoulesPerKilocalorieDecimal;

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
    ///     the sync. So a text with no full date is never read as an instant, and one that is no plain
    ///     time of day either counts as not reported. Confirmed against the live graph: an entry dated 2025-05-23 with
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
        if (entry.ConsumedAt is { Length: > 10 } text
            && DateOnly.TryParseExact(text.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            && UploaderTimestamp.TryParse(text, out var parsed))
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
                   ["H:mm:ss", "H:mm:ss.FFFFFFF", "H:mm"],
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

    public static string? FormatServingDescription(MfpServingSize? servingSize, decimal? quantity)
    {
        if (servingSize?.Amount is not { } amount || quantity is null)
            return null;

        return quantity == 1
            ? $"{amount} {servingSize.Unit}"
            : $"{quantity} x {amount} {servingSize.Unit}";
    }
}
