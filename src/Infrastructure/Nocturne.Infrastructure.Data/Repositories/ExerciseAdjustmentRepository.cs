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
    public async Task<ExerciseMarks?> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateAsync(cancellationToken);
        var row = await db.ExerciseAdjustmentSettings.AsNoTracking()
            .Select(s => new { s.Marked, s.NotExercise })
            .FirstOrDefaultAsync(cancellationToken);

        return row is null ? null : ExerciseMarks.Of(Identities(row.Marked), Identities(row.NotExercise));
    }

    /// <inheritdoc />
    public async Task SaveAsync(ExerciseMarks marks, CancellationToken cancellationToken = default)
    {
        var marked = JsonSerializer.Serialize(AdjustmentIdentity.NormalizedSet(marks.Marked), Json);
        var notExercise = JsonSerializer.Serialize(AdjustmentIdentity.NormalizedSet(marks.NotExercise), Json);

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

                row.Marked = marked;
                row.NotExercise = notExercise;
                await db.SaveChangesAsync(token);
            },
            cancellationToken);
    }

    private static List<AdjustmentIdentity?> Identities(string json) =>
        JsonSerializer.Deserialize<List<AdjustmentIdentity?>>(json, Json) ?? [];
}
