using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>Hands the foods of one carb intake to another.</summary>
internal static class FoodMoveExtensions
{
    /// <summary>
    /// Attaches <paramref name="lines"/> and <paramref name="entries"/> to the carb intake <paramref name="to"/>. Give it
    /// the withdrawn entries too: one names the meal it was matched to, so that a later import can match it again.
    /// </summary>
    /// <returns>How many entries were attached.</returns>
    public static async Task<int> MoveFoodsAsync(
        this NocturneDbContext db, IQueryable<TreatmentFoodEntity> lines, IQueryable<ConnectorFoodEntryEntity> entries,
        Guid to, CancellationToken ct)
    {
        var now = db.Clock.GetUtcNow();
        await lines.ExecuteUpdateAsync(
            s => s.SetProperty(line => line.CarbIntakeId, to)
                .SetProperty(line => line.SysUpdatedAt, now.UtcDateTime),
            ct);
        return await entries.ExecuteUpdateAsync(
            s => s.SetProperty(entry => entry.MatchedCarbIntakeId, to)
                .SetProperty(entry => entry.ResolvedAt, now)
                .SetProperty(entry => entry.SysUpdatedAt, now.UtcDateTime),
            ct);
    }
}
