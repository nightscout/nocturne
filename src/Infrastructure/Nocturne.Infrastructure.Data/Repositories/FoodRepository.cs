using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// PostgreSQL repository for Food operations
/// </summary>
public class FoodRepository : IFoodRepository
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly ILogger<FoodRepository> _logger;
    private readonly IRecordChangePublisher? _changes;

    /// <summary>
    /// Initializes a new instance of the FoodRepository class
    /// </summary>
    /// <param name="contexts">Opens the context each operation runs on</param>
    /// <param name="logger">The logger</param>
    /// <param name="changes">Told of each committed food write, when registered</param>
    public FoodRepository(
        INocturneDbContextFactory contexts,
        ILogger<FoodRepository> logger,
        IRecordChangePublisher? changes = null)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _logger = logger;
        _changes = changes;
    }

    /// <summary>Publishes the foods a committed write created, updated or deleted.</summary>
    /// <remarks>Uncancellable, as <see cref="RecordChangePublisherExtensions.PublishWrittenAsync"/>.</remarks>
    private Task PublishAsync(
        WriteOrigin origin,
        IReadOnlyList<Food>? created = null,
        IReadOnlyList<Food>? updated = null,
        IReadOnlyList<Food>? deleted = null) =>
        _changes?.PublishAsync(RecordsChanged.Of(origin, created, updated, deleted), CancellationToken.None)
        ?? Task.CompletedTask;

    /// <summary>Publishes the foods a committed delete removed.</summary>
    private Task PublishDeletedAsync(WriteOrigin origin, IReadOnlyList<FoodEntity> deleted) =>
        PublishAsync(origin, deleted: [.. deleted.Select(FoodMapper.ToDomainModel)]);

    /// <summary>
    /// Get all food entries
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of all food entries.</returns>
    public async Task<IEnumerable<Food>> GetFoodAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entities = await db.Foods.AsNoTracking().OrderBy(f => f.Name).ToListAsync(cancellationToken);

        return entities.Select(FoodMapper.ToDomainModel);
    }

    /// <summary>
    /// Get a specific food by ID
    /// </summary>
    /// <param name="id">The unique identifier (GUID or legacy string ID).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The food, or null if not found.</returns>
    public async Task<Food?> GetFoodByIdAsync(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindEntityAsync(db.Foods.AsNoTracking(), id, cancellationToken);

        return entity != null ? FoodMapper.ToDomainModel(entity) : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, Food>> GetFoodsByIdsAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default
    )
    {
        if (ids.Count == 0)
            return new Dictionary<Guid, Food>();
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entities = await db.Foods.AsNoTracking().Where(f => ids.Contains(f.Id)).ToListAsync(cancellationToken);
        return entities.ToDictionary(e => e.Id, FoodMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public async Task<Guid?> ResolveFoodKeyAsync(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindEntityAsync(db.Foods.AsNoTracking(), id, cancellationToken);

        return entity?.Id;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredTombstone>> GetFoodTombstonesAsync(
        string id, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var deleted = db.Foods.IncludingDeleted().Where(f => f.DeletedAt != null);
        return await FindEntityAsync(deleted, id, cancellationToken) is { } entity
            ? [new StoredTombstone(
                db.Model.FindEntityType(typeof(FoodEntity))!.GetTableName()!,
                entity.Id,
                null,
                db.Entry(entity).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue)]
            : [];
    }

    /// <summary>
    /// The food <paramref name="id"/> names: its legacy ObjectId, its own UUID, or the id v3 serves
    /// for it (<see cref="MongoObjectId.Coerce"/>), which is the UUID's 24-hex prefix, or a hash of a
    /// legacy ObjectId stored in uppercase.
    /// </summary>
    private static async Task<FoodEntity?> FindEntityAsync(
        IQueryable<FoodEntity> foods,
        string id,
        CancellationToken cancellationToken
    )
    {
        var entity = await foods.FirstOrDefaultAsync(RecordIdKey.Matching<FoodEntity>(id), cancellationToken);

        if (entity != null || !MongoObjectId.TryGetGuidPrefixRange(id, out var low, out var high))
            return entity;

        entity = await foods
            .Where(f => f.Id >= low && f.Id <= high)
            .OrderBy(f => f.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (entity != null)
            return entity;

        var hashed = (await foods
                .Where(f => f.OriginalId != null && f.OriginalId != f.OriginalId.ToLower())
                .Select(f => new { f.Id, f.OriginalId })
                .ToListAsync(cancellationToken))
            .FirstOrDefault(f => MongoObjectId.Coerce(f.OriginalId) == id);

        return hashed == null
            ? null
            : await foods.FirstOrDefaultAsync(f => f.Id == hashed.Id, cancellationToken);
    }

    /// <summary>
    /// Get food entries by type
    /// </summary>
    /// <param name="type">The type of food to filter by.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of food entries matching the type.</returns>
    public async Task<IEnumerable<Food>> GetFoodByTypeAsync(
        string type,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entities = await db
            .Foods.AsNoTracking()
            .Where(f => f.Type == type)
            .OrderBy(f => f.Name)
            .ToListAsync(cancellationToken);

        return entities.Select(FoodMapper.ToDomainModel);
    }

    /// <summary>
    /// Get food entries with advanced filtering including type filter
    /// </summary>
    /// <param name="count">The maximum number of entries to return.</param>
    /// <param name="skip">The number of entries to skip.</param>
    /// <param name="findQuery">Optional legacy find, read through <see cref="FindQuery"/>.</param>
    /// <param name="type">Optional food type filter.</param>
    /// <param name="reverseResults">Whether to reverse the order of results.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of matching food entries.</returns>
    public async Task<IEnumerable<Food>> GetFoodWithAdvancedFilterAsync(
        int count = 10,
        int skip = 0,
        string? findQuery = null,
        string? type = null,
        bool reverseResults = false,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var query = db.Foods.AsNoTracking().AsQueryable();

        if (!string.IsNullOrEmpty(type))
        {
            query = query.Where(f => f.Type == type);
        }

        var find = ParseFind(findQuery);

        query = reverseResults ? query.OrderByDescending(f => f.Name) : query.OrderBy(f => f.Name);

        if (find.IsEmpty)
        {
            var page = await query.Skip(skip).Take(count).ToListAsync(cancellationToken);
            return page.Select(FoodMapper.ToDomainModel);
        }

        var matching = (await query.ToListAsync(cancellationToken))
            .Until(cancellationToken)
            .Select(FoodMapper.ToDomainModel)
            .Where(f => find.Matches(f));

        return matching.Skip(skip).Take(count).ToList();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Pages on <c>sys_updated_at</c> through <see cref="HistoryPage"/>, so an edited food is
    /// delivered again and a poll reads only the page, off <c>ix_foods_tenant_sys_updated_at</c>.
    /// A deleted food is delivered with <c>isValid: false</c>.
    /// </remarks>
    public async Task<ModifiedSincePage<Food>> GetFoodModifiedSinceAsync(
        long cursorMills,
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entities = await HistoryPage.GetAsync(
            db,
            db.Foods.IncludingDeleted().AsNoTracking(),
            f => f.SysUpdatedAt,
            f => f.Id,
            cursorMills,
            limit,
            _logger,
            "foods",
            cancellationToken
        );

        return new ModifiedSincePage<Food>(
            entities.Select(ToHistoryFood).ToList(),
            entities.Count > 0 ? entities[^1].SysUpdatedAt.ToMills() : null
        );
    }

    private static Food ToHistoryFood(FoodEntity entity)
    {
        var food = FoodMapper.ToDomainModel(entity);
        if (entity.DeletedAt is not null)
            food.IsValid = false;
        return food;
    }

    /// <summary>
    /// Create multiple food entries
    /// </summary>
    /// <param name="foods">The collection of food entries to create.</param>
    /// <param name="origin">Whether clients are told of the write.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of created food entries.</returns>
    /// <remarks>
    /// A food that replaces a live one is published as updated; one that restores a deleted food, as created.
    /// A food an erased food's block holds (<see cref="RecreationBlockStore"/>) is not written and is
    /// answered as given. A write of the system's own (<see cref="AuditContextExtensions.IsSystemWriter"/>), such
    /// as a connector's sync, does not restore a food a person deleted, and is answered with <c>isValid: false</c>
    /// for that food and for a held one. An app's create does restore it, as in Nightscout. Foods of one batch that
    /// share an id are one food, the last posted: each is answered as that food, and it is published once.
    /// </remarks>
    public async Task<IEnumerable<Food>> CreateFoodAsync(
        IEnumerable<Food> foods,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var resultEntities = new List<FoodEntity>();
        var replaced = new HashSet<FoodEntity>(ReferenceEqualityComparer.Instance);
        var blocked = new HashSet<FoodEntity>(ReferenceEqualityComparer.Instance);
        var added = new HashSet<FoodEntity>(ReferenceEqualityComparer.Instance);
        var given = foods.ToList();
        var entities = given.Select(FoodMapper.ToEntity).ToList();
        var held = await HeldAsync(db, entities.Select(e => e.Id), entities.Select(e => e.OriginalId).OfType<string>(), cancellationToken);

        var ofSystem = db.AuditContext.IsSystemWriter();

        var chosen = new Dictionary<Guid, FoodEntity>();

        foreach (var (food, entity) in given.Zip(entities))
        {
            // A legacy Mongo _id addresses its row through OriginalId, not the derived key.
            var entityId = entity.Id;
            var originalId = entity.OriginalId;

            // A second Add under one key throws.
            if (chosen.TryGetValue(entityId, out var earlier))
            {
                FoodMapper.UpdateEntity(earlier, food);
                resultEntities.Add(earlier);
                continue;
            }

            // A deleted food keeps its row and key, so an app's create restores that row, as a
            // Nightscout v3 create replaces the deleted document it matches.
            var existingEntity = await db.Foods.IncludingDeleted()
                .Where(f => f.Id == entityId || (originalId != null && f.OriginalId == originalId))
                .OrderBy(f => f.DeletedAt != null)
                .FirstOrDefaultAsync(cancellationToken);

            var isHeld = held.Contains(entity.Id.ToString()) || (originalId != null && held.Contains(originalId));
            if (existingEntity is { DeletedAt: not null } && ofSystem && (isHeld || db.BlocksRecreation(existingEntity)))
            {
                blocked.Add(entity);
                resultEntities.Add(entity);
            }
            else if (existingEntity != null)
            {
                // Through the mapper rather than CurrentValues.SetValues: a row matched on its
                // OriginalId has its own primary key, and copying the derived one onto it throws.
                if (existingEntity.DeletedAt == null)
                    replaced.Add(existingEntity);
                FoodMapper.UpdateEntity(existingEntity, food);
                existingEntity.DeletedAt = null;
                resultEntities.Add(existingEntity);
            }
            else if (isHeld)
            {
                blocked.Add(entity);
                resultEntities.Add(entity);
            }
            else
            {
                db.Foods.Add(entity);
                added.Add(entity);
                resultEntities.Add(entity);
            }

            chosen[entityId] = resultEntities[^1];
        }

        await db.SaveChangesAsync(cancellationToken);

        // The write-back sink tells a connector's own foods by the source. A row keeps the source it was
        // stored under; the food answered and announced for a re-pull carries the pull's.
        var written = resultEntities.Select(FoodMapper.ToDomainModel).ToList();
        foreach (var (food, row) in given.Zip(written))
            row.DataSource = food.DataSource ?? row.DataSource;
        if (ofSystem)
            foreach (var (food, entity) in written.Zip(resultEntities).Where(w => blocked.Contains(w.Second)))
                food.IsValid = false;
        foreach (var (food, entity) in written.Zip(resultEntities))
            food.IsNewHere = added.Contains(entity);
        var lastCopy = new Dictionary<FoodEntity, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < resultEntities.Count; i++)
            lastCopy[resultEntities[i]] = i;
        var announced = written
            .Select((food, i) => (Food: food, Entity: resultEntities[i], Index: i))
            .Where(w => lastCopy[w.Entity] == w.Index)
            .ToList();
        await PublishAsync(
            origin,
            created: [.. announced.Where(a => !replaced.Contains(a.Entity) && !blocked.Contains(a.Entity)).Select(a => a.Food)],
            updated: [.. announced.Where(a => replaced.Contains(a.Entity)).Select(a => a.Food)]);

        return written;
    }

    /// <inheritdoc />
    /// <remarks>An id is held as <see cref="CreateFoodAsync"/> writes it: as the legacy ObjectId, or by the key derived from it.</remarks>
    public async Task<IReadOnlyDictionary<string, bool>> GetStoredIdsAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken = default
    )
    {
        if (ids.Count == 0)
            return new Dictionary<string, bool>();

        var requested = ids.ToHashSet(StringComparer.Ordinal);
        var byKey = requested.ToLookup(RecordIdKey.ParseIdToGuid);
        var originalIds = requested.ToList();
        var keys = byKey.Select(key => key.Key).ToList();

        await using var db = await _contexts.CreateAsync(cancellationToken);
        var rows = await db.Foods.IncludingDeleted().AsNoTracking()
            .Where(f => keys.Contains(f.Id) || (f.OriginalId != null && originalIds.Contains(f.OriginalId)))
            .Select(f => new { f.Id, f.OriginalId, Deleted = f.DeletedAt != null })
            .ToListAsync(cancellationToken);

        var stored = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var key in await HeldAsync(db, keys, originalIds, cancellationToken))
        {
            if (requested.Contains(key))
                stored[key] = true;
            if (Guid.TryParse(key, out var heldKey))
                foreach (var id in byKey[heldKey])
                    stored[id] = true;
        }

        foreach (var row in rows)
        {
            if (row.OriginalId is { } originalId && requested.Contains(originalId))
                stored[originalId] = row.Deleted;
            foreach (var id in byKey[row.Id])
                stored[id] = row.Deleted;
        }
        return stored;
    }

    /// <summary>
    /// The keys among <paramref name="keys"/> and <paramref name="originalIds"/> an erased food's block
    /// holds (<see cref="RecreationBlockStore"/>), a key in its lowercase dashed form.
    /// </summary>
    private static async Task<HashSet<string>> HeldAsync(
        NocturneDbContext db, IEnumerable<Guid> keys, IEnumerable<string> originalIds, CancellationToken ct)
    {
        var held = new HashSet<string>(await db.HeldKeysAsync<FoodEntity>(RecreationBlockKind.Id, keys.Select(k => k.ToString()), ct), StringComparer.Ordinal);
        held.UnionWith(await db.HeldKeysAsync<FoodEntity>(RecreationBlockKind.OriginalId, originalIds, ct));
        return held;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Food>> StoreDeletedAsync(
        IReadOnlyCollection<Food> foods,
        CancellationToken cancellationToken = default
    )
    {
        if (foods.Count == 0)
            return [];

        await using var db = await _contexts.CreateAsync(cancellationToken);
        var deletedAt = db.NowAtStoredPrecision();
        var entities = foods.Select(FoodMapper.ToEntity).ToList();
        foreach (var entity in entities)
            entity.DeletedAt = deletedAt;
        db.Foods.AddRange(entities);

        await db.SaveChangesAsync(cancellationToken);
        await _changes.PublishWrittenAsync([typeof(Food)]);

        return [.. entities.Select(ToHistoryFood)];
    }

    /// <summary>
    /// Update an existing food entry
    /// </summary>
    /// <param name="id">The unique identifier of the food to update.</param>
    /// <param name="food">The updated food data.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updated food, or null if not found.</returns>
    public async Task<Food?> UpdateFoodAsync(
        string id,
        Food food,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindEntityAsync(db.Foods, id, cancellationToken);

        if (entity == null)
        {
            return null;
        }

        FoodMapper.UpdateEntity(entity, food);
        await db.SaveChangesAsync(cancellationToken);

        var updated = FoodMapper.ToDomainModel(entity);
        await PublishAsync(WriteOrigin.Live, updated: [updated]);

        return updated;
    }

    /// <summary>
    /// Delete a food entry by ID
    /// </summary>
    /// <param name="id">The unique identifier of the food to delete.</param>
    /// <param name="origin">Whether clients are told of the delete.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the food was deleted, otherwise false.</returns>
    public async Task<bool> DeleteFoodAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindEntityAsync(db.Foods, id, cancellationToken);

        if (entity == null)
        {
            return false;
        }

        await SoftDeleteAsync(db, [entity], cancellationToken);
        await PublishDeletedAsync(origin, [entity]);

        return true;
    }

    /// <inheritdoc />
    public async Task<long> BulkDeleteFoodAsync(
        string? find,
        CancellationToken cancellationToken = default
    )
    {
        var query = ParseFind(find);
        if (query.IsEmpty)
            throw new ArgumentException("A bulk delete requires a find with a condition.", nameof(find));

        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entities = (await db.Foods.ToListAsync(cancellationToken))
            .Until(cancellationToken)
            .Where(f => query.Matches(FoodMapper.ToDomainModel(f)))
            .ToList();

        if (entities.Count > 0)
        {
            await SoftDeleteAsync(db, entities, cancellationToken);
            await PublishDeletedAsync(WriteOrigin.Live, entities);
        }

        return entities.Count;
    }

    private static FindQuery ParseFind(string? find)
    {
        var query = FindQuery.Parse(find);
        if (Food.FindRefusal(query) is { } refusal)
            throw new ArgumentException(refusal, nameof(find));

        return query;
    }

    /// <summary>
    /// Soft-deletes <paramref name="entities"/>, and does to the rows referencing them what the
    /// foreign keys do on a hard delete: meal attributions keep their portion as "Other", connector
    /// food entries lose the link, favorites go. <c>MutationAuditInterceptor</c> attributes the
    /// delete, which decides whether a connector re-import may restore the food.
    /// </summary>
    internal static Task SoftDeleteAsync(NocturneDbContext db, List<FoodEntity> entities, CancellationToken cancellationToken)
    {
        var ids = entities.Select(f => f.Id).ToList();

        return db.ExecuteInTransactionAsync(async ct =>
        {
            await db.TreatmentFoods
                .Where(tf => tf.FoodId != null && ids.Contains(tf.FoodId.Value))
                .ExecuteUpdateAsync(s => s.SetProperty(tf => tf.FoodId, (Guid?)null), ct);
            await db.ConnectorFoodEntries
                .Where(e => e.FoodId != null && ids.Contains(e.FoodId.Value))
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.FoodId, (Guid?)null), ct);
            await db.UserFoodFavorites
                .Where(f => ids.Contains(f.FoodId))
                .ExecuteDeleteAsync(ct);

            var deletedAt = db.NowAtStoredPrecision();
            foreach (var entity in entities)
                entity.DeletedAt = deletedAt;

            return await db.SaveChangesAsync(ct);
        }, ct: cancellationToken);
    }

    /// <summary>
    /// Count food entries with type filter
    /// </summary>
    /// <param name="findQuery">Optional legacy find, read through <see cref="FindQuery"/>.</param>
    /// <param name="type">Optional food type filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The total number of matching food entries.</returns>
    public async Task<long> CountFoodAsync(
        string? findQuery = null,
        string? type = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var query = db.Foods.AsNoTracking().AsQueryable();

        if (!string.IsNullOrEmpty(type))
        {
            query = query.Where(f => f.Type == type);
        }

        var find = ParseFind(findQuery);
        if (find.IsEmpty)
            return await query.CountAsync(cancellationToken);

        return (await query.ToListAsync(cancellationToken))
            .Until(cancellationToken)
            .Select(FoodMapper.ToDomainModel)
            .LongCount(f => find.Matches(f));
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Food>> SearchFoodAsync(
        string? text,
        int count = 10,
        int skip = 0,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var query = db.Foods.AsNoTracking().AsQueryable();

        if (!string.IsNullOrEmpty(text))
        {
            var lower = text.ToLowerInvariant();
            query = query.Where(f =>
                f.Name.ToLower().Contains(lower)
                || f.Category.ToLower().Contains(lower)
                || f.Subcategory.ToLower().Contains(lower)
            );
        }

        var entities = await query
            .OrderBy(f => f.Name)
            .Skip(skip)
            .Take(count)
            .ToListAsync(cancellationToken);

        return entities.Select(FoodMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public async Task<CatalogFoodPortion?> GetCatalogFoodAsync(
        string reference,
        CancellationToken cancellationToken = default
    )
    {
        if (Guid.TryParse(reference, out var id))
            return await GetCatalogFoodAsync(id, cancellationToken);

        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await db.Foods
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.OriginalId == reference, cancellationToken);

        return entity is null ? null : new CatalogFoodPortion(entity.Id, entity.Carbs);
    }

    /// <inheritdoc />
    public async Task<CatalogFoodPortion?> GetCatalogFoodAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await db.Foods
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        return entity is null ? null : new CatalogFoodPortion(entity.Id, entity.Carbs);
    }
}
