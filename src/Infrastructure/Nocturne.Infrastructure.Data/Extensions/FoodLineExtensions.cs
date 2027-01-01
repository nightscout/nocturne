using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>Which food line of a carb intake a food entry was made into.</summary>
internal static class FoodLineExtensions
{
    /// <summary>The food lines that were made from <paramref name="entries"/>, each with its entry.</summary>
    /// <remarks>
    /// A line has the id of its entry. An older one has an id of its own, and is known by the food and the carbs of an
    /// entry that is matched to its carb intake and has no line with its id. Such an entry has one line, the first, so an
    /// equal food that a person added stays apart.
    /// </remarks>
    public static async Task<IReadOnlyList<MealFood>> EntryLinesAsync(
        this NocturneDbContext db, IQueryable<ConnectorFoodEntryEntity> entries, CancellationToken ct)
    {
        var made = await entries.AsNoTracking().OrderBy(entry => entry.Id)
            .Select(entry => new { entry.Id, entry.MatchedCarbIntakeId, entry.FoodId, entry.Carbs }).ToListAsync(ct);
        var ids = made.Select(entry => entry.Id).ToList();
        var own = await db.ReadPlannedForAsync(ids.Count, token => db.TreatmentFoods
            .Where(line => ids.Contains(line.Id)).Select(line => line.Id).ToHashSetAsync(token), ct);

        var older = made.Where(entry => entry.MatchedCarbIntakeId is not null && !own.Contains(entry.Id)).ToList();
        var meals = older.Select(entry => entry.MatchedCarbIntakeId!.Value).Distinct().ToList();
        var lines = meals.Count == 0
            ? []
            : (await db.ReadPlannedForAsync(meals.Count, token => db.TreatmentFoods.AsNoTracking()
                .Where(line => meals.Contains(line.CarbIntakeId) && !line.CarbsUnknown
                    && !db.ConnectorFoodEntries.Any(entry => entry.Id == line.Id))
                .OrderBy(line => line.Id).ToListAsync(token), ct))
            .GroupBy(line => line.CarbIntakeId).ToDictionary(meal => meal.Key, meal => meal.ToList());

        List<MealFood> pairs = [.. own.Select(id => new MealFood(id, id))];
        foreach (var entry in older)
        {
            if (lines.GetValueOrDefault(entry.MatchedCarbIntakeId!.Value) is { } ofMeal
                && ofMeal.Find(line => line.FoodId == entry.FoodId && line.Carbs == entry.Carbs) is { } line)
            {
                ofMeal.Remove(line);
                pairs.Add(new MealFood(line.Id, entry.Id));
            }
        }

        return pairs;
    }
}
