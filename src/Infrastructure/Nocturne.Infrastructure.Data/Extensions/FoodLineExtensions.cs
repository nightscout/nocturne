using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>Which food line of a carb intake a food entry was made into.</summary>
internal static class FoodLineExtensions
{
    /// <summary>A food line and the entry it was made from.</summary>
    internal sealed class EntryLine
    {
        public Guid LineId { get; init; }

        public Guid EntryId { get; init; }
    }

    /// <summary>The food lines that were made from <paramref name="entries"/>, each with its entry.</summary>
    /// <remarks>
    /// A line has the id of its entry. An older one has an id of its own, and is known by the food and the carbs of an
    /// entry that is matched to its carb intake and has no line with its id.
    /// </remarks>
    public static IQueryable<EntryLine> EntryLinesOf(this NocturneDbContext db, IQueryable<ConnectorFoodEntryEntity> entries) =>
        entries
            .Join(db.TreatmentFoods, entry => entry.Id, line => line.Id, (entry, line) => new EntryLine { LineId = line.Id, EntryId = entry.Id })
            .Concat(entries
                .Join(
                    db.TreatmentFoods, entry => entry.MatchedCarbIntakeId, line => (Guid?)line.CarbIntakeId,
                    (entry, line) => new { entry, line })
                .Where(pair => pair.entry.FoodId == pair.line.FoodId && !pair.line.CarbsUnknown && pair.entry.Carbs == pair.line.Carbs
                    && !db.TreatmentFoods.Any(own => own.Id == pair.entry.Id))
                .Select(pair => new EntryLine { LineId = pair.line.Id, EntryId = pair.entry.Id }));
}
