using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <inheritdoc />
public sealed class TombstoneStore(INocturneDbContextFactory contexts, IAuditEntityIdKey? entityIds = null)
    : ITombstoneStore
{
    /// <summary>The audit action a permanent delete records, with no payload.</summary>
    internal const string PermanentDeleteAction = "permanent_delete";

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(
        V3Collection collection,
        bool permanent,
        Func<CancellationToken, Task<bool>> deleteLive,
        Func<CancellationToken, Task<IReadOnlyList<StoredTombstone>>> tombstones,
        CancellationToken ct)
    {
        var live = await deleteLive(ct);
        var found = await tombstones(ct);
        if (!live && found.Count == 0)
            return false;

        var storage = V3CollectionTables.Collections[collection];
        if (permanent)
            await EraseAsync(
                await WithCorrelatedAsync([.. storage.Entities, .. storage.PurgeableParts], found, ct),
                storage.ErasureLeavesBlock,
                ct);
        else if (!live)
            await TouchAsync(await WithCorrelatedAsync(storage.Entities, found, ct), ct);

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> IsErasedAsync(V3Collection collection, string id, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        string[] tables = [.. V3CollectionTables.Collections[collection].Entities.Select(e => db.Model.FindEntityType(e)!.GetTableName()!)];
        var forms = LegacyIdCase.LookupForms([id]);
        var named = db.RecreationBlocks.AsNoTracking().Where(b => tables.Contains(b.RecordTable));
        if (await named.AnyAsync(b => b.KeyKind != RecreationBlockKind.CorrelationId && forms.Contains(b.Key), ct))
            return true;

        // A uuid is served by its first 24 digits, whether it is the row's own or one an uploader chose
        if (!MongoObjectId.IsObjectId(id))
            return false;

        var hex = id.ToLowerInvariant();
        var served = $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
        return await named.AnyAsync(b => b.KeyKind != RecreationBlockKind.CorrelationId && b.Key.StartsWith(served), ct);
    }

    /// <summary>
    /// <paramref name="found"/> with every other tombstone of the tables of <paramref name="entities"/> that
    /// shares a correlation with one of them.
    /// </summary>
    /// <remarks>
    /// Reads under the caller's history clamp, never lifted: statuses once stored in one batch can share a
    /// correlation, so a row the clamp hides can be of a document the caller cannot read. The rows of one device
    /// status carry one time, so a clamp that shows one shows them all.
    /// </remarks>
    private async Task<IReadOnlyList<StoredTombstone>> WithCorrelatedAsync(
        IReadOnlyCollection<Type> entities, IReadOnlyCollection<StoredTombstone> found, CancellationToken ct)
    {
        var correlations = found.Select(t => t.CorrelationId).OfType<Guid>().Where(id => id != Guid.Empty).Distinct().ToList();
        if (correlations.Count == 0)
            return [.. found];

        await using var db = await contexts.CreateAsync(ct);
        var all = found.ToDictionary(t => (t.Table, t.Id));
        foreach (var type in entities)
        {
            var entityType = db.Model.FindEntityType(type)!;
            if (entityType.FindProperty("CorrelationId")?.GetColumnName() is not { } column)
                continue;

            var table = SqlIdentifier.Require(entityType.GetTableName()!, nameof(entities));
            var correlation = SqlIdentifier.Require(column, nameof(entities));
            var rows = await db.Database.SqlQueryRaw<TombstoneRow>(
                    $$"""
                    SELECT id AS "Id", {{correlation}} AS "CorrelationId", deleted_by_user AS "DeletedByUser"
                    FROM {{table}}
                    WHERE tenant_id = {0} AND deleted_at IS NOT NULL AND {{correlation}} = ANY({1})
                    """,
                    db.TenantId, correlations.ToArray())
                .ToListAsync(ct);
            foreach (var row in rows)
                all.TryAdd((table, row.Id), new StoredTombstone(table, row.Id, row.CorrelationId, row.DeletedByUser));
        }

        return [.. all.Values];
    }

    private sealed class TombstoneRow
    {
        public Guid Id { get; init; }

        public Guid? CorrelationId { get; init; }

        public bool DeletedByUser { get; init; }
    }

    /// <summary>
    /// Deletes <paramref name="tombstones"/> again: their history stamp moves, taken as a delete takes it
    /// (<see cref="HistoryHorizon.StampAsync"/>) and written to the column the table's history pages on,
    /// as <c>AuditedBulkDeleteExtensions</c> moves it. A user's delete also makes each tombstone the
    /// system left a user's, so a resync no longer re-creates it, and records a <c>delete</c> audit row
    /// for each, as a first delete by the user does; a system caller's leaves the flag as it was.
    /// </summary>
    private async Task TouchAsync(IReadOnlyCollection<StoredTombstone> tombstones, CancellationToken ct)
    {
        if (tombstones.Count == 0)
            return;

        await using var db = await contexts.CreateAsync(ct);
        await db.ExecuteInTransactionAsync(async token =>
        {
            var audit = db.AuditContext;
            var byUser = !audit.IsSystemMutation();
            var stamp = await HistoryHorizon.StampAsync(db, token);
            var now = db.NowAtStoredPrecision();
            foreach (var (entityType, ids) in ByTable(db.Model, tombstones))
            {
                var column = StampColumnOf(entityType);
                var table = SqlIdentifier.Require(entityType.GetTableName()!, nameof(tombstones));
                var claimed = await db.Database.SqlQueryRaw<Guid>(
                        $$"""
                        WITH claimed AS (
                            SELECT id FROM {{table}}
                            WHERE tenant_id = {1} AND deleted_at IS NOT NULL AND id = ANY({2}) AND {3} AND NOT deleted_by_user),
                        touched AS (
                            UPDATE {{table}} SET {{column}} = {0}, deleted_by_user = deleted_by_user OR {3}
                            WHERE tenant_id = {1} AND deleted_at IS NOT NULL AND id = ANY({2}))
                        SELECT id AS "Value" FROM claimed
                        """,
                        [stamp, db.TenantId, ids, byUser])
                    .ToListAsync(token);
                if (claimed.Count == 0 || !typeof(IAuditable).IsAssignableFrom(entityType.ClrType))
                    continue;

                foreach (var row in await RowsAsync(db, entityType.ClrType, claimed, token))
                {
                    var entry = db.Entry(row);
                    db.MutationAuditLog.Add(MutationAuditLogEntity.Create(
                        db.TenantId, audit, MutationAuditInterceptor.EntityName(entityType.ClrType),
                        AuditedEntityIds.Recorded(entityType.ClrType, MutationAuditInterceptor.GetEntityId(entry), entityIds),
                        "delete", MutationAuditInterceptor.BuildDeleteSnapshot(entry), now));
                    entry.State = EntityState.Detached;
                }
            }

            await db.SaveChangesAsync(token);
        }, ct);
    }

    /// <summary>The deleted rows of <paramref name="clrType"/> with <paramref name="ids"/>, tracked.</summary>
    private static Task<List<object>> RowsAsync(NocturneDbContext db, Type clrType, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        (Task<List<object>>)RowsOfMethod.MakeGenericMethod(clrType).Invoke(null, [db, ids, ct])!;

    private static readonly System.Reflection.MethodInfo RowsOfMethod =
        typeof(TombstoneStore).GetMethod(nameof(RowsOfAsync), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

    private static async Task<List<object>> RowsOfAsync<T>(NocturneDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken ct)
        where T : class =>
        [.. await db.Set<T>().IncludingDeleted().Where(e => ids.Contains(EF.Property<Guid>(e, "Id"))).ToListAsync(ct)];

    private static string StampColumnOf(IEntityType entityType)
    {
        var property = typeof(ISystemTimestamped).IsAssignableFrom(entityType.ClrType)
            ? nameof(ISystemTimestamped.SysUpdatedAt)
            : typeof(IEntityTimestamped).IsAssignableFrom(entityType.ClrType)
                ? nameof(IEntityTimestamped.UpdatedAt)
                : throw new InvalidOperationException($"{entityType.ClrType.Name} carries no history stamp.");
        return SqlIdentifier.Require(entityType.FindProperty(property)!.GetColumnName(), property);
    }

    /// <summary>
    /// Erases <paramref name="tombstones"/> in one transaction, with a block for each when
    /// <paramref name="leaveBlock"/>. A row no longer deleted is left alone.
    /// </summary>
    private async Task EraseAsync(IReadOnlyCollection<StoredTombstone> tombstones, bool leaveBlock, CancellationToken ct)
    {
        if (tombstones.Count == 0)
            return;

        await using var db = await contexts.CreateAsync(ct);
        await db.ExecuteInTransactionAsync(async token =>
        {
            var now = db.NowAtStoredPrecision();
            foreach (var (entityType, ids) in ByTable(db.Model, tombstones))
            {
                var placements = await SitePlacementSettlement.PlacementsOfAsync(db, entityType.ClrType, ids, token);
                var erased = await db.Database
                    .SqlQueryRaw<Guid>(EraseSql(entityType, leaveBlock), [ids, db.TenantId, LinkedRecordTypes.LinkedRecordTypeKeyOf(entityType.ClrType) ?? ""])
                    .ToListAsync(token);
                if (erased.Count == 0 || !typeof(IAuditable).IsAssignableFrom(entityType.ClrType))
                    continue;

                await RecordErasureAsync(
                    db, entityType.ClrType,
                    [.. erased.Select(id => AuditedEntityIds.Recorded(entityType.ClrType, id, entityIds))], now, token);
                if (placements.Length > 0)
                    await RecordErasureAsync(
                        db, typeof(SitePlacementEntity),
                        [.. placements.Except(await SitePlacementSettlement.PlacementsOfAsync(db, entityType.ClrType, ids, token))],
                        now, token);
            }

            await db.SaveChangesAsync(token);
        }, ct);
    }

    /// <summary>
    /// Clears the values the audit rows of erased records hold and, unless the system erased them, adds a
    /// <see cref="PermanentDeleteAction"/> row for each, which the caller saves in the erasure's transaction.
    /// </summary>
    /// <param name="db">The context the erasure runs in.</param>
    /// <param name="clrType">The entity type erased.</param>
    /// <param name="recordedIds">The erased records, by the ids the audit log holds (<see cref="AuditedEntityIds.Recorded"/>).</param>
    /// <param name="now">When they were erased.</param>
    /// <param name="ct">The cancellation token.</param>
    internal static async Task RecordErasureAsync(
        NocturneDbContext db, Type clrType, Guid[] recordedIds, DateTime now, CancellationToken ct)
    {
        var name = MutationAuditInterceptor.EntityName(clrType);
        await db.MutationAuditLog
            .Where(a => a.EntityType == name && a.EntityId != null && recordedIds.Contains(a.EntityId.Value))
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ChangesJson, (string?)null), ct);

        var audit = db.AuditContext;
        if (!audit.IsSystemMutation())
            db.MutationAuditLog.AddRange(recordedIds.Select(id =>
                MutationAuditLogEntity.Create(db.TenantId, audit, name, id, PermanentDeleteAction, null, now)));
    }

    /// <summary>
    /// Hard-deletes the deleted rows of <paramref name="entityType"/> whose ids are bound as <c>{0}</c>,
    /// in the tenant bound as <c>{1}</c>, with their duplicate links (record type bound as <c>{2}</c>)
    /// and, when <paramref name="leaveBlock"/>, a block for each of their identities, all in one
    /// statement. Answers the ids it deleted.
    /// </summary>
    private static string EraseSql(IEntityType entityType, bool leaveBlock)
    {
        var table = SqlIdentifier.Require(entityType.GetTableName()!, nameof(entityType));
        var blocks = leaveBlock ? RecreationBlockStore.Source.For(entityType) : null;
        var columns = string.Join("", (blocks?.Columns ?? []).Select(c => ", " + c));
        var blocked = blocks is null ? "" : $",\nblocked AS ({blocks.InsertFrom("doomed", "{1}", userDeletesOnly: false)})";
        return $$"""
            WITH doomed AS (
                SELECT ctid, id, deleted_at, deleted_by_user{{columns}} FROM {{table}}
                WHERE tenant_id = {1} AND deleted_at IS NOT NULL AND id = ANY({0})){{blocked}},
            unlinked AS (
                DELETE FROM linked_records
                WHERE tenant_id = {1} AND record_type = {2}
                  AND record_id IN (SELECT id FROM doomed))
            DELETE FROM {{table}}
            WHERE tenant_id = {1} AND ctid IN (SELECT ctid FROM doomed)
            RETURNING id AS "Value"
            """;
    }

    private static IEnumerable<(IEntityType EntityType, Guid[] Ids)> ByTable(
        IModel model, IReadOnlyCollection<StoredTombstone> tombstones) =>
        tombstones
            .GroupBy(t => t.Table, StringComparer.Ordinal)
            .Select(group => (
                model.GetEntityTypes().Single(t => t.GetTableName() == group.Key && t.BaseType is null),
                group.Select(t => t.Id).Distinct().Order().ToArray()));
}
