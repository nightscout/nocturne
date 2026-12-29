using System.Diagnostics.CodeAnalysis;
using Nocturne.Connectors.Glooko.Models;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>What the store has under one number of a <see cref="GlookoFoodGroup"/>.</summary>
/// <param name="Name">
/// The name of the food entry, empty when the entry has none, or null when there is no entry to read it from.
/// </param>
/// <param name="HoldsCarbs">Whether carbs are stored under the number, or a person deleted them.</param>
/// <param name="CarbsDeleted">Whether a person deleted them.</param>
public sealed record GlookoStoredFood(string? Name, bool HoldsCarbs, bool CarbsDeleted);

/// <summary>
/// The foods of one answer that have no guid and share the time and the carbs Glooko sent, in a stable order. All that
/// their ids can tell apart is a number.
/// </summary>
/// <param name="FoodDate">The time as Glooko sent it, which the ids hold.</param>
/// <param name="CorrectedDate">The instant that is.</param>
/// <param name="Carbs">The carbs of each food.</param>
/// <param name="Foods">The foods, each with the name its entry gets.</param>
/// <param name="Deleted">Those of them Glooko deleted. An answer that has any here holds every food of the time.</param>
public sealed record GlookoFoodGroup(
    DateTime FoodDate, DateTime CorrectedDate, double Carbs, IReadOnlyList<(GlookoFood Food, string Name)> Foods,
    IReadOnlyList<(GlookoFood Food, string Name)> Deleted)
{
    /// <summary>
    /// How many free numbers a search for the stored foods passes before it ends. The numbers of foods that were deleted
    /// before are free again, and a deleted food can be stored above them.
    /// </summary>
    public int FreeNumbers => Foods.Count + (Deleted.Count > 0 ? Deleted.Count + 10 : 0);

    public string EntryId(int number) => GlookoV4TreatmentMapper.FoodEntryExternalId(null, FoodDate, Carbs, number);

    public string CarbIntakeId(int number) => GlookoV4TreatmentMapper.FoodCarbIntakeLegacyId(null, FoodDate, Carbs, number);
}

/// <summary>
/// The number each food without a guid is stored under, settled against what is stored, so a food that comes in a later
/// sync takes neither the row of another food nor a second row of its own.
/// </summary>
/// <remarks>
/// A food takes the number whose entry has its name. An answer that holds every food of the time then gives the numbers
/// that are left to its other foods, because a food that lost its name was renamed or removed at Glooko. An answer that
/// can be a part says nothing of the stored foods it lacks, so a food that can be one of them is left out and counted.
/// A deleted food takes a stored number too, its row to remove: the one with its name, else one that no live food took.
/// </remarks>
public sealed class GlookoFoodNumbers
{
    private readonly Dictionary<GlookoFood, int?> _numbers = new(ReferenceEqualityComparer.Instance);
    private readonly List<(string LegacyId, DateTime At)> _stored = [];
    private readonly HashSet<string> _carbIntakeIds = new(StringComparer.Ordinal);

    /// <summary>The foods that took the number of a stored food with their name.</summary>
    public int SameName { get; private set; }

    /// <summary>The foods with no number, since they cannot be told apart from a stored one.</summary>
    public int LeftOut { get; private set; }

    /// <summary>The carb intakes that can be stored for the groups, each with the time Glooko's now is.</summary>
    public IReadOnlyList<(string LegacyId, DateTime At)> StoredCarbIntakes => _stored;

    /// <summary>The legacy ids of the carb intakes of the numbered foods.</summary>
    public IReadOnlySet<string> CarbIntakeIds => _carbIntakeIds;

    /// <summary>Whether <paramref name="food"/> has a number, or none was settled for it because it has a guid.</summary>
    public bool TryGet(GlookoFood food, [NotNullWhen(true)] out int? number)
    {
        if (!_numbers.TryGetValue(food, out number))
            number = 0;
        return number is not null;
    }

    /// <param name="stored">What the store has, by number, up to <see cref="GlookoFoodGroup.FreeNumbers"/>.</param>
    /// <param name="holdsAll">Whether the answer holds every food of the time.</param>
    /// <param name="storesCarbs">
    /// Whether the run stores carbs. An entry with no name and no carbs then takes those of a food with no name: a save
    /// that failed in part left it so, and no stored carbs are at stake.
    /// </param>
    public void Settle(GlookoFoodGroup group, IReadOnlyDictionary<int, GlookoStoredFood> stored, bool holdsAll, bool storesCarbs)
    {
        holdsAll |= group.Deleted.Count > 0;
        var left = new SortedDictionary<int, GlookoStoredFood>(stored.ToDictionary());
        var next = 0;
        _stored.AddRange(stored.Keys.Select(number => (group.CarbIntakeId(number), group.CorrectedDate)));

        var rest = new List<(GlookoFood Food, string Name)>();
        foreach (var food in group.Foods)
        {
            if (food.Name.Length > 0 && Take(row => SameNameAs(food.Name, row)) is { } number)
            {
                Give(food.Food, number);
                SameName++;
            }
            else
            {
                rest.Add(food);
            }
        }

        var deleted = group.Deleted.ToLookup(food => food.Name.Length > 0 && Remove(food.Food, row => SameNameAs(food.Name, row)));

        // A food without a name first: the entry it completes has none.
        foreach (var (food, name) in rest.OrderBy(food => food.Name.Length > 0).ToList())
        {
            // Carbs a person deleted belong to the food they were stored for, so they must not take a new one with them.
            var number = holdsAll
                ? Take(row => !(row.CarbsDeleted && IsNamed(row) && name.Length > 0)) ?? NextFree()
                : Take(row => storesCarbs && name.Length == 0 && row is { Name: not null, HoldsCarbs: false } && !IsNamed(row))
                    ?? (stored.Count == 0 || name.Length > 0 && left.Values.All(IsNamed) ? NextFree() : null);
            Give(food, number);
            if (number is null)
                LeftOut++;
        }

        foreach (var (food, _) in deleted[false])
            Remove(food, _ => true);

        // A row whose carbs are gone already has nothing left to remove.
        bool Remove(GlookoFood food, Func<GlookoStoredFood, bool> fits)
        {
            var number = Take(row => fits(row) && row is { HoldsCarbs: true, CarbsDeleted: false }) ?? Take(fits);
            _numbers[food] = number;
            return number is not null;
        }

        int? Take(Func<GlookoStoredFood, bool> fits)
        {
            foreach (var (number, row) in left)
            {
                if (!fits(row))
                    continue;
                left.Remove(number);
                return number;
            }

            return null;
        }

        int NextFree()
        {
            while (stored.ContainsKey(next))
                next++;
            return next++;
        }

        void Give(GlookoFood food, int? number)
        {
            _numbers[food] = number;
            if (number is { } given)
                _carbIntakeIds.Add(group.CarbIntakeId(given));
        }
    }

    private static bool IsNamed(GlookoStoredFood row) => !string.IsNullOrWhiteSpace(row.Name);

    private static bool SameNameAs(string name, GlookoStoredFood row) =>
        string.Equals(name, row.Name?.Trim(), StringComparison.OrdinalIgnoreCase);
}
