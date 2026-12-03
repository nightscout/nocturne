using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>The tenant's <see cref="ExerciseAdjustmentSettingsEntity"/> row.</summary>
public class ExerciseAdjustmentRepository(INocturneDbContextFactory contexts) : IExerciseAdjustmentRepository
{
    /// <summary>First key of the advisory lock that serialises saves of one tenant's row.</summary>
    private const int SaveLockClass = 0x4E45_5841;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task<IReadOnlyList<AdjustmentIdentity>?> GetMarkedAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateAsync(cancellationToken);
        var marked = await db.ExerciseAdjustmentSettings.AsNoTracking()
            .Select(s => s.Marked)
            .FirstOrDefaultAsync(cancellationToken);

        return marked is null
            ? null
            : [.. (JsonSerializer.Deserialize<List<AdjustmentIdentity>>(marked, Json) ?? []).Select(i => i.Normalized()).Distinct()];
    }

    /// <inheritdoc />
    public async Task SaveMarkedAsync(IReadOnlyList<AdjustmentIdentity> marked, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(marked.Select(i => i.Normalized()).Distinct().ToList(), Json);

        await using var db = await contexts.CreateAsync(cancellationToken);
        await db.ExecuteInTransactionAsync(
            async token =>
            {
                // A row nobody has saved yet has nothing to lock, so two first saves would both insert.
                await db.LockForTransactionAsync(SaveLockClass, db.TenantId, token);

                var row = await db.ExerciseAdjustmentSettings.FirstOrDefaultAsync(token);
                if (row == null)
                {
                    row = new ExerciseAdjustmentSettingsEntity { TenantId = db.TenantId };
                    db.ExerciseAdjustmentSettings.Add(row);
                }

                row.Marked = json;
                await db.SaveChangesAsync(token);
            },
            cancellationToken);
    }
}
