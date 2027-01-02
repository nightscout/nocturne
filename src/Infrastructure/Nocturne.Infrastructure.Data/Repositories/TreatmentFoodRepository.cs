using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// PostgreSQL repository for food breakdown operations linked to carb intake records. Each call runs
/// on its own context, or on the caller's <see cref="DbUnitOfWork"/> when constructed over one.
/// </summary>
public class TreatmentFoodRepository : ITreatmentFoodRepository
{
    private readonly INocturneDbContextFactory? _contexts;
    private readonly DbUnitOfWork? _unit;
    private readonly IRecordChangePublisher? _changes;

    /// <summary>
    /// Initializes a new instance of the <see cref="TreatmentFoodRepository"/> class.
    /// </summary>
    public TreatmentFoodRepository(INocturneDbContextFactory contexts, IRecordChangePublisher? changes = null)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _changes = changes;
    }

    /// <summary>
    /// A repository whose calls run on <paramref name="unit"/>, which the caller owns. It reports no
    /// write to <see cref="IRecordChangePublisher"/>, since none is committed until the owner
    /// commits: the owner reports after that.
    /// </summary>
    public TreatmentFoodRepository(DbUnitOfWork unit)
    {
        _unit = unit ?? throw new ArgumentNullException(nameof(unit));
    }

    private ValueTask<DbContextLease> OpenAsync(CancellationToken ct) => DbContextLease.OpenAsync(_unit, _contexts, ct);

    /// <summary>Publishes that food breakdowns were written, after every committed write, with no breakdown to announce.</summary>
    private Task ReportWrittenAsync() => _changes.PublishWrittenAsync([typeof(TreatmentFood)]);

    /// <summary>
    /// Get food breakdown entries for a carb intake record.
    /// </summary>
    /// <param name="carbIntakeId">The unique identifier of the carb intake record.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of food breakdown entries.</returns>
    public async Task<IReadOnlyList<TreatmentFood>> GetByCarbIntakeIdAsync(
        Guid carbIntakeId,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var entities = await db
            .Set<TreatmentFoodEntity>()
            .AsNoTracking()
            .Include(tf => tf.Food)
            .Where(tf => tf.CarbIntakeId == carbIntakeId)
            .OrderBy(tf => tf.SysCreatedAt)
            .ToListAsync(cancellationToken);

        return entities
            .Select(entity => TreatmentFoodMapper.ToDomainModel(entity, entity.Food))
            .ToList();
    }

    /// <summary>
    /// Get food breakdown entries for multiple carb intake records.
    /// </summary>
    /// <param name="carbIntakeIds">A collection of carb intake record identifiers.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of food breakdown entries matching the IDs.</returns>
    public async Task<IReadOnlyList<TreatmentFood>> GetByCarbIntakeIdsAsync(
        IEnumerable<Guid> carbIntakeIds,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var ids = carbIntakeIds.ToList();
        if (ids.Count == 0)
        {
            return Array.Empty<TreatmentFood>();
        }

        var entities = await db
            .Set<TreatmentFoodEntity>()
            .AsNoTracking()
            .Include(tf => tf.Food)
            .Where(tf => ids.Contains(tf.CarbIntakeId))
            .OrderBy(tf => tf.SysCreatedAt)
            .ThenBy(tf => tf.Id)
            .ToListAsync(cancellationToken);

        return entities
            .Select(entity => TreatmentFoodMapper.ToDomainModel(entity, entity.Food))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CarbIntakeFood>> GetCarbIntakeFoodsAsync(
        IEnumerable<Guid> carbIntakeIds,
        CancellationToken cancellationToken = default
    )
    {
        var ids = carbIntakeIds.Distinct().ToList();
        if (ids.Count == 0)
            return [];

        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        return await db
            .TreatmentFoods.AsNoTracking()
            .Where(tf => ids.Contains(tf.CarbIntakeId))
            .Select(tf => new CarbIntakeFood(
                tf.CarbIntakeId,
                tf.FoodId,
                tf.Food != null ? tf.Food.Name : null,
                tf.Food != null ? tf.Food.Category : null))
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, int>> CountCarbIntakesByFoodAsync(
        DateTime since,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var counts = await db
            .TreatmentFoods.AsNoTracking()
            .Where(tf => tf.FoodId != null)
            .Join(
                db.CarbIntakes.AsNoTracking().Where(c => c.Timestamp >= since),
                tf => tf.CarbIntakeId,
                c => c.Id,
                (tf, c) => new { FoodId = tf.FoodId!.Value, CarbIntakeId = c.Id })
            .Distinct()
            .GroupBy(x => x.FoodId)
            .Select(g => new { FoodId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        return counts.ToDictionary(c => c.FoodId, c => c.Count);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<Guid>> GetCarbIntakesWithFoodAsync(
        DateTime since,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        return await db.WriteWithHistoryClampLiftedAsync(
            token => db.CarbIntakes.AsNoTracking()
                .Where(c => c.Timestamp >= since && db.TreatmentFoods.Any(line => line.CarbIntakeId == c.Id))
                .Select(c => c.Id)
                .ToListAsync(token),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Guid?> GetCarbIntakeOfLineAsync(
        Guid lineId,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        return await lease.Context.TreatmentFoods.AsNoTracking()
            .Where(line => line.Id == lineId)
            .Select(line => (Guid?)line.CarbIntakeId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Create a food breakdown entry, or return the entry of the same carb intake that has its id already.
    /// </summary>
    /// <remarks>Two creates of one id can overlap: see <see cref="V4.SyncUpsertRepositoryBase{TModel,TEntity}.CreateOnceAsync"/>.</remarks>
    /// <param name="entry">The food breakdown entry to create.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The created food breakdown entry.</returns>
    public async Task<TreatmentFood> CreateAsync(
        TreatmentFood entry,
        CancellationToken cancellationToken = default
    )
    {
        for (var again = false; ; again = true)
        {
            try
            {
                return await InsertOrGetAsync(entry, cancellationToken);
            }
            catch (DbUpdateException ex) when (_unit is null && entry.Id != Guid.Empty && ex.IsPrimaryKeyViolationOf<TreatmentFoodEntity>())
            {
                if (again)
                    throw IdBlocked(entry.Id);
            }
        }
    }

    private static RecreationBlockedException IdBlocked(Guid id) =>
        new(nameof(TreatmentFood), RecreationBlockedException.RecordIdIdentity(id));

    private async Task<TreatmentFood> InsertOrGetAsync(TreatmentFood entry, CancellationToken cancellationToken)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var entity = entry.Id == Guid.Empty
            ? null
            : await db.Set<TreatmentFoodEntity>().FirstOrDefaultAsync(tf => tf.Id == entry.Id, cancellationToken);
        if (entity is null)
        {
            entity = TreatmentFoodMapper.ToEntity(entry);
            db.Set<TreatmentFoodEntity>().Add(entity);
            await db.SaveChangesAsync(cancellationToken);
            await ReportWrittenAsync();
        }
        else if (entity.CarbIntakeId != entry.CarbIntakeId)
        {
            throw IdBlocked(entry.Id);
        }

        var food = entity.FoodId.HasValue
            ? await db
                .Foods.AsNoTracking()
                .FirstOrDefaultAsync(f => f.Id == entity.FoodId.Value, cancellationToken)
            : null;

        return TreatmentFoodMapper.ToDomainModel(entity, food);
    }

    /// <inheritdoc />
    public Task CreateManyAsync(
        IReadOnlyCollection<TreatmentFood> entries,
        CancellationToken cancellationToken = default
    ) => CreateManyAsync(entries, firstOnly: false, cancellationToken);

    /// <inheritdoc />
    public Task CreateFirstAsync(IReadOnlyCollection<TreatmentFood> entries, CancellationToken cancellationToken = default) =>
        CreateManyAsync(entries, firstOnly: true, cancellationToken);

    private async Task CreateManyAsync(
        IReadOnlyCollection<TreatmentFood> entries, bool firstOnly, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
            return;

        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        // A replay of a commit that landed must meet its own ids.
        var rows = entries.Select(TreatmentFoodMapper.ToEntity).ToList();
        await db.ExecuteInTransactionAsync(async ct =>
        {
            Guid[] lined = [];
            if (firstOnly)
            {
                await db.LockFoodLinesAsync(ct);
                Guid[] intakes = [.. rows.Select(row => row.CarbIntakeId).Distinct()];
                lined = await db.TreatmentFoods.Where(tf => intakes.Contains(tf.CarbIntakeId)).Select(tf => tf.CarbIntakeId).Distinct().ToArrayAsync(ct);
            }

            db.Set<TreatmentFoodEntity>().AddRange(rows.Where(row => !lined.Contains(row.CarbIntakeId)));
            var written = await db.SaveChangesAsync(ct);
            await SettleUploadedAsync(db, [.. entries.Select(line => line.CarbIntakeId).Distinct()], ct);
            return written;
        }, ct: cancellationToken);
        await ReportWrittenAsync();
    }

    /// <summary>Notes that no line of <paramref name="carbIntakeIds"/> is still to be written (<see cref="UploadedFoodLabel.PendingKey"/>).</summary>
    public static async Task SettleUploadedAsync(NocturneDbContext db, Guid[] carbIntakeIds, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql() || carbIntakeIds.Length == 0)
            return;

        await db.Database.ExecuteSqlAsync($"""
            UPDATE carb_intakes
            SET additional_properties = additional_properties - {UploadedFoodLabel.PendingKey}
            WHERE tenant_id = {db.TenantId} AND id = ANY({carbIntakeIds})
              AND jsonb_exists(additional_properties, {UploadedFoodLabel.PendingKey})
            """, ct);
    }

    /// <summary>
    /// Update a food breakdown entry.
    /// </summary>
    /// <param name="entry">The food breakdown entry with updated data.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updated food breakdown entry, or null if not found.</returns>
    public async Task<TreatmentFood?> UpdateAsync(
        TreatmentFood entry,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var entity = await db
            .Set<TreatmentFoodEntity>()
            .FirstOrDefaultAsync(tf => tf.Id == entry.Id, cancellationToken);

        if (entity == null)
        {
            return null;
        }

        TreatmentFoodMapper.UpdateEntity(entity, entry);
        await db.SaveChangesAsync(cancellationToken);
        await ReportWrittenAsync();

        var food = entity.FoodId.HasValue
            ? await db
                .Foods.AsNoTracking()
                .FirstOrDefaultAsync(f => f.Id == entity.FoodId.Value, cancellationToken)
            : null;

        return TreatmentFoodMapper.ToDomainModel(entity, food);
    }

    /// <summary>
    /// Delete a food breakdown entry.
    /// </summary>
    /// <param name="id">The unique identifier of the entry to delete.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the entry was deleted, otherwise false.</returns>
    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var entity = await db
            .Set<TreatmentFoodEntity>()
            .FirstOrDefaultAsync(tf => tf.Id == id, cancellationToken);

        if (entity == null)
        {
            return false;
        }

        db.Set<TreatmentFoodEntity>().Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        await ReportWrittenAsync();
        return true;
    }

    /// <summary>
    /// Count how many food attribution entries reference a specific food.
    /// </summary>
    /// <param name="foodId">The food unique identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The total number of referencing entries.</returns>
    public async Task<int> CountByFoodIdAsync(
        Guid foodId,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        return await db
            .Set<TreatmentFoodEntity>()
            .AsNoTracking()
            .CountAsync(tf => tf.FoodId == foodId, cancellationToken);
    }

    /// <summary>
    /// Clear food references for a specific food (set FoodId to null), keeping the attribution entries as "Other".
    /// </summary>
    /// <param name="foodId">The food unique identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of records updated.</returns>
    public async Task<int> ClearFoodReferencesByFoodIdAsync(
        Guid foodId,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var cleared = await db
            .Set<TreatmentFoodEntity>()
            .Where(tf => tf.FoodId == foodId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(tf => tf.FoodId, (Guid?)null),
                cancellationToken
            );
        if (cleared > 0)
            await ReportWrittenAsync();
        return cleared;
    }

    /// <summary>
    /// Delete all food attribution entries that reference a specific food.
    /// </summary>
    /// <param name="foodId">The food unique identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of records deleted.</returns>
    public async Task<int> DeleteByFoodIdAsync(
        Guid foodId,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var deleted = await db
            .Set<TreatmentFoodEntity>()
            .Where(tf => tf.FoodId == foodId)
            .ExecuteDeleteAsync(cancellationToken);
        if (deleted > 0)
            await ReportWrittenAsync();
        return deleted;
    }

    /// <inheritdoc />
    public async Task ReplaceForCarbIntakesAsync(
        IReadOnlyCollection<Guid> carbIntakeIds,
        IReadOnlyCollection<TreatmentFood> entries,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var purged = await db.ExecuteInTransactionAsync(async ct =>
        {
            await db.LockFoodLinesAsync(ct);
            var count = await db.TreatmentFoods.PurgeAsync(tf => carbIntakeIds.Contains(tf.CarbIntakeId), ct);
            db.TreatmentFoods.AddRange(entries.Select(TreatmentFoodMapper.ToEntity));
            await db.SaveChangesAsync(ct);
            await SettleUploadedAsync(db, [.. carbIntakeIds], ct);
            return count;
        }, ct: cancellationToken);
        if (purged > 0 || entries.Count > 0)
            await ReportWrittenAsync();
    }

    /// <summary>
    /// Get recently used foods ordered by last usage.
    /// </summary>
    /// <param name="limit">The maximum number of foods to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of recently used foods.</returns>
    public async Task<IReadOnlyList<Food>> GetRecentFoodsAsync(
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        await using var lease = await OpenAsync(cancellationToken);
        var db = lease.Context;
        var recentFoodIds = await db
            .Set<TreatmentFoodEntity>()
            .AsNoTracking()
            .Where(tf => tf.FoodId != null)
            .GroupBy(tf => tf.FoodId)
            .Select(g => new { FoodId = g.Key!.Value, LastUsed = g.Max(tf => tf.SysCreatedAt) })
            .OrderByDescending(x => x.LastUsed)
            .Take(limit)
            .ToListAsync(cancellationToken);

        var ids = recentFoodIds.Select(x => x.FoodId).ToList();

        var foods = await db.Foods
            .AsNoTracking()
            .Where(f => ids.Contains(f.Id))
            .ToListAsync(cancellationToken);

        var foodLookup = foods.ToDictionary(f => f.Id);
        return recentFoodIds
            .Where(x => foodLookup.ContainsKey(x.FoodId))
            .Select(x => FoodMapper.ToDomainModel(foodLookup[x.FoodId]))
            .ToList();
    }
}
