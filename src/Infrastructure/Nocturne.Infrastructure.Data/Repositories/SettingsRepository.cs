using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// PostgreSQL repository for the Nightscout v3 settings collection.
/// </summary>
/// <remarks>
/// Each committed write of the collection is published (<see cref="IRecordChangePublisher"/>) with the
/// documents as a read serves them, which is how a client hears of it: AAPS acts on a client-control
/// command only through its event. A deleted document keeps its row, as Nightscout keeps it, until the
/// user erases it (<see cref="Nocturne.Core.Contracts.Legacy.ITombstoneStore"/>).
/// </remarks>
public class SettingsRepository : ISettingsRepository
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly IRecordChangePublisher? _changes;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the SettingsRepository class
    /// </summary>
    /// <param name="contexts">Opens the context each operation runs on</param>
    /// <param name="changes">Told of each committed write of the collection, when registered</param>
    /// <param name="logger">Logs a history page that ends inside a millisecond</param>
    public SettingsRepository(
        INocturneDbContextFactory contexts,
        IRecordChangePublisher? changes = null,
        ILogger<SettingsRepository>? logger = null)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _changes = changes;
        _logger = logger ?? NullLogger<SettingsRepository>.Instance;
    }

    /// <summary>Publishes the documents a committed write of the collection created, updated or deleted.</summary>
    /// <remarks>Uncancellable, as <see cref="RecordChangePublisherExtensions.PublishWrittenAsync"/>.</remarks>
    private Task PublishAsync(
        IReadOnlyList<Settings>? created = null,
        IReadOnlyList<Settings>? updated = null,
        IReadOnlyList<Settings>? deleted = null) =>
        _changes?.PublishAsync(RecordsChanged.Of(WriteOrigin.Live, created, updated, deleted), CancellationToken.None)
        ?? Task.CompletedTask;

    /// <summary>
    /// Get all settings
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of all settings.</returns>
    public async Task<IEnumerable<Settings>> GetSettingsAsync(
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entities = await db.Settings.AsNoTracking().OrderBy(s => s.Key).ToListAsync(cancellationToken);

        return entities.Select(SettingsMapper.ToDomainModel);
    }

    /// <summary>
    /// Get settings with advanced filtering
    /// </summary>
    /// <param name="count">The maximum number of settings to return.</param>
    /// <param name="skip">The number of settings to skip.</param>
    /// <param name="findQuery">Optional search query string.</param>
    /// <param name="reverseResults">Whether to reverse the order of results.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of matching settings.</returns>
    public async Task<IEnumerable<Settings>> GetSettingsWithAdvancedFilterAsync(
        int count = 10,
        int skip = 0,
        string? findQuery = null,
        bool reverseResults = false,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var query = db.Settings.AsNoTracking();

        // Apply find query filter if specified
        if (!string.IsNullOrEmpty(findQuery))
        {
            // Simple text search across key, notes, and value
            query = query.Where(s =>
                s.Key.Contains(findQuery)
                || (s.Notes != null && s.Notes.Contains(findQuery))
                || (s.Value != null && s.Value.Contains(findQuery))
            );
        }

        // Apply ordering
        query = reverseResults ? query.OrderByDescending(s => s.Key) : query.OrderBy(s => s.Key);

        // Apply pagination
        var entities = await query.Skip(skip).Take(count).ToListAsync(cancellationToken);

        return entities.Select(SettingsMapper.ToDomainModel);
    }

    /// <summary>
    /// Get a specific setting by ID
    /// </summary>
    /// <param name="id">The unique identifier (GUID or legacy string ID).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The setting, or null if not found.</returns>
    public async Task<Settings?> GetSettingsByIdAsync(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindByIdAsync(db.Settings.AsNoTracking(), id, cancellationToken);

        return entity != null ? SettingsMapper.ToDomainModel(entity) : null;
    }

    /// <summary>
    /// Get a specific setting by key
    /// </summary>
    /// <param name="key">The setting key.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The setting, or null if not found.</returns>
    public async Task<Settings?> GetSettingsByKeyAsync(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await db.Settings.AsNoTracking().FirstOrDefaultAsync(
            s => s.Key == key,
            cancellationToken
        );

        return entity != null ? SettingsMapper.ToDomainModel(entity) : null;
    }

    /// <summary>
    /// Create multiple settings
    /// </summary>
    /// <param name="settings">The collection of settings to create.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of created or updated settings.</returns>
    public async Task<IEnumerable<Settings>> CreateSettingsAsync(
        IEnumerable<Settings> settings,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var resultEntities = new List<SettingsEntity>();
        var replaced = new HashSet<SettingsEntity>(ReferenceEqualityComparer.Instance);

        foreach (var setting in settings)
        {
            var entity = SettingsMapper.ToEntity(setting);
            var entityId = entity.Id;
            var originalId = entity.OriginalId;
            var key = entity.Key;
            // A setting's identity is its key — that is what ix_settings_tenant_id_key enforces —
            // so the key claims its row before either id does. Failing that, a legacy Mongo _id
            // addresses its row through OriginalId, not the derived key. A deleted setting keeps
            // its row and key, so creating it again restores that row, as a Nightscout v3 create
            // replaces the deleted document it matches.
            var stored = db.Settings.IncludingDeleted();
            var existingEntity = (string.IsNullOrEmpty(key)
                ? null
                : await stored.FirstOrDefaultAsync(s => s.Key == key, cancellationToken))
                ?? await stored.FirstOrDefaultAsync(
                    s => s.Id == entityId || (originalId != null && s.OriginalId == originalId),
                    cancellationToken
                );

            if (existingEntity != null)
            {
                // Through the mapper rather than CurrentValues.SetValues: the stored row keeps its
                // own primary key, which the derived one need not match.
                if (existingEntity.DeletedAt == null)
                    replaced.Add(existingEntity);
                setting.SrvCreated = existingEntity.SrvCreated?.ToUnixTimeMilliseconds() ?? setting.SrvCreated;
                SettingsMapper.UpdateEntity(existingEntity, setting);
                existingEntity.DeletedAt = null;
                await TouchAsync(db, existingEntity, cancellationToken);
                resultEntities.Add(existingEntity);
            }
            else
            {
                db.Settings.Add(entity);
                resultEntities.Add(entity);
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        var written = resultEntities.Select(SettingsMapper.ToDomainModel).ToList();
        await PublishAsync(
            created: [.. written.Where((_, i) => !replaced.Contains(resultEntities[i]))],
            updated: [.. written.Where((_, i) => replaced.Contains(resultEntities[i]))]);

        return written;
    }

    /// <inheritdoc />
    public async Task<SettingsPutOutcome> PutSettingsAsync(
        string id,
        Settings settings,
        CancellationToken cancellationToken = default
    )
    {
        if (await ReplaceAsync(id, settings, cancellationToken) is { } stored)
        {
            return stored;
        }

        settings.Id = null;
        settings.Key = id;
        settings.SrvCreated = settings.SrvModified;

        try
        {
            await using var db = await _contexts.CreateAsync(cancellationToken);
            var entity = SettingsMapper.ToEntity(settings);
            db.Settings.Add(entity);
            await db.SaveChangesAsync(cancellationToken);
            await PublishAsync(created: [SettingsMapper.ToDomainModel(entity)]);
            return SettingsPutOutcome.Inserted;
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // A concurrent PUT inserted this key first, or a concurrent DELETE left it deleted;
            // ours answers to what is stored now.
            if (await ReplaceAsync(id, settings, cancellationToken) is { } raced)
            {
                return raced;
            }

            throw;
        }
    }

    /// <summary>
    /// Replaces the live document <paramref name="id"/> names. Null when it names no document, live
    /// or deleted; a deleted one is left as it is.
    /// </summary>
    private async Task<SettingsPutOutcome?> ReplaceAsync(string id, Settings settings, CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindByIdAsync(db.Settings, id, cancellationToken);
        if (entity == null)
        {
            return await FindDeletedAsync(db, id, cancellationToken) is null ? null : SettingsPutOutcome.Deleted;
        }

        settings.Key = entity.Key;
        settings.SrvCreated = entity.SrvCreated?.ToUnixTimeMilliseconds() ?? settings.SrvModified;
        SettingsMapper.UpdateEntity(entity, settings);
        await TouchAsync(db, entity, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await PublishAsync(updated: [SettingsMapper.ToDomainModel(entity)]);
        return SettingsPutOutcome.Replaced;
    }

    /// <summary>
    /// Update an existing setting
    /// </summary>
    /// <param name="id">The unique identifier of the setting to update.</param>
    /// <param name="settings">The updated setting data.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updated setting, or null if not found.</returns>
    public async Task<Settings?> UpdateSettingsAsync(
        string id,
        Settings settings,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindByIdAsync(db.Settings, id, cancellationToken);

        if (entity == null)
        {
            return null;
        }

        SettingsMapper.UpdateEntity(entity, settings);
        await TouchAsync(db, entity, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        var updated = SettingsMapper.ToDomainModel(entity);
        await PublishAsync(updated: [updated]);

        return updated;
    }

    /// <summary>
    /// Soft-deletes the live setting <paramref name="id"/> names. <c>MutationAuditInterceptor</c>
    /// attributes the delete.
    /// </summary>
    /// <param name="id">The unique identifier of the setting to delete.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if a live setting was deleted, otherwise false.</returns>
    public async Task<bool> DeleteSettingsAsync(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindByIdAsync(db.Settings, id, cancellationToken);

        if (entity == null)
        {
            return false;
        }

        entity.DeletedAt = db.NowAtStoredPrecision();
        await db.SaveChangesAsync(cancellationToken);
        await PublishAsync(deleted: [SettingsMapper.ToDomainModel(entity)]);

        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredTombstone>> GetSettingsTombstonesAsync(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await FindDeletedAsync(db, id, cancellationToken) is { } entity
            ? [new StoredTombstone(
                db.Model.FindEntityType(typeof(SettingsEntity))!.GetTableName()!,
                entity.Id,
                null,
                db.Entry(entity).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue)]
            : [];
    }

    /// <inheritdoc />
    /// <remarks>
    /// Pages on <c>sys_updated_at</c> through <see cref="HistoryPage"/>, the clock a read serves as
    /// <c>srvModified</c>, so an edited setting is delivered again. A deleted setting is delivered
    /// whole with <c>isValid: false</c>.
    /// </remarks>
    public async Task<ModifiedSincePage<Settings>> GetSettingsModifiedSinceAsync(
        long cursorMills,
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entities = await HistoryPage.GetAsync(
            db,
            db.Settings.IncludingDeleted().AsNoTracking(),
            s => s.SysUpdatedAt,
            s => s.Id,
            cursorMills,
            limit,
            _logger,
            "settings",
            cancellationToken
        );

        return new ModifiedSincePage<Settings>(
            entities.Select(SettingsMapper.ToDomainModel).ToList(),
            entities.Count > 0 ? entities[^1].SysUpdatedAt.ToMills() : null
        );
    }

    /// <summary>
    /// Moves the row's <c>sys_updated_at</c>, which a read serves as <c>srvModified</c>, even when the
    /// write changes nothing else: upstream moves <c>srvModified</c> on every replace and patch, and
    /// the save stamps only a row with a real change. The connection is taken before the stamp, for
    /// the reason <see cref="HistoryHorizon"/> gives.
    /// </summary>
    private static async Task TouchAsync(NocturneDbContext db, SettingsEntity entity, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            await db.Database.OpenConnectionAsync(ct);
        entity.SysUpdatedAt = db.NowAtStoredPrecision();
    }

    /// <summary>The deleted setting <paramref name="id"/> names, tracked.</summary>
    private static Task<SettingsEntity?> FindDeletedAsync(
        NocturneDbContext db,
        string id,
        CancellationToken cancellationToken
    ) =>
        FindByIdAsync(db.Settings.IncludingDeleted().Where(s => s.DeletedAt != null), id, cancellationToken);

    /// <summary>
    /// Find a setting by any id a reader may hold: a legacy Mongo <c>_id</c>, the row's GUID, or
    /// the key, which is what a v3 <c>identifier</c> names.
    /// </summary>
    private static async Task<SettingsEntity?> FindByIdAsync(
        IQueryable<SettingsEntity> settings,
        string id,
        CancellationToken cancellationToken
    )
    {
        var entity = await settings.FirstOrDefaultAsync(
            RecordIdKey.Matching<SettingsEntity>(id),
            cancellationToken
        );

        return entity ?? await settings.FirstOrDefaultAsync(s => s.Key == id, cancellationToken);
    }

    /// <summary>
    /// Count settings
    /// </summary>
    /// <param name="findQuery">Optional search query string.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The total number of matching settings.</returns>
    public async Task<long> CountSettingsAsync(
        string? findQuery = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var query = db.Settings.AsNoTracking();

        // Apply find query filter if specified
        if (!string.IsNullOrEmpty(findQuery))
        {
            // Simple text search across key, notes, and value
            query = query.Where(s =>
                s.Key.Contains(findQuery)
                || (s.Notes != null && s.Notes.Contains(findQuery))
                || (s.Value != null && s.Value.Contains(findQuery))
            );
        }

        return await query.CountAsync(cancellationToken);
    }
}
