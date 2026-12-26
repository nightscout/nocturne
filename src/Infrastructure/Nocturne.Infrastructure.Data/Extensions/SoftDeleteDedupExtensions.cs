using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Soft-delete dedup helpers for the re-import guard. Blocking is decided from the
/// <c>deleted_by_user</c> flag carried on each soft-deletable row (maintained by the
/// audit interceptor and the bulk-delete helpers), so it needs no audit-log scan or per-entity
/// group-by. Its OR stays an index lookup only where each key has a live partial index and a
/// <c>deleted_by_user</c> companion for the planner to combine. The rule itself is
/// <see cref="SoftDeleteDedupExtensions.WhereBlocksRecreation{TEntity}"/>. The helpers that answer
/// which identities are held also count the blocks an erased record left
/// (<see cref="RecreationBlockStore"/>), which hold an identity as a user tombstone does.
/// </summary>
public static class SoftDeleteDedupExtensions
{
    /// <summary>
    /// Narrows <paramref name="source"/> to the rows whose external identity must not be
    /// re-created: an active row, or a soft-deleted row whose latest delete was
    /// user-initiated (its <c>deleted_by_user</c> flag is set). A row swept by the system
    /// (<c>deleted_by_user = false</c>), and an identity with no row at all, do NOT block —
    /// resync produces a fresh row with a new <c>Id</c> and the prior soft-deleted row is
    /// left in place for audit continuity.
    ///
    /// Depends on connector-pipeline sweep deletes being wrapped in
    /// <c>SystemAuditScope</c> at the call site so their delete carries no auth
    /// context (<c>deleted_by_user = false</c>).
    ///
    /// <paramref name="source"/> must have the soft-delete query filter lifted
    /// (<see cref="HistoryPage.IncludingDeleted{T}"/>), or no soft-deleted row can reach the predicate.
    /// </summary>
    public static IQueryable<TEntity> WhereBlocksRecreation<TEntity>(this IQueryable<TEntity> source)
        where TEntity : class, ISoftDeletable
        => source.Where(e => e.DeletedAt == null || EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty));

    /// <summary>
    /// <see cref="WhereBlocksRecreation{TEntity}"/> for a row <paramref name="ctx"/> already tracks:
    /// true for a live row and for a user tombstone, false for a row the system swept.
    /// </summary>
    public static bool BlocksRecreation<TEntity>(this NocturneDbContext ctx, TEntity row)
        where TEntity : class, ISoftDeletable
    {
        if (row.DeletedAt == null)
            return true;

        var entry = ctx.Entry(row);
        return entry.State == EntityState.Detached
            ? throw new InvalidOperationException(
                $"{typeof(TEntity).Name} is not tracked, so its user-delete flag cannot be read.")
            : entry.Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue;
    }

    /// <summary>
    /// <see cref="WhereBlocksRecreation{TEntity}"/> for state spans. A span whose category is not
    /// current (<see cref="StateSpanMapper.WhereCategoryIsCurrent"/>) is retired and blocks nothing,
    /// even when the user deleted it, so a re-upload of its legacy id writes a new span.
    /// </summary>
    public static IQueryable<StateSpanEntity> WhereBlocksSpanRecreation(this IQueryable<StateSpanEntity> source)
        => source.WhereCategoryIsCurrent().WhereBlocksRecreation();

    /// <summary>
    /// <see cref="GetBlockingLegacyIdsAsync{TEntity}(NocturneDbContext, HashSet{string}, CancellationToken)"/>
    /// for state spans, per <see cref="WhereBlocksSpanRecreation"/>.
    /// </summary>
    public static Task<RecreationBlocks<string>> GetBlockingSpanLegacyIdsAsync(
        this NocturneDbContext ctx,
        HashSet<string> legacyIds,
        CancellationToken ct = default)
        => ctx.GetBlockingLegacyIdsAsync(legacyIds, StateSpanMapper.IsCurrentCategory, ct);

    /// <summary>
    /// The rows of <typeparamref name="TEntity"/> in the context's tenant whose latest delete was the
    /// user's: the tombstones <see cref="WhereBlocksRecreation{TEntity}"/> holds against a re-upload.
    /// </summary>
    public static IQueryable<TEntity> UserTombstones<TEntity>(this NocturneDbContext ctx)
        where TEntity : class, ITenantScoped, ISoftDeletable
        => ctx.Set<TEntity>().UserTombstones();

    /// <summary>
    /// The rows of <paramref name="source"/> that are
    /// <see cref="UserTombstones{TEntity}(NocturneDbContext)"/>.
    /// </summary>
    public static IQueryable<TEntity> UserTombstones<TEntity>(this IQueryable<TEntity> source)
        where TEntity : class, ITenantScoped, ISoftDeletable
        => source.IncludingDeleted().AsNoTracking()
            .Where(e => e.DeletedAt != null
                     && EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty));

    /// <summary>
    /// Of the rows <see cref="WhereBlocksRecreation{TEntity}"/> kept for one external identity, the
    /// row that governs a re-upload of it: the live row when there is one — the write upserts that —
    /// otherwise the user tombstone, which blocks the write. The partial unique index counts live
    /// rows only, so a tombstone and a live row can share an identity.
    /// </summary>
    public static TEntity? GoverningRow<TEntity>(this IEnumerable<TEntity> rows)
        where TEntity : class, ISoftDeletable
    {
        TEntity? tombstone = null;
        foreach (var row in rows)
        {
            if (row.DeletedAt == null)
                return row;
            tombstone ??= row;
        }

        return tombstone;
    }

    /// <summary>
    /// The (DataSource, SyncIdentifier) pair as one key, or <see langword="null"/> when either half
    /// is missing and the row has no sync identity.
    /// </summary>
    public static string? SyncKey(this ISyncDedupable entity) => SyncKey(entity.DataSource, entity.SyncIdentifier);

    /// <inheritdoc cref="SyncKey(ISyncDedupable)"/>
    public static string? SyncKey(string? dataSource, string? syncIdentifier)
        => !string.IsNullOrEmpty(dataSource) && !string.IsNullOrEmpty(syncIdentifier)
            ? $"{dataSource}|{syncIdentifier}"
            : null;

    /// <summary>
    /// The <see cref="GoverningRow{TEntity}"/> of each <see cref="SyncKey(ISyncDedupable)"/> in
    /// <paramref name="incoming"/>, tracked so a live one can be updated in place. A key with no
    /// row blocking it per <see cref="WhereBlocksRecreation{TEntity}"/> is absent.
    /// </summary>
    /// <remarks>
    /// Matches sources and identifiers separately, so it over-fetches by a Cartesian amount; the data
    /// source is what lets the lookup seek the (tenant_id, data_source, sync_identifier) index and
    /// its user-tombstone companion. <paramref name="source"/> must have the soft-delete query
    /// filter lifted and the tenant kept.
    /// </remarks>
    public static async Task<Dictionary<string, TEntity>> GoverningRowsBySyncKeyAsync<TEntity>(
        this IQueryable<TEntity> source,
        IEnumerable<TEntity> incoming,
        CancellationToken ct = default)
        where TEntity : class, ISoftDeletable, ISyncDedupable
    {
        var keyed = incoming.Where(e => e.SyncKey() is not null).ToList();
        if (keyed.Count == 0)
            return new Dictionary<string, TEntity>(StringComparer.Ordinal);

        var sources = keyed.Select(e => e.DataSource!).Distinct().ToList();
        var syncIds = keyed.Select(e => e.SyncIdentifier!).Distinct().ToList();

        var rows = await source
            .WhereBlocksRecreation()
            .Where(e => sources.Contains(e.DataSource!) && syncIds.Contains(e.SyncIdentifier!))
            .ToListAsync(ct);

        return rows
            .GroupBy(e => e.SyncKey()!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.GoverningRow()!, StringComparer.Ordinal);
    }

    /// <summary>
    /// Returns the subset of <paramref name="legacyIds"/> that must be skipped on bulk
    /// insert, per <see cref="WhereBlocksRecreation{TEntity}"/>.
    /// </summary>
    public static Task<RecreationBlocks<string>> GetBlockingLegacyIdsAsync<TEntity>(
        this NocturneDbContext ctx,
        HashSet<string> legacyIds,
        CancellationToken ct = default)
        where TEntity : class, ILegacyIdentified
        => ctx.GetBlockingLegacyIdsAsync<TEntity>(legacyIds, _ => true, ct);

    /// <summary>
    /// As <see cref="GetBlockingLegacyIdsAsync{TEntity}(NocturneDbContext, HashSet{string}, CancellationToken)"/>,
    /// counting only the rows <paramref name="within"/> keeps.
    /// </summary>
    public static async Task<RecreationBlocks<string>> GetBlockingLegacyIdsAsync<TEntity>(
        this NocturneDbContext ctx,
        HashSet<string> legacyIds,
        Expression<Func<TEntity, bool>> within,
        CancellationToken ct = default)
        where TEntity : class, ILegacyIdentified
    {
        if (legacyIds.Count == 0)
            return RecreationBlocks<string>.None;

        var forms = LegacyKeyCase.LookupForms<TEntity>(legacyIds);
        var blocking = await ctx.Set<TEntity>().IncludingDeleted().AsNoTracking()
            .Where(e => e.LegacyId != null
                     && forms.Contains(e.LegacyId))
            .Where(within)
            .WhereBlocksRecreation()
            .Select(e => new { Key = e.LegacyId!, Live = e.DeletedAt == null })
            .ToListAsync(ct);

        return await ctx.WithStoredBlocksAsync<TEntity, string>(
            RecreationBlockKind.LegacyId, legacyIds, blocking.Select(b => (b.Key, b.Live)), ct);
    }

    /// <summary>
    /// <see cref="GetBlockingLegacyIdsAsync{TEntity}(NocturneDbContext, HashSet{string}, CancellationToken)"/>
    /// for a table keyed by <c>OriginalId</c> rather than <c>LegacyId</c>.
    /// </summary>
    public static Task<RecreationBlocks<string>> GetBlockingOriginalIdsAsync<TEntity>(
        this NocturneDbContext ctx,
        IReadOnlyCollection<string> originalIds,
        CancellationToken ct = default)
        where TEntity : class, ITenantScoped, ISoftDeletable, IOriginalIdentified
        => ctx.GetBlockingOriginalIdsAsync<TEntity>(originalIds, _ => true, blocksFrom: null, ct);

    /// <summary>
    /// As <see cref="GetBlockingOriginalIdsAsync{TEntity}(NocturneDbContext, IReadOnlyCollection{string}, CancellationToken)"/>,
    /// counting only the rows <paramref name="within"/> keeps and, unless it is null, only the blocks a row from
    /// <paramref name="blocksFrom"/> left: on a table whose dedup key pairs <c>OriginalId</c> with its source, the
    /// records sharing the rest of the write's key.
    /// </summary>
    public static async Task<RecreationBlocks<string>> GetBlockingOriginalIdsAsync<TEntity>(
        this NocturneDbContext ctx,
        IReadOnlyCollection<string> originalIds,
        Expression<Func<TEntity, bool>> within,
        string? blocksFrom,
        CancellationToken ct = default)
        where TEntity : class, ITenantScoped, ISoftDeletable, IOriginalIdentified
    {
        if (originalIds.Count == 0)
            return RecreationBlocks<string>.None;

        var ids = originalIds.ToList();
        var blocking = await ctx.Set<TEntity>().IncludingDeleted().AsNoTracking()
            .Where(e => e.OriginalId != null
                     && ids.Contains(e.OriginalId))
            .Where(within)
            .WhereBlocksRecreation()
            .Select(e => new { Key = e.OriginalId!, Live = e.DeletedAt == null })
            .ToListAsync(ct);

        var blocks = blocksFrom is null
            ? await ctx.HeldKeysAsync<TEntity>(RecreationBlockKind.OriginalId, ids, ct)
            : await ctx.HeldKeysFromAsync<TEntity>(RecreationBlockKind.OriginalId, ids, blocksFrom, ct);
        return RecreationBlocks<string>.From(
            blocking.Select(b => (b.Key, b.Live)).Concat(blocks.Select(key => (key, false))));
    }

    /// <summary>
    /// The legacy ids among <paramref name="incoming"/> that must not be inserted: as the id-set
    /// overload, except that a user tombstone does not hold a legacy id against a row that
    /// <see cref="TreatmentClientId.IsDifferentRecord"/> says is another client record. The unique
    /// legacy-id index counts live rows only, so the new row inserts beside the tombstone. A live row of
    /// another client record does not hold the id against a tombstone of this one: the user deleted it.
    /// </summary>
    public static async Task<RecreationBlocks<string>> GetBlockingLegacyIdsAsync<TEntity>(
        this NocturneDbContext ctx,
        IEnumerable<TEntity> incoming,
        CancellationToken ct = default)
        where TEntity : class, IV4Entity
    {
        var clientIds = new Dictionary<string, IReadOnlyList<string?>>(StringComparer.Ordinal);
        foreach (var entity in incoming)
        {
            if (!string.IsNullOrEmpty(entity.LegacyId))
                clientIds.TryAdd(entity.LegacyId, TreatmentClientId.AllOf((entity as V4TimeSeriesEntityBase)?.AdditionalPropertiesJson));
        }

        if (!typeof(V4TimeSeriesEntityBase).IsAssignableFrom(typeof(TEntity)) || clientIds.Values.All(ids => ids.All(id => id is null)))
            return await ctx.GetBlockingLegacyIdsAsync<TEntity>(clientIds.Keys.ToHashSet(StringComparer.Ordinal), ct);

        var rows = await ctx.GetBlockingClientIdsAsync<TEntity>(clientIds.Keys, ct);
        bool SameRecord((string Key, bool Live, IReadOnlyList<string?> ClientIds) row) =>
            !TreatmentClientId.IsDifferentRecord(row.Key, clientIds[row.Key], row.ClientIds);
        var deletedByUser = rows.Where(r => !r.Live && SameRecord(r)).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        return RecreationBlocks<string>.From(rows
            .Where(r => SameRecord(r) || (r.Live && !deletedByUser.Contains(r.Key)))
            .Select(r => (r.Key, r.Live)));
    }

    /// <summary>
    /// The client ids a block an erased row left is read with: none, so it is the same record as every
    /// write under its id, and holds the id as a user delete of that record does, beside a live row of
    /// another client record too.
    /// </summary>
    /// <remarks>
    /// The erased record cannot be told apart from another client record with its content. Holding the
    /// id may drop a write of a different record; letting it pass would re-create the erased one.
    /// </remarks>
    public static IReadOnlyList<string?> ErasedRecordClientIds => TreatmentClientId.None;

    /// <summary>
    /// The rows that hold each of <paramref name="legacyIds"/> against a re-creation, per
    /// <see cref="WhereBlocksRecreation{TEntity}"/>, each with whether it is live and its client ids
    /// (<see cref="TreatmentClientId.AllOf(string)"/>). A block an erased row left is a tombstone with
    /// <see cref="ErasedRecordClientIds"/>.
    /// </summary>
    public static async Task<List<(string Key, bool Live, IReadOnlyList<string?> ClientIds)>> GetBlockingClientIdsAsync<TEntity>(
        this NocturneDbContext ctx,
        IReadOnlyCollection<string> legacyIds,
        CancellationToken ct = default)
        where TEntity : class, ILegacyIdentified
    {
        if (legacyIds.Count == 0)
            return [];

        var ids = legacyIds.ToList();
        var forms = LegacyKeyCase.LookupForms<TEntity>(ids);
        var rows = await ctx.Set<TEntity>().IncludingDeleted().AsNoTracking()
            .Where(e => e.LegacyId != null
                     && forms.Contains(e.LegacyId))
            .WhereBlocksRecreation()
            .Select(e => new
            {
                Key = e.LegacyId!,
                Live = e.DeletedAt == null,
                Json = EF.Property<string?>(e, nameof(V4TimeSeriesEntityBase.AdditionalPropertiesJson)),
            })
            .ToListAsync(ct);
        var blocks = await ctx.HeldKeysAsync<TEntity>(RecreationBlockKind.LegacyId, ids, ct);

        return
        [
            .. rows.Select(r => (r.Key, r.Live, TreatmentClientId.AllOf(r.Json))),
            .. blocks.Select(key => (key, false, ErasedRecordClientIds)),
        ];
    }

    /// <summary>
    /// Sibling of <see cref="GetBlockingLegacyIdsAsync{TEntity}(NocturneDbContext, HashSet{string}, CancellationToken)"/> for
    /// <c>DeviceStatusExtrasEntity</c>, keyed by its <c>CorrelationId</c> (Guid) instead of a
    /// <c>LegacyId</c> (string).
    /// </summary>
    public static async Task<RecreationBlocks<Guid>> GetBlockingCorrelationIdsAsync(
        this NocturneDbContext ctx,
        HashSet<Guid> correlationIds,
        CancellationToken ct = default)
    {
        if (correlationIds.Count == 0)
            return RecreationBlocks<Guid>.None;

        var blocking = await ctx.DeviceStatusExtras.IncludingDeleted().AsNoTracking()
            .Where(e => correlationIds.Contains(e.CorrelationId))
            .WhereBlocksRecreation()
            .Select(e => new { Key = e.CorrelationId, Live = e.DeletedAt == null })
            .ToListAsync(ct);

        return await ctx.WithStoredBlocksAsync<DeviceStatusExtrasEntity>(
            correlationIds, blocking.Select(b => (b.Key, b.Live)), ct);
    }

    /// <summary>
    /// <see cref="GetBlockingCorrelationIdsAsync(NocturneDbContext, HashSet{Guid}, CancellationToken)"/>
    /// for a V4 record table whose rows are keyed by the status they came from rather than a legacy id.
    /// </summary>
    public static async Task<RecreationBlocks<Guid>> GetBlockingCorrelationIdsAsync<TEntity>(
        this NocturneDbContext ctx,
        HashSet<Guid> correlationIds,
        CancellationToken ct = default)
        where TEntity : class, IV4Entity, ISoftDeletable
    {
        if (correlationIds.Count == 0)
            return RecreationBlocks<Guid>.None;

        var blocking = await ctx.Set<TEntity>().IncludingDeleted().AsNoTracking()
            .Where(e => e.CorrelationId != null && correlationIds.Contains(e.CorrelationId.Value))
            .WhereBlocksRecreation()
            .Select(e => new { Key = e.CorrelationId!.Value, Live = e.DeletedAt == null })
            .ToListAsync(ct);

        return await ctx.WithStoredBlocksAsync<TEntity>(correlationIds, blocking.Select(b => (b.Key, b.Live)), ct);
    }

    /// <summary>
    /// The <see cref="SyncKey(ISyncDedupable)"/>s of <paramref name="incoming"/> that a block holds
    /// against <typeparamref name="TEntity"/>'s table. A write skips one unless a live row holds it too.
    /// </summary>
    public static Task<IReadOnlySet<string>> GetStoredSyncKeyBlocksAsync<TEntity>(
        this NocturneDbContext ctx, IEnumerable<TEntity> incoming, CancellationToken ct = default)
        where TEntity : class, ISyncDedupable
        => ctx.HeldKeysAsync<TEntity>(RecreationBlockKind.SyncKey, incoming.Select(e => e.SyncKey()).OfType<string>(), ct);

    /// <summary>
    /// <paramref name="rows"/>, the identities stored rows hold, with each of <paramref name="keys"/>
    /// that a block holds counted as a user tombstone.
    /// </summary>
    private static async Task<RecreationBlocks<TKey>> WithStoredBlocksAsync<TEntity, TKey>(
        this NocturneDbContext ctx,
        string kind,
        IEnumerable<TKey> keys,
        IEnumerable<(TKey Key, bool Live)> rows,
        CancellationToken ct)
        where TEntity : class
        where TKey : notnull
    {
        var byText = keys.Distinct().ToDictionary(k => k.ToString()!, StringComparer.Ordinal);
        var held = await ctx.HeldKeysAsync<TEntity>(kind, byText.Keys, ct);
        return RecreationBlocks<TKey>.From(rows.Concat(held.Select(key => (byText[key], false))));
    }

    private static Task<RecreationBlocks<Guid>> WithStoredBlocksAsync<TEntity>(
        this NocturneDbContext ctx,
        IEnumerable<Guid> correlationIds,
        IEnumerable<(Guid Key, bool Live)> rows,
        CancellationToken ct)
        where TEntity : class
        => ctx.WithStoredBlocksAsync<TEntity, Guid>(RecreationBlockKind.CorrelationId, correlationIds, rows, ct);

    /// <summary>The blocked legacy ids, as the key readers answer them.</summary>
    public static HeldLegacyIds ToHeldLegacyIds(this RecreationBlocks<string> blocks) =>
        new(blocks.Held, blocks.DeletedByUser);
}

/// <summary>
/// The identities a bulk insert must skip, per
/// <see cref="SoftDeleteDedupExtensions.WhereBlocksRecreation{TEntity}"/>, split by what holds them.
/// </summary>
/// <param name="Held">Every blocked identity: skip these.</param>
/// <param name="DeletedByUser">
/// The identities in <paramref name="Held"/> held only by a row the user deleted. The rest are held by
/// a live row, so the record is already stored and skipping it loses nothing.
/// </param>
public sealed record RecreationBlocks<TKey>(IReadOnlySet<TKey> Held, IReadOnlySet<TKey> DeletedByUser)
    where TKey : notnull
{
    public static RecreationBlocks<TKey> None { get; } = new(new HashSet<TKey>(), new HashSet<TKey>());

    /// <summary>
    /// A tombstone and a live row can share an identity (see
    /// <see cref="SoftDeleteDedupExtensions.GoverningRow{TEntity}"/>), and the live row governs.
    /// </summary>
    public static RecreationBlocks<TKey> From(IEnumerable<(TKey Key, bool Live)> rows)
    {
        var held = new HashSet<TKey>();
        var live = new HashSet<TKey>();
        foreach (var (key, isLive) in rows)
        {
            held.Add(key);
            if (isLive)
                live.Add(key);
        }

        return new RecreationBlocks<TKey>(held, held.Except(live).ToHashSet());
    }

    /// <summary>Each held key with whether a live row holds it, as <see cref="From"/> takes them.</summary>
    public IEnumerable<(TKey Key, bool Live)> Rows() => Held.Select(key => (key, !DeletedByUser.Contains(key)));
}
