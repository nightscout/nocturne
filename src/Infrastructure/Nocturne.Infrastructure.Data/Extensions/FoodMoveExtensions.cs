using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>Hands the foods of one carb intake to another.</summary>
internal static class FoodMoveExtensions
{
    /// <summary>
    /// Attaches <paramref name="lines"/> and those of <paramref name="entries"/> that are matched to the carb intake
    /// <paramref name="to"/>.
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
        return await entries.Where(entry => entry.Status == ConnectorFoodEntryStatus.Matched).ExecuteUpdateAsync(
            s => s.SetProperty(entry => entry.MatchedCarbIntakeId, to)
                .SetProperty(entry => entry.ResolvedAt, now)
                .SetProperty(entry => entry.SysUpdatedAt, now.UtcDateTime),
            ct);
    }
}
