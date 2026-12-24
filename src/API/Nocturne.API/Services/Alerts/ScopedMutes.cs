using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>The mutes of only lows or only highs a tenant has used, now or in the past.</summary>
internal static class ScopedMutes
{
    public static async Task<IReadOnlyList<DndScope>> UsedAsync(INocturneDbContextFactory contexts, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.DndWindows.AsNoTracking()
            .Where(w => w.Scope != DndScope.All)
            .Select(w => w.Scope)
            .Distinct()
            .ToListAsync(ct);
    }
}
