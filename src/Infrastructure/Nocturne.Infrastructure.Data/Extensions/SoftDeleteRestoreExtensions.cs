using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>A restore made with <see cref="SoftDeleteRestoreExtensions.RestoreDeletedGroupAsync{TEntity}(NocturneDbContext, IEnumerable{Guid}, string, CancellationToken)"/>.</summary>
/// <param name="Restored">The requested rows restored.</param>
/// <param name="Conflicts">The requested ids left deleted for a key clash.</param>
/// <param name="Copies">
/// The other copies in their duplicate groups restored with them that the caller's history clamp shows
/// it. A copy the clamp hides is restored too, and left out. An inferred sensor start that detection
/// turned off hides is held here, so a reader-facing use reads them back through the filtered set.
/// </param>
/// <param name="Promoted">
/// The live rows made their group's primary because its primary stayed deleted. One may be a row the
/// caller's history clamp hides, so a caller reads them back through its own context.
/// </param>
/// <param name="Reidentified">
/// The live primaries that kept their place in a group the restore moved the served identity of
/// (<see cref="GroupRepoint.Reidentified"/>), read back as <paramref name="Promoted"/> are.
/// </param>
/// <param name="StreamPromoted">
/// The glucose readings the restore made canonical in a bucket, and stamped
/// (<see cref="GlucoseStreamFlags"/>); empty for any other type.
/// </param>
/// <param name="Demoted">The live rows a restored one took the group back from, now hidden copies.</param>
/// <param name="Settled">
/// The state spans whose end the restore wrote (<see cref="StateSpanSupersessionExtensions.SupersedeByArrivedAsync"/>),
/// the restored ones included, read back as <paramref name="Promoted"/> are; empty for any other type.
/// </param>
/// <param name="Hidden">See <see cref="BulkRestoreResult{T}.Hidden"/>; empty for a restore of one row, which has no place to answer it.</param>
public sealed record GroupRestore<TEntity>(
    IReadOnlyList<TEntity> Restored,
    IReadOnlyList<Guid> Conflicts,
    IReadOnlyList<TEntity> Copies,
    IReadOnlyList<Guid> Promoted,
    IReadOnlyList<Guid> Reidentified,
    IReadOnlyList<Guid> StreamPromoted,
    IReadOnlyList<Guid> Demoted,
    IReadOnlyList<Guid> Settled,
    IReadOnlyList<Guid> Hidden);

/// <summary>
/// Restore and trash-listing over <see cref="ISoftDeletable.DeletedAt"/>, for every tenant-scoped
/// soft-deletable row.
/// </summary>
/// <remarks>
/// The key is read through <see cref="EF.Property{TProperty}"/> because <c>PatientDeviceEntity</c>
/// and <c>PatientInsulinEntity</c> declare it on no interface.
/// </remarks>
public static class SoftDeleteRestoreExtensions
{
    private const string IdProperty = "Id";
    private const string LegacyIdProperty = nameof(ILegacyIdentified.LegacyId);
    private const string DataSourceProperty = nameof(ISyncDedupable.DataSource);
    private const string SyncIdentifierProperty = nameof(ISyncDedupable.SyncIdentifier);

    /// <summary>
    /// Clears <see cref="ISoftDeletable.DeletedAt"/> on this tenant's soft-deleted row with the given
    /// key and returns the tracked entity. <paramref name="recordType"/> names the domain type in the
    /// not-found and conflict messages.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No soft-deleted row with that key in this tenant.</exception>
    /// <exception cref="RecreationBlockedException">
    /// A live row holds a unique key the restored row would take, per
    /// <see cref="FindLiveKeyClashesAsync{TEntity}"/> or <see cref="SaveRestoreAsync"/>. The row
    /// stays deleted.
    /// </exception>
    public static async Task<TEntity> RestoreDeletedAsync<TEntity>(
        this NocturneDbContext ctx, Guid id, string recordType, CancellationToken ct = default)
        where TEntity : class, ITenantScoped, ISoftDeletable
        => (await ctx.RestoreDeletedGroupAsync<TEntity>(id, recordType, ct)).Restored[0];

    /// <summary>
    /// <see cref="RestoreDeletedAsync{TEntity}(NocturneDbContext, Guid, string, CancellationToken)"/>,
    /// together with the copies in the row's duplicate group that were deleted with it
    /// (<see cref="RestoreInGroupsAsync{TEntity}"/>).
    /// </summary>
    /// <exception cref="KeyNotFoundException">No soft-deleted row with that key in this tenant.</exception>
    /// <exception cref="RecreationBlockedException">
    /// A live row holds a unique key the restored row would take. Nothing is restored.
    /// </exception>
    public static Task<GroupRestore<TEntity>> RestoreDeletedGroupAsync<TEntity>(
        this NocturneDbContext ctx, Guid id, string recordType, CancellationToken ct = default)
        where TEntity : class, ITenantScoped, ISoftDeletable
        => ctx.RestoreInGroupsAsync<TEntity>(async token =>
        {
            var entity = await ctx.DeletedRows<TEntity>()
                .Where(e => EF.Property<Guid>(e, IdProperty) == id)
                .FirstOrDefaultAsync(token)
                ?? throw new KeyNotFoundException($"Soft-deleted {recordType} {id} not found");

            if ((await ctx.FindLiveKeyClashesAsync([entity], token))[0] is { } held)
                throw RecreationBlockedException.ForRestore(recordType, held);

            return ([entity], []);
        }, recordType, nameHidden: false, ct);

    /// <summary>
    /// Clears <see cref="ISoftDeletable.DeletedAt"/> on every soft-deleted row of this tenant whose key
    /// is in <paramref name="ids"/>, and returns those rows. Keys that are unknown or already live are
    /// silently skipped. A row found by <see cref="FindLiveKeyClashesAsync{TEntity}"/> stays deleted
    /// and its key is returned in <see cref="BulkRestoreResult{T}.Conflicts"/>.
    /// </summary>
    /// <exception cref="RecreationBlockedException">
    /// The save lost the race <see cref="SaveRestoreAsync"/> describes. The whole batch stays deleted.
    /// </exception>
    public static async Task<BulkRestoreResult<TEntity>> RestoreDeletedAsync<TEntity>(
        this NocturneDbContext ctx, IEnumerable<Guid> ids, string recordType, CancellationToken ct = default)
        where TEntity : class, ITenantScoped, ISoftDeletable
    {
        var restore = await ctx.RestoreDeletedGroupAsync<TEntity>(ids, recordType, ct);
        return new BulkRestoreResult<TEntity> { Restored = restore.Restored, Conflicts = restore.Conflicts, Hidden = restore.Hidden };
    }

    /// <summary>
    /// <see cref="RestoreDeletedAsync{TEntity}(NocturneDbContext, IEnumerable{Guid}, string, CancellationToken)"/>,
    /// together with the copies in each restored row's duplicate group that were deleted with it
    /// (<see cref="RestoreInGroupsAsync{TEntity}"/>).
    /// </summary>
    /// <exception cref="RecreationBlockedException">
    /// The save lost the race <see cref="SaveRestoreAsync"/> describes. The whole batch stays deleted.
    /// </exception>
    public static Task<GroupRestore<TEntity>> RestoreDeletedGroupAsync<TEntity>(
        this NocturneDbContext ctx, IEnumerable<Guid> ids, string recordType, CancellationToken ct = default)
        where TEntity : class, ITenantScoped, ISoftDeletable
    {
        var idSet = ids.ToHashSet();
        return ctx.RestoreInGroupsAsync<TEntity>(async token =>
        {
            await ctx.PlanForEachArrayAsync(idSet.Count, token);
            // Newest deletion first, so of two deleted rows sharing a key the later one is restored.
            var entities = await ctx.DeletedRows<TEntity>()
                .Where(e => idSet.Contains(EF.Property<Guid>(e, IdProperty)))
                .OrderByDescending(e => e.DeletedAt)
                .ToListAsync(token);

            var clashes = await ctx.FindLiveKeyClashesAsync(entities, token);
            var restoring = new List<TEntity>(entities.Count);
            var conflicts = new List<Guid>();
            for (var i = 0; i < entities.Count; i++)
            {
                if (clashes[i] is null)
                    restoring.Add(entities[i]);
                else
                    conflicts.Add(ctx.IdOf(entities[i]));
            }

            return (restoring, conflicts);
        }, recordType, nameHidden: true, ct);
    }

    /// <summary>
    /// Restores the rows <paramref name="pick"/> chooses, in one transaction, so that each duplicate
    /// group they belong to reads as it did before the delete. A user's delete of one record deleted
    /// every copy in its group at one <see cref="ISoftDeletable.DeletedAt"/>
    /// (<see cref="DuplicateDelete.EveryCopy"/>), and reads show a group only through its primary
    /// (<see cref="ReadVisibilityFilter.ExcludeDuplicates{TEntity}"/>); restoring one non-primary copy
    /// alone would bring back a row no read shows, so a dose would not count in IOB/COB. The group's
    /// copies deleted at the restored row's instant come back with it, unless a live row holds a
    /// unique key one would take. A group still left without a live primary, because its primary was
    /// deleted by another delete, is repointed onto a live copy, whose <c>SysUpdatedAt</c> moves so
    /// a v3 history client is sent it, as is a group a restored record outranks the primary of
    /// (<see cref="DuplicateGroupPrimaries.RepointRestoredGroupsAsync"/>).
    /// </summary>
    /// <remarks>
    /// Every restored row is saved through the change tracker, so each gets its own audit row and a
    /// fresh <c>SysUpdatedAt</c>. A co-deleted copy the caller's history clamp hides is restored as
    /// well, read and saved by id with the clamp lifted after the rest are saved
    /// (<see cref="DuplicateGroupPrimaries.SaveHiddenAsync{TEntity}"/>), and is not given back. A
    /// restored state span ends the spans it supersedes again, and is ended at its own successor
    /// (<see cref="StateSpanSupersessionExtensions.SupersedeByArrivedAsync"/>); the rows given back carry
    /// the ends written.
    /// </remarks>
    /// <param name="ctx">The context the restore writes through.</param>
    /// <param name="pick">Loads the rows to restore, tracked, and the ids refused for a key clash.</param>
    /// <param name="recordType">The domain type named in a conflict's message.</param>
    /// <param name="nameHidden">Whether to read <see cref="GroupRestore{TEntity}.Hidden"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    private static Task<GroupRestore<TEntity>> RestoreInGroupsAsync<TEntity>(
        this NocturneDbContext ctx,
        Func<CancellationToken, Task<(List<TEntity> Restoring, List<Guid> Conflicts)>> pick,
        string recordType,
        bool nameHidden,
        CancellationToken ct)
        where TEntity : class, ITenantScoped, ISoftDeletable
        => ctx.ExecuteInTransactionAsync(async token =>
        {
            var (restoring, conflicts) = await pick(token);
            var dedup = DuplicateGroupPrimaries.RecordTypeOf<TEntity>();

            List<TEntity> copies = [];
            List<TEntity> hidden = [];
            if (dedup is { } type && restoring.Count > 0)
            {
                await DuplicateGroupPrimaries.LockGroupsOfAsync(ctx, type, [.. restoring.Select(ctx.IdOf)], token);
                var (shown, unseen) = await ctx.CoDeletedCopiesAsync(type, restoring, token);
                var clashes = await ctx.FindLiveKeyClashesAsync([.. restoring, .. shown, .. unseen], token);
                copies = shown.Where((_, i) => clashes[restoring.Count + i] is null).ToList();
                hidden = unseen.Where((_, i) => clashes[restoring.Count + shown.Count + i] is null).ToList();
                foreach (var refused in unseen.Except(hidden))
                    ctx.Entry(refused).State = EntityState.Detached;
            }

            using var wide = typeof(TEntity) == typeof(SensorGlucoseEntity)
                ? await GlucoseStreamFlags.DeferIfWideAsync(ctx, restoring.Count + copies.Count + hidden.Count, token)
                : null;
            var released = new List<Guid>();
            foreach (var entity in restoring.Concat(copies))
                Restore(entity);

            await ctx.SaveRestoreAsync(recordType, token);
            List<Guid> restoredIds = [.. restoring.Concat(copies).Concat(hidden).Select(ctx.IdOf)];
            await ctx.RestoreHiddenAsync(hidden, Restore, recordType, token);
            await LoopRecords.ReleaseCopiesAsync<TEntity>(ctx, released, token);
            await ctx.ReleaseFoodLogKeysAsync(
                [
                    .. restoring.Concat(copies).Concat(hidden).OfType<CarbIntakeEntity>()
                        .Where(e => e.DataSource is not null && e.SyncIdentifier is not null)
                        .Select(e => (e.DataSource!, e.SyncIdentifier!)),
                ],
                token);
            List<Guid> settled = [];
            HashSet<Guid> ending = [];
            if (typeof(TEntity) == typeof(StateSpanEntity))
            {
                var ends = await ctx.SupersedeByArrivedAsync(restoredIds, asGiven: false, token);
                ctx.AcceptWrittenEnds(ends, restoring.Concat(copies).OfType<StateSpanEntity>());
                settled = [.. ends.Keys];
                ending = [.. ends.Where(e => !restoredIds.Contains(e.Key)).Select(e => e.Value.SupersededById).OfType<Guid>()];
            }

            var repoint = dedup is { } restoredType && restoring.Count > 0
                ? await DuplicateGroupPrimaries.RepointRestoredGroupsAsync(
                    ctx, restoredType, restoredIds, ctx.NowAtStoredPrecision(), token)
                : GroupRepoint.None;
            // Stryker disable once Conditional : the true variant runs the call for another type, which finds no reading among its ids and returns none, and on PostgreSQL differs only in the walk a wide delete or restore requests, which no SQLite test sees; the false variant is killed by the glucose delete and restore tests
            var streamPromoted = typeof(TEntity) == typeof(SensorGlucoseEntity)
                ? await GlucoseStreamFlags.AfterRowsChangedAsync(ctx, restoredIds, token)
                : [];

            return new GroupRestore<TEntity>(
                restoring, conflicts, copies, repoint.Promoted, repoint.Reidentified, [.. repoint.StreamPromoted.Union(streamPromoted)],
                repoint.Demoted, settled,
                nameHidden && dedup is { } linked
                    ? await ctx.HiddenCopiesAsync(
                        linked, [.. restoring.Select(ctx.IdOf)], restoredIds.Union(repoint.Promoted).ToHashSet(), ending, token)
                    : []);

            void Restore(TEntity entity)
            {
                entity.DeletedAt = null;
                if (LoopRecords.Release(ctx, entity))
                    released.Add(ctx.IdOf(entity));
            }
        }, ct: ct);

    /// <summary>
    /// The rows of <paramref name="requested"/> in a group whose primary is not in <paramref name="broughtBack"/>, so
    /// reads showed it before the restore. A group with a member in <paramref name="ending"/>, the restored spans that
    /// ended a live one, is left out: the restore changed what is shown.
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> HiddenCopiesAsync(
        this NocturneDbContext ctx, RecordType recordType, Guid[] requested, IReadOnlySet<Guid> broughtBack,
        IReadOnlySet<Guid> ending, CancellationToken ct)
    {
        var asked = requested.ToHashSet();
        return
        [
            .. (await DuplicateGroupPrimaries.GroupLinksAsync(ctx, recordType, requested, ct))
                .GroupBy(l => l.CanonicalId)
                .Where(group => group.Any(l => l.IsPrimary && !broughtBack.Contains(l.RecordId))
                    && !group.Any(l => ending.Contains(l.RecordId)))
                .SelectMany(group => group.Select(l => l.RecordId).Where(asked.Contains)),
        ];
    }

    /// <summary>
    /// The soft-deleted rows linked into the duplicate groups of <paramref name="restoring"/> whose
    /// <see cref="ISoftDeletable.DeletedAt"/> is that of a row being restored from the same group:
    /// the copies one delete took together. <c>Hidden</c> are those the caller's history clamp hides
    /// (<see cref="DuplicateGroupPrimaries.HiddenRowsAsync{TEntity}"/>).
    /// </summary>
    private static async Task<(List<TEntity> Shown, List<TEntity> Hidden)> CoDeletedCopiesAsync<TEntity>(
        this NocturneDbContext ctx, RecordType recordType, IReadOnlyList<TEntity> restoring, CancellationToken ct)
        where TEntity : class, ITenantScoped, ISoftDeletable
    {
        var key = RecordTypeKeys.Key(recordType);
        var deletedAtById = restoring.ToDictionary(ctx.IdOf, e => e.DeletedAt);
        var ids = deletedAtById.Keys.ToArray();

        var ownLinks = await ctx.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && ids.Contains(lr.RecordId))
            .Select(lr => new { lr.CanonicalId, lr.RecordId })
            .ToListAsync(ct);
        if (ownLinks.Count == 0)
            return ([], []);

        var stampsByGroup = ownLinks
            .GroupBy(l => l.CanonicalId)
            .ToDictionary(g => g.Key, g => g.Select(l => deletedAtById[l.RecordId]).ToHashSet());
        var canonicals = stampsByGroup.Keys.ToArray();
        var mateLinks = await ctx.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && canonicals.Contains(lr.CanonicalId) && !ids.Contains(lr.RecordId))
            .Select(lr => new { lr.CanonicalId, lr.RecordId })
            .ToListAsync(ct);
        if (mateLinks.Count == 0)
            return ([], []);

        var mateIds = mateLinks.Select(l => l.RecordId).Distinct().ToArray();
        var groupsOf = mateLinks.ToLookup(l => l.RecordId, l => l.CanonicalId);
        var deletedMates = await DuplicateGroupPrimaries.GroupCopies(ctx.DeletedRows<TEntity>())
            .Where(e => mateIds.Contains(EF.Property<Guid>(e, IdProperty)))
            .ToListAsync(ct);
        var hiddenMates = await DuplicateGroupPrimaries.HiddenRowsAsync(
            ctx, ctx.DeletedRows<TEntity>(), mateIds, deletedMates.Select(ctx.IdOf), ct);

        var hidden = hiddenMates.Where(CoDeleted).ToList();
        foreach (var other in hiddenMates.Except(hidden))
            ctx.Entry(other).State = EntityState.Detached;
        return (deletedMates.Where(CoDeleted).ToList(), hidden);

        bool CoDeleted(TEntity mate) => groupsOf[ctx.IdOf(mate)].Any(c => stampsByGroup[c].Contains(mate.DeletedAt));
    }

    /// <summary>
    /// Restores <paramref name="hidden"/>, co-deleted copies the caller's history clamp hides, by id
    /// with the clamp lifted (<see cref="DuplicateGroupPrimaries.SaveHiddenAsync{TEntity}"/>).
    /// </summary>
    private static Task RestoreHiddenAsync<TEntity>(
        this NocturneDbContext ctx, IReadOnlyList<TEntity> hidden, Action<TEntity> restore, string recordType, CancellationToken ct)
        where TEntity : class, ISoftDeletable
        => RefuseKeyClashAsync(
            () => DuplicateGroupPrimaries.SaveHiddenAsync(ctx, hidden, restore, ct), recordType);

    private static Guid IdOf(this NocturneDbContext ctx, object entity)
        => (Guid)ctx.Entry(entity).Property(IdProperty).CurrentValue!;

    /// <summary>Saves a restore (<see cref="RefuseKeyClashAsync"/>).</summary>
    private static Task SaveRestoreAsync(this NocturneDbContext ctx, string recordType, CancellationToken ct)
        => RefuseKeyClashAsync(() => ctx.SaveChangesAsync(ct), recordType);

    /// <summary>
    /// Runs a restore's save, answering a unique violation as the refusal the clash check would have
    /// given. A live row written after <see cref="FindLiveKeyClashesAsync{TEntity}"/> read the table is
    /// caught only by the index, and which key it took is not known here.
    /// </summary>
    private static async Task RefuseKeyClashAsync(Func<Task> save, string recordType)
    {
        try
        {
            await save();
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            throw RecreationBlockedException.ForRestore(recordType, "one of its unique keys");
        }
    }

    /// <summary>
    /// For each of <paramref name="candidates"/>, the unique key restoring it would clash on, or null
    /// when it restores cleanly. The keys are those the partial unique indexes over
    /// <c>deleted_at IS NULL</c> enforce: the legacy id on
    /// <see cref="NocturneDbContext.LegacyIdKeyedEntities"/> and the sync key on
    /// <see cref="NocturneDbContext.SyncDedupedEntities"/>. A key is held
    /// by a live row of this tenant, or by an earlier candidate that restores cleanly. A food log's sync
    /// identifier is held in either of its forms (<see cref="FoodLogForms"/>).
    /// </summary>
    /// <remarks>
    /// The live rows are read with the history clamp lifted (<see cref="HistoryClampLiftExtensions"/>):
    /// the index the restore must not trip spans the whole tenant, and a clamped reader would miss a
    /// holder older than its window. Only which wanted keys are held is read, and the refusal names
    /// the candidate's own key.
    /// </remarks>
    private static async Task<string?[]> FindLiveKeyClashesAsync<TEntity>(
        this NocturneDbContext ctx, IReadOnlyList<TEntity> candidates, CancellationToken ct)
        where TEntity : class, ITenantScoped, ISoftDeletable
    {
        var clashes = new string?[candidates.Count];
        var byLegacyId = NocturneDbContext.LegacyIdKeyedEntities.Contains(typeof(TEntity));
        var bySyncKey = NocturneDbContext.SyncDedupedEntities.Contains(typeof(TEntity));
        if (candidates.Count == 0 || (!byLegacyId && !bySyncKey))
            return clashes;

        var live = ctx.Set<TEntity>().IncludingDeleted().AsNoTracking()
            .Where(e => e.DeletedAt == null);

        var keys = candidates.Select(c =>
        {
            var legacyId = byLegacyId ? ctx.KeyValue(c, LegacyIdProperty) : null;
            (string DataSource, string SyncIdentifier)? syncKey =
                bySyncKey
                && ctx.KeyValue(c, DataSourceProperty) is { } dataSource
                && ctx.KeyValue(c, SyncIdentifierProperty) is { } syncIdentifier
                    ? (dataSource, syncIdentifier)
                    : null;
            return (LegacyId: legacyId, SyncKey: syncKey);
        }).ToList();

        var heldLegacyIds = new HashSet<string>(StringComparer.Ordinal);
        var wantedLegacyIds = keys.Select(k => k.LegacyId).OfType<string>().Distinct().ToList();
        if (wantedLegacyIds.Count > 0)
        {
            heldLegacyIds.UnionWith(await ctx.WriteWithHistoryClampLiftedAsync(token => live
                .Select(e => EF.Property<string>(e, LegacyIdProperty))
                .Where(legacyId => wantedLegacyIds.Contains(legacyId))
                .ToListAsync(token), ct));
        }

        var heldSyncKeys = new HashSet<(string DataSource, string SyncIdentifier)>();
        var wantedSyncIdentifiers = keys.Select(k => k.SyncKey?.SyncIdentifier).OfType<string>()
            .SelectMany(FoodLogCarbs.FormsOf).Distinct().ToList();
        if (wantedSyncIdentifiers.Count > 0)
        {
            if (wantedSyncIdentifiers.Any(FoodLogForms.Has))
                await ctx.LockFoodLogsAsync(ct);
            var rows = await ctx.WriteWithHistoryClampLiftedAsync(token => live
                .Where(e => EF.Property<string?>(e, DataSourceProperty) != null
                         && wantedSyncIdentifiers.Contains(EF.Property<string>(e, SyncIdentifierProperty)))
                .Select(e => new
                {
                    DataSource = EF.Property<string>(e, DataSourceProperty),
                    SyncIdentifier = EF.Property<string>(e, SyncIdentifierProperty),
                })
                .ToListAsync(token), ct);
            heldSyncKeys.UnionWith(rows.Select(r => (r.DataSource, r.SyncIdentifier)));
        }

        for (var i = 0; i < candidates.Count; i++)
        {
            var (legacyId, syncKey) = keys[i];

            if (legacyId != null && heldLegacyIds.Contains(legacyId))
            {
                clashes[i] = RecreationBlockedException.LegacyIdIdentity(legacyId);
            }
            else if (syncKey is { } held
                     && FoodLogCarbs.FormsOf(held.SyncIdentifier).Any(form => heldSyncKeys.Contains((held.DataSource, form))))
            {
                clashes[i] = RecreationBlockedException.SyncKeyIdentity(held.DataSource, held.SyncIdentifier);
            }
            else
            {
                if (legacyId != null)
                    heldLegacyIds.Add(legacyId);
                if (syncKey is { } taken)
                    heldSyncKeys.Add(taken);
            }
        }

        return clashes;
    }

    /// <remarks>
    /// Read through the change tracker because <c>TempBasalEntity</c> carries the sync key without
    /// implementing <see cref="ISyncDedupable"/>.
    /// </remarks>
    private static string? KeyValue(this NocturneDbContext ctx, object entity, string property)
        => (string?)ctx.Entry(entity).Property(property).CurrentValue;

    /// <summary>Pages this tenant's soft-deleted rows, newest deletion first.</summary>
    public static Task<List<TEntity>> GetDeletedAsync<TEntity>(
        this NocturneDbContext ctx, int limit, int offset, CancellationToken ct = default)
        where TEntity : class, ITenantScoped, ISoftDeletable
        => ctx.DeletedRows<TEntity>()
            .OrderByDescending(e => e.DeletedAt).ThenByDescending(e => EF.Property<Guid>(e, IdProperty))
            .Skip(offset).Take(limit)
            .AsNoTracking()
            .ToListAsync(ct);

    /// <summary>Counts this tenant's soft-deleted rows.</summary>
    public static Task<int> CountDeletedAsync<TEntity>(
        this NocturneDbContext ctx, CancellationToken ct = default)
        where TEntity : class, ITenantScoped, ISoftDeletable
        => ctx.DeletedRows<TEntity>().CountAsync(ct);

    private static IQueryable<TEntity> DeletedRows<TEntity>(this NocturneDbContext ctx)
        where TEntity : class, ITenantScoped, ISoftDeletable
        => ctx.Set<TEntity>().IncludingDeleted()
            .Where(e => e.DeletedAt != null);
}
