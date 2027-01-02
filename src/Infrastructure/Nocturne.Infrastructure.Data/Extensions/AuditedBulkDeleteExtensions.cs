using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The outcome of an audited soft delete: how many rows were soft-deleted, the entities
/// materialized for the caller's realtime broadcast, and the duplicates promoted in their place.
/// </summary>
/// <param name="Count">
/// Rows soft-deleted by the operation that the caller's history clamp shows it. A copy the clamp hides
/// is deleted and audited too, and left out.
/// </param>
/// <param name="Entities">
/// The soft-deleted entities, detached but still holding their loaded values — empty when the match
/// set exceeded <see cref="AuditedBulkDeleteExtensions.BroadcastMaterializationCap"/>.
/// </param>
/// <param name="Promoted">
/// The ids of the live copies made their duplicate group's primary because the group's primary was
/// deleted (<see cref="DuplicateGroupPrimaries"/>). Normal reads show them from now on.
/// </param>
/// <param name="Reidentified">
/// The ids of the live primaries that kept their place in a group the delete moved the served identity
/// of (<see cref="GroupRepoint.Reidentified"/>).
/// </param>
/// <param name="StreamPromoted">
/// The ids of the glucose readings the delete made canonical in a bucket, and stamped
/// (<see cref="GlucoseStreamFlags"/>); empty for any other type.
/// </param>
public readonly record struct AuditedSoftDeleteResult<T>(
    int Count, List<T> Entities, IReadOnlyList<Guid> Promoted, IReadOnlyList<Guid> Reidentified,
    IReadOnlyList<Guid> StreamPromoted)
{
    /// <summary>The ids of <see cref="Entities"/> that reads already hid as copies before the delete.</summary>
    public IReadOnlyList<Guid> Copies { get; init; } = [];

    /// <summary>The ids of the state spans the deleted ones had ended, for <see cref="Repositories.ReopenedSpans.AnnounceAsync"/>.</summary>
    public IReadOnlyCollection<Guid> Reopened { get; init; } = [];

    /// <summary>
    /// True when the match set was too large to materialize: <see cref="Entities"/> is empty and the
    /// caller must fall back to a coarse collection-level invalidation instead of per-record events.
    /// </summary>
    public bool Collapsed => Count > 0 && Entities.Count == 0;
}

/// <summary>
/// Extensions for executing bulk deletes that record them in <c>mutation_audit_log</c>.
/// </summary>
/// <remarks>
/// A soft delete leaves the row in place, so a per-row snapshot would be a verbatim copy of data that
/// is still readable and the dedup discriminator lives on the row itself
/// (<see cref="SoftDeleteDedupExtensions"/>) — <see cref="AuditedSoftDeleteAsync{T}"/> therefore
/// records one <c>bulk_delete</c> summary row naming the scope it was issued against. A caller that
/// needs per-record realtime events has to materialize the rows anyway, so
/// <see cref="AuditedSoftDeleteWithEntitiesAsync{T}"/> spends the snapshot it has already loaded and
/// writes a row each, collapsing to the summary only past
/// <see cref="BroadcastMaterializationCap"/>. A hard delete destroys the row, so its per-row snapshots
/// are the only surviving copy and are kept.
/// <para>
/// A system soft delete writes no per-row row (<see cref="BuildDeleteAuditEntries{T}"/>) but always the
/// one summary row, under the system actor: it is the only record of why the system removed a person's
/// data, and one row per call keeps its cost to the calls, not the rows.
/// </para>
/// <para>
/// A soft delete of a type that takes part in deduplication either moves the primary of every group
/// whose primary it deleted onto a live copy, or deletes every copy in the groups it touches
/// (<see cref="DuplicateDelete"/>), in the same transaction, so no delete path leaves the other
/// sources' copies hidden behind a deleted primary.
/// </para>
/// </remarks>
public static class AuditedBulkDeleteExtensions
{
    /// <summary>
    /// Rows an audited hard delete snapshots per page. Sized so one page's JSON snapshots are a bounded
    /// working set while the statement count stays proportional to rows/1000 rather than to rows.
    /// </summary>
    private const int HardDeletePageSize = 1000;

    /// <inheritdoc cref="BulkDeleteLimits.NamedRows"/>
    public const int BroadcastMaterializationCap = BulkDeleteLimits.NamedRows;

    /// <summary>What a <c>bulk_delete</c> or <c>allow_reimport</c> summary row records in place of per-row snapshots.</summary>
    private readonly record struct BulkSummary(int Count, string Scope);

    /// <summary>
    /// Executes a bulk hard delete, snapshotting every removed row into <c>mutation_audit_log</c>.
    /// </summary>
    /// <remarks>
    /// Runs a page at a time: each page's snapshots and its delete share a transaction, but the
    /// operation as a whole is NOT atomic — a failure part-way leaves earlier pages deleted (and
    /// audited). Re-running the same call resumes, because the deleted rows no longer match.
    /// Unattributed/system deletes skip the snapshots entirely and issue a single delete statement.
    /// A page is not planned for its ids (<see cref="ArrayFilterPlans"/>): its delete searches the primary key in a
    /// generic plan too, on tables without statistics as well, so the setting would only cost the planning.
    /// </remarks>
    public static async Task<int> AuditedExecuteDeleteAsync<T>(
        this NocturneDbContext context,
        IQueryable<T> query,
        IAuditContext? auditContext,
        CancellationToken ct = default) where T : class, IAuditable
    {
        if (auditContext.IsSystemMutation())
            return await query.ExecuteDeleteAsync(ct);

        var total = 0;
        int page;

        do
        {
            (page, _) = await context.ExecuteInTransactionAsync(async token =>
            {
                var records = await query.Take(HardDeletePageSize).ToListAsync(token);
                if (records.Count == 0)
                    return (Count: 0, FirstId: Guid.Empty);

                var auditEntries = BuildDeleteAuditEntries(context, records, auditContext);
                var ids = records.Select(IdOf).ToList();

                // Detach the loaded entities so they don't interfere with the bulk delete
                foreach (var record in records)
                    context.Entry(record).State = EntityState.Detached;

                context.Set<MutationAuditLogEntity>().AddRange(auditEntries);
                await context.SaveChangesAsync(token);

                var deleted = await context.Set<T>().IncludingDeleted()
                    .Where(e => ids.Contains(EF.Property<Guid>(e, "Id")))
                    .ExecuteDeleteAsync(token);
                return (Count: deleted, FirstId: ids[0]);
            },
            async (attempt, token) => attempt.Count > 0
                && !await context.Set<T>().IncludingDeleted()
                    .AnyAsync(e => EF.Property<Guid>(e, "Id") == attempt.FirstId, token),
            ct: ct);

            total += page;
        }
        while (page == HardDeletePageSize);

        return total;
    }

    /// <summary>
    /// The deletes that together soft-delete <paramref name="query"/> with <paramref name="duplicates"/> and take
    /// none of the rows <paramref name="kept"/>, neither as a row the query matches nor as a copy of one. A
    /// matched row in a duplicate group with a live kept row goes alone, and a live copy leads the group. A link
    /// outlives its row's delete, so a deleted kept row spares no copy.
    /// </summary>
    /// <remarks>
    /// Every delete that makes room for, or follows, what an upload batch stored goes through here. Call it in the
    /// transaction the deletes run in.
    /// </remarks>
    public static async Task<IReadOnlyList<(IQueryable<T> Rows, DuplicateDelete Duplicates)>> SparingAsync<T>(
        this NocturneDbContext context, IQueryable<T> query, IReadOnlyCollection<Guid> kept, DuplicateDelete duplicates,
        CancellationToken ct) where T : class, ISoftDeletable
    {
        if (kept.Count == 0)
            return [(query, duplicates)];

        var keptIds = kept.ToHashSet();
        var ids = await query.Where(e => e.DeletedAt == null)
            .Select(e => EF.Property<Guid>(e, "Id")).ToArrayAsync(ct);
        Guid[] beside = [];
        if (duplicates == DuplicateDelete.EveryCopy && DuplicateGroupPrimaries.RecordTypeOf<T>() is { } recordType)
        {
            await context.PlanForEachArrayAsync(ids.Length, ct);
            var links = await DuplicateGroupPrimaries.GroupLinksAsync(context, recordType, ids, ct);
            var live = await DuplicateGroupPrimaries.LiveIdsAsync(
                context, recordType, [.. links.Select(l => l.RecordId).Where(keptIds.Contains).Distinct()], ct);
            var shared = links.Where(l => live.Contains(l.RecordId)).Select(l => l.CanonicalId).ToHashSet();
            beside = [.. links.Where(l => shared.Contains(l.CanonicalId)).Select(l => l.RecordId)
                .Intersect(ids).Where(id => !keptIds.Contains(id))];
        }

        Guid[] apart = [.. ids.Where(keptIds.Contains), .. beside];
        if (apart.Length == 0)
            return [(query, duplicates)];

        var rest = (query.Where(e => !apart.Contains(EF.Property<Guid>(e, "Id"))), duplicates);
        return beside.Length == 0
            ? [rest]
            : [(query.Where(e => beside.Contains(EF.Property<Guid>(e, "Id"))), DuplicateDelete.PromoteSurvivor), rest];
    }

    /// <summary>
    /// Executes a bulk soft delete, recording it as one <c>bulk_delete</c> summary row for
    /// <paramref name="scope"/>. No rows are materialized.
    /// </summary>
    /// <param name="context">The tenant-scoped context the audit row is written on.</param>
    /// <param name="query">The rows to soft-delete.</param>
    /// <param name="auditContext">Actor/request metadata; system or null writes the summary row under the system actor.</param>
    /// <param name="scope">
    /// The key the delete was issued against (e.g. <c>data_source=dexcom-connector</c>), or for a system
    /// delete the reason, recorded on the summary row: without it the row cannot say which records it
    /// covered or why.
    /// </param>
    /// <param name="duplicates">What happens to the other copies in the deleted rows' duplicate groups.</param>
    /// <param name="reopened">
    /// Receives the ids of the state spans the deleted ones had ended, which the delete opens or ends anew, for
    /// <see cref="Repositories.ReopenedSpans.AnnounceAsync"/>. An attempt that was rolled back can leave some in it.
    /// </param>
    /// <param name="holds">
    /// Whether a system actor's delete blocks re-creation as a person's does, for rows that a later upload must not
    /// store again. The summary row still names the system actor.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>
    /// The number of records soft-deleted that the caller's history clamp shows it. The summary row
    /// counts every record deleted.
    /// </returns>
    public static async Task<int> AuditedSoftDeleteAsync<T>(
        this NocturneDbContext context,
        IQueryable<T> query,
        IAuditContext? auditContext,
        string scope,
        DuplicateDelete duplicates = DuplicateDelete.PromoteSurvivor,
        ISet<Guid>? reopened = null,
        bool holds = false,
        CancellationToken ct = default) where T : class, ISoftDeletable =>
        (await context.SoftDeleteWithSummaryAsync(query, auditContext, scope, duplicates, reopened, holds, ct)).Count;

    /// <summary>
    /// As <see cref="AuditedSoftDeleteAsync{T}"/>, but returns the id of every soft-deleted record its count holds, however
    /// many there are, for a caller that reads a few of them. The type has to be one that is linked into duplicate groups.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> AuditedSoftDeleteListingIdsAsync<T>(
        this NocturneDbContext context,
        IQueryable<T> query,
        IAuditContext? auditContext,
        string scope,
        CancellationToken ct = default) where T : class, ISoftDeletable, IDuplicateFlagged =>
        (await context.SoftDeleteWithSummaryAsync(
            query, auditContext, scope, DuplicateDelete.PromoteSurvivor, reopened: null, holds: false, ct)).Entities;

    /// <summary>
    /// As <see cref="AuditedSoftDeleteAsync{T}"/>, recorded as the same one summary row, but returns the ids of the
    /// soft-deleted records the caller's history clamp shows it; none over <see cref="BroadcastMaterializationCap"/>,
    /// as <see cref="AuditedSoftDeleteWithIdsAsync{T}"/>.
    /// </summary>
    public static Task<AuditedSoftDeleteResult<Guid>> AuditedSoftDeleteNamingRowsAsync<T>(
        this NocturneDbContext context,
        IQueryable<T> query,
        IAuditContext? auditContext,
        string scope,
        CancellationToken ct = default) where T : class, ISoftDeletable, ISystemTimestamped =>
        context.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                List<Guid> copies = typeof(IDuplicateFlagged).IsAssignableFrom(typeof(T))
                    ? await query.Where(e => e.DeletedAt == null && EF.Property<bool>(e, nameof(IDuplicateFlagged.IsDuplicate)))
                        .Select(e => EF.Property<Guid>(e, "Id")).ToListAsync(token)
                    : [];
                var reopened = new HashSet<Guid>();
                var result = await context.SoftDeleteWithSummaryAsync(
                    query, auditContext, scope, DuplicateDelete.PromoteSurvivor, reopened, holds: false, token);
                return result.Entities.Count > BroadcastMaterializationCap
                    ? new AuditedSoftDeleteResult<Guid>(result.Count, [], [], [], []) { Reopened = reopened }
                    : result with { Copies = [.. copies.Intersect(result.Entities)], Reopened = reopened };
            },
            standsWithoutCheck: _ => false,
            ct: ct);

    /// <remarks>
    /// Names every deleted row the caller's history clamp shows it, of a type whose rows are stamped or linked; any other
    /// is deleted unread.
    /// </remarks>
    internal static async Task<AuditedSoftDeleteResult<Guid>> SoftDeleteWithSummaryAsync<T>(
        this NocturneDbContext context,
        IQueryable<T> query,
        IAuditContext? auditContext,
        string scope,
        DuplicateDelete duplicates,
        ISet<Guid>? reopened,
        bool holds,
        CancellationToken ct) where T : class, ISoftDeletable
    {
        return await context.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                var deletedAt = await HistoryHorizon.StampAsync(context, token);
                var (rows, hidden) = await ScopeAsync(context, query, duplicates, token);
                var deleted = await SoftDeleteRowsAsync(context, rows, hidden, auditContext, deletedAt, duplicates, reopened, holds, token);
                await WriteBulkDeleteSummaryAsync<T>(context, deleted.Count + deleted.Hidden, scope, auditContext, token);
                return new AuditedSoftDeleteResult<Guid>(
                    deleted.Count, deleted.Ids, deleted.Repoint.Promoted, deleted.Repoint.Reidentified, deleted.StreamPromoted);
            },
            standsWithoutCheck: _ => false,
            ct: ct);
    }

    /// <summary>
    /// As <see cref="AuditedSoftDeleteAsync{T}"/>, but returns the ids of the soft-deleted records so the
    /// caller can broadcast per-record delete events.
    /// </summary>
    public static async Task<AuditedSoftDeleteResult<Guid>> AuditedSoftDeleteWithIdsAsync<T>(
        this NocturneDbContext context,
        IQueryable<T> query,
        IAuditContext? auditContext,
        string scope,
        DuplicateDelete duplicates = DuplicateDelete.PromoteSurvivor,
        CancellationToken ct = default) where T : class, IAuditable, ISoftDeletable
    {
        var result = await context.AuditedSoftDeleteWithEntitiesAsync(query, auditContext, scope, duplicates, ct);
        return new AuditedSoftDeleteResult<Guid>(
            result.Count, result.Entities.Select(IdOf).ToList(), result.Promoted, result.Reidentified,
            result.StreamPromoted)
        {
            Copies = result.Copies,
            Reopened = result.Reopened,
        };
    }

    /// <summary>
    /// As <see cref="AuditedSoftDeleteAsync{T}"/>, but returns the soft-deleted entities so the caller can
    /// project them (e.g. to the legacy <c>Entry</c> shape) and broadcast per-record delete events.
    /// </summary>
    /// <remarks>
    /// Materializes at most <see cref="BroadcastMaterializationCap"/> entities. Under the cap the
    /// entities are loaded anyway, so for a person each gets its own <c>delete</c> audit row, as does each
    /// copy the caller's history clamp hides (<see cref="HiddenDeleteAuditEntriesAsync{T}"/>); over it
    /// nothing is returned. Over the cap, and for a system delete under it, the operation records a single
    /// <c>bulk_delete</c> summary row for <paramref name="scope"/>, as <see cref="AuditedSoftDeleteAsync{T}"/> does.
    /// </remarks>
    public static async Task<AuditedSoftDeleteResult<T>> AuditedSoftDeleteWithEntitiesAsync<T>(
        this NocturneDbContext context,
        IQueryable<T> query,
        IAuditContext? auditContext,
        string scope,
        DuplicateDelete duplicates = DuplicateDelete.PromoteSurvivor,
        CancellationToken ct = default) where T : class, IAuditable, ISoftDeletable
    {
        return await context.ExecuteInTransactionJudgedByCommitAsync(async token =>
        {
            var deletedAt = await HistoryHorizon.StampAsync(context, token);
            var (rows, hidden) = await ScopeAsync(context, query, duplicates, token);
            // One row past the cap is all it takes to know the match set exceeds it.
            var records = await rows.Take(BroadcastMaterializationCap + 1).ToListAsync(token);
            var collapsed = records.Count > BroadcastMaterializationCap;

            List<MutationAuditLogEntity> auditEntries = collapsed
                ? []
                : [
                    .. BuildDeleteAuditEntries(context, records, auditContext),
                    .. await HiddenDeleteAuditEntriesAsync<T>(context, hidden, auditContext, token),
                ];

            // Detach the loaded entities so they don't interfere with the bulk update
            foreach (var record in records)
                context.Entry(record).State = EntityState.Detached;

            if (collapsed)
                records.Clear();

            if (auditEntries.Count > 0)
            {
                context.Set<MutationAuditLogEntity>().AddRange(auditEntries);
                await context.SaveChangesAsync(token);
            }

            var reopened = new HashSet<Guid>();
            var deleted = await SoftDeleteRowsAsync(context, rows, hidden, auditContext, deletedAt, duplicates, reopened, holds: false, token);

            if (collapsed || auditContext.IsSystemMutation())
                await WriteBulkDeleteSummaryAsync<T>(context, deleted.Count + deleted.Hidden, scope, auditContext, token);

            return new AuditedSoftDeleteResult<T>(
                deleted.Count, records, deleted.Repoint.Promoted, deleted.Repoint.Reidentified, deleted.StreamPromoted)
            {
                Copies = [.. records.Where(r => r is IDuplicateFlagged { IsDuplicate: true }).Select(IdOf)],
                Reopened = reopened,
            };
        },
        standsWithoutCheck: _ => false,
        ct: ct);
    }

    /// <summary>
    /// Stamps <c>DeletedAt</c> and the dedup attribution flag: a user-initiated delete blocks resync
    /// re-creation, a system sweep leaves the row re-creatable (<see cref="SoftDeleteDedupExtensions"/>).
    /// Runs whether or not an audit row is written. Then, under
    /// <see cref="DuplicateDelete.PromoteSurvivor"/>, repoints the duplicate groups whose primary it
    /// deleted, stamping each promoted copy after the deletes; their links are locked before the rows
    /// are written (<see cref="DuplicateGroupPrimaries.LockGroupsOfAsync"/>), except for a glucose delete
    /// that recomputes inline, whose lock order <see cref="GlucoseStreamFlags"/> states.
    /// </summary>
    /// <remarks>
    /// A delete is a write a v3 history client has to be told of, so it moves the row's update stamp
    /// as a tracked save would (<c>SysUpdatedAt</c> on an <see cref="ISystemTimestamped"/> row,
    /// <c>UpdatedAt</c> on an <see cref="IEntityTimestamped"/> one), and like one it spreads the rows
    /// over successive milliseconds,
    /// <see cref="NocturneDbContext.SystemTimestampGroupSize"/> to each (see <see cref="HistoryPage"/>).
    /// <paramref name="hidden"/> are copies the caller's history clamp hides, written by id with the
    /// clamp lifted (<see cref="HistoryClampLiftExtensions"/>) and counted apart in <c>Hidden</c>: the
    /// count a caller is given is what its clamp shows it, and the audit records every row written.
    /// </remarks>
    private static async Task<(int Count, int Hidden, List<Guid> Ids, GroupRepoint Repoint, IReadOnlyList<Guid> StreamPromoted)> SoftDeleteRowsAsync<T>(
        NocturneDbContext context,
        IQueryable<T> query,
        IReadOnlyList<Guid> hidden,
        IAuditContext? auditContext,
        DateTime deletedAt,
        DuplicateDelete duplicates,
        ISet<Guid>? reopened,
        bool holds,
        CancellationToken ct) where T : class, ISoftDeletable
    {
        var isUserDelete = holds || !auditContext.IsSystemMutation();
        var stampColumn = typeof(ISystemTimestamped).IsAssignableFrom(typeof(T))
            ? nameof(ISystemTimestamped.SysUpdatedAt)
            : typeof(IEntityTimestamped).IsAssignableFrom(typeof(T))
                ? nameof(IEntityTimestamped.UpdatedAt)
                : null;
        var recordType = DuplicateGroupPrimaries.RecordTypeOf<T>();

        if (stampColumn is null && recordType is null)
        {
            var updated = await query.ExecuteUpdateAsync(
                s => s
                    .SetProperty(e => e.DeletedAt, deletedAt)
                    .SetProperty(e => EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty), isUserDelete), ct);
            return (updated, 0, [], GroupRepoint.None, []);
        }

        // The match set is read once and each group is then stamped by its ids alone. An update that
        // joins back to the caller's selection can be planned as tenant rows times chunk when the
        // table's statistics are stale; by ids alone, a chunk costs at most one pass over the tenant's
        // rows (when the table has no statistics) and a primary key probe per id otherwise.
        var ids = await query.Where(e => e.DeletedAt == null)
            .Select(e => EF.Property<Guid>(e, "Id")).OrderBy(id => id).ToListAsync(ct);
        await context.PlanForEachArrayAsync(ids.Count + hidden.Count, ct);
        using var wide = typeof(T) == typeof(SensorGlucoseEntity)
            ? await GlucoseStreamFlags.DeferIfWideAsync(context, ids.Count + hidden.Count, ct)
            : null;
        if (recordType is { } linked && duplicates == DuplicateDelete.PromoteSurvivor)
            await DuplicateGroupPrimaries.LockGroupsOfAsync(context, linked, ids, ct);
        if (RowsAsRead.UnderWay is { } edit)
            await edit.HoldAsync(context, typeof(T), ids, ct);
        var groupCount = NocturneDbContext.StampGroups(ids, deletedAt).Count();
        // The ids are the caller's own selection, made under whatever filters it lifted, so stamping
        // them by id keeps only the tenant's.
        var unstamped = context.Set<T>()
            .IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey, NocturneDbContext.InferredSensorSessionFilterKey])
            .Where(e => e.DeletedAt == null);
        var total = await StampAsync(unstamped, ids, 0, ct);
        var hiddenTotal = 0;
        if (hidden.Count > 0)
        {
            hiddenTotal = await context.WriteWithHistoryClampLiftedAsync(
                token => StampAsync(unstamped, hidden.Order(), groupCount, token),
                ct);
        }

        List<Guid> written = [.. ids, .. hidden];
        if (typeof(T) == typeof(StateSpanEntity))
        {
            var released = await context.ReopenSupersededAsync(written, StateSpanSupersessionExtensions.ReleaseCause.Deleted, ct);
            reopened?.UnionWith(released.Keys);
        }

        IReadOnlyCollection<Guid> replaced = recordType is not { } type ? []
            : duplicates == DuplicateDelete.PromoteSurvivor ? ids
            : type == RecordType.StateSpan ? await DuplicateGroupPrimaries.BesideLiveMatesAsync(context, type, written, ct)
            : [];
        var repoint = replaced.Count > 0
            ? await DuplicateGroupPrimaries.RepointAwayFromAsync(
                context, recordType!.Value, replaced, deletedAt.AddMilliseconds(groupCount), ct)
            : GroupRepoint.None;
        await SitePlacementSettlement.AfterRowsChangedAsync<T>(context, written, ct);
        // Stryker disable once Conditional : the true variant runs the call for another type, which finds no reading among its ids and returns none, and on PostgreSQL differs only in the walk a wide delete or restore requests, which no SQLite test sees; the false variant is killed by the glucose delete and restore tests
        var streamPromoted = typeof(T) == typeof(SensorGlucoseEntity)
            ? await GlucoseStreamFlags.AfterRowsChangedAsync(context, written, ct)
            : [];
        return (total, hiddenTotal, ids, repoint, [.. repoint.StreamPromoted.Union(streamPromoted)]);

        async Task<int> StampAsync(IQueryable<T> source, IEnumerable<Guid> toStamp, int firstGroup, CancellationToken token)
        {
            var stamped = 0;
            foreach (var (group, stamp) in NocturneDbContext.StampGroups(toStamp, deletedAt, firstGroup))
            {
                var rows = source.Where(e => group.Contains(EF.Property<Guid>(e, "Id")));
                stamped += stampColumn switch
                {
                    nameof(ISystemTimestamped.SysUpdatedAt) => await rows.ExecuteUpdateAsync(
                        s => s
                            .SetProperty(e => e.DeletedAt, deletedAt)
                            .SetProperty(e => EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty), isUserDelete)
                            .SetProperty(e => EF.Property<DateTime>(e, nameof(ISystemTimestamped.SysUpdatedAt)), stamp),
                        token),
                    nameof(IEntityTimestamped.UpdatedAt) => await rows.ExecuteUpdateAsync(
                        s => s
                            .SetProperty(e => e.DeletedAt, deletedAt)
                            .SetProperty(e => EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty), isUserDelete)
                            .SetProperty(e => EF.Property<DateTime>(e, nameof(IEntityTimestamped.UpdatedAt)), stamp),
                        token),
                    _ => await rows.ExecuteUpdateAsync(
                        s => s
                            .SetProperty(e => e.DeletedAt, deletedAt)
                            .SetProperty(e => EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty), isUserDelete),
                        token),
                };
            }

            return stamped;
        }
    }

    /// <summary>
    /// The rows a delete covers: <paramref name="query"/>, and under
    /// <see cref="DuplicateDelete.EveryCopy"/> every other copy in the duplicate groups it matches,
    /// with the copies the caller's history clamp hides apart
    /// (<see cref="DuplicateGroupPrimaries.WithGroupMatesAsync{T}"/>).
    /// </summary>
    private static async Task<(IQueryable<T> Rows, IReadOnlyList<Guid> Hidden)> ScopeAsync<T>(
        NocturneDbContext context, IQueryable<T> query, DuplicateDelete duplicates, CancellationToken ct)
        where T : class, ISoftDeletable =>
        duplicates == DuplicateDelete.EveryCopy
            ? await DuplicateGroupPrimaries.WithGroupMatesAsync(context, query, ct)
            : (query, []);

    /// <summary>
    /// The <c>delete</c> audit rows of <paramref name="hidden"/>, the copies the caller's history clamp
    /// hides, snapshotted as the rows it can see are: a delete is recorded whatever its caller could
    /// read. The rows are read with the clamp lifted
    /// (<see cref="DuplicateGroupPrimaries.HiddenRowsAsync{TEntity}"/>) and reach only the audit log.
    /// </summary>
    private static async Task<List<MutationAuditLogEntity>> HiddenDeleteAuditEntriesAsync<T>(
        NocturneDbContext context, IReadOnlyList<Guid> hidden, IAuditContext? auditContext, CancellationToken ct)
        where T : class, IAuditable
    {
        if (hidden.Count == 0 || auditContext.IsSystemMutation())
            return [];

        var rows = await DuplicateGroupPrimaries.HiddenRowsAsync(context, context.Set<T>(), hidden, [], ct);
        var entries = BuildDeleteAuditEntries(context, rows, auditContext);
        foreach (var row in rows)
            context.Entry(row).State = EntityState.Detached;
        return entries;
    }

    /// <summary>
    /// Clears <c>deleted_by_user</c> on the user tombstones among <paramref name="query"/>, so a resync
    /// re-creates their records (<see cref="SoftDeleteDedupExtensions.WhereBlocksRecreation{TEntity}"/>),
    /// also from the documents write-back sent of them, which are forgotten
    /// (<see cref="Core.Contracts.V4.Repositories.WriteBackSendable.Swept"/>), and records one <c>allow_reimport</c> summary row for <paramref name="scope"/>. The rows stay
    /// deleted, and a patient record still counts as a person's delete for the retention purge
    /// (<see cref="PatientRecordRetention"/>).
    /// </summary>
    /// <returns>The number of tombstones released.</returns>
    public static async Task<int> AuditedAllowReimportAsync<T>(
        this NocturneDbContext context,
        IQueryable<T> query,
        IAuditContext? auditContext,
        string scope,
        CancellationToken ct = default) where T : class, ITenantScoped, ISoftDeletable
        => await context.ExecuteInTransactionAsync(async token =>
        {
            var released = await query.UserTombstones().ExecuteUpdateAsync(
                s =>
                {
                    s.SetProperty(e => EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty), false);
                    if (PatientRecordRetention.Covers(typeof(T)))
                        s.SetProperty(e => EF.Property<DateTime?>(e, NocturneDbContext.ReleasedDeleteAtProperty), e => e.DeletedAt);
                    if (typeof(IWriteBackFingerprinted).IsAssignableFrom(typeof(T)))
                        s.SetProperty(e => EF.Property<string?>(e, nameof(IWriteBackFingerprinted.WriteBackSentFingerprint)), (string?)null);
                }, token);
            await WriteBulkSummaryAsync<T>(context, "allow_reimport", released, scope, auditContext, token);
            return released;
        }, ct: ct);

    /// <summary>
    /// Makes the rows of <paramref name="query"/> that a connector, a sync or a job deleted a person's delete for
    /// the retention purge (<see cref="PatientRecordRetention"/>), for a person who deletes everything of their
    /// source. They get the mark of a released delete and not <c>deleted_by_user</c>, so they still block no
    /// re-import. Nothing is claimed for a system actor, or in a table <see cref="PatientRecordRetention"/> does
    /// not cover.
    /// </summary>
    /// <returns>The number of rows claimed.</returns>
    public static async Task<int> ClaimHiddenDeletesAsync<T>(
        this NocturneDbContext context,
        IQueryable<T> query,
        IAuditContext? auditContext,
        string scope,
        CancellationToken ct = default) where T : class, ITenantScoped, ISoftDeletable
    {
        if (!PatientRecordRetention.Covers(typeof(T)) || auditContext.IsSystemMutation())
            return 0;

        return await context.ExecuteInTransactionAsync(async token =>
        {
            var claimed = await query.IncludingDeleted().AsNoTracking()
                .Where(e => e.DeletedAt != null
                    && !EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty)
                    && (EF.Property<DateTime?>(e, NocturneDbContext.ReleasedDeleteAtProperty) == null
                        || EF.Property<DateTime?>(e, NocturneDbContext.ReleasedDeleteAtProperty) != e.DeletedAt))
                .ExecuteUpdateAsync(
                    s => s.SetProperty(e => EF.Property<DateTime?>(e, NocturneDbContext.ReleasedDeleteAtProperty), e => e.DeletedAt),
                    token);
            await context.RecordBulkDeleteSummaryAsync<T>(claimed, scope, auditContext, token);
            return claimed;
        }, ct: ct);
    }

    /// <summary>
    /// Records the <c>bulk_delete</c> summary row of a removal a person asked for whose rows were deleted
    /// system-attributed, so the deletes do not block a later import from writing the rows again: the row
    /// names <paramref name="count"/> rows of <typeparamref name="T"/>, <paramref name="scope"/> and the
    /// actor of <paramref name="auditContext"/>. Nothing is recorded for a system actor or no rows.
    /// </summary>
    public static Task RecordBulkDeleteSummaryAsync<T>(
        this NocturneDbContext context,
        int count,
        string scope,
        IAuditContext? auditContext,
        CancellationToken ct = default) where T : class
        => WriteBulkSummaryAsync<T>(context, "bulk_delete", count, scope, auditContext, ct);

    /// <summary>The <c>bulk_delete</c> summary row of a soft delete, written for a system actor too.</summary>
    private static Task WriteBulkDeleteSummaryAsync<T>(
        NocturneDbContext context,
        int count,
        string scope,
        IAuditContext? auditContext,
        CancellationToken ct)
        => AppendSummaryAsync<T>(context, "bulk_delete", count, scope, auditContext, ct);

    /// <summary>The audit action of <see cref="RecordSourceChangeAsync{T}"/>.</summary>
    internal const string SourceChangeAction = "source_change";

    /// <summary>
    /// Records that <paramref name="source"/> changed <paramref name="count"/> stored records of its own in place,
    /// because it now reports them with other values. It is written for a system actor too, whose changes leave
    /// no row per record. Nothing is recorded for no rows.
    /// </summary>
    internal static Task RecordSourceChangeAsync<T>(
        this NocturneDbContext context, int count, string source, IAuditContext? auditContext, CancellationToken ct)
        => AppendSummaryAsync<T>(context, SourceChangeAction, count, $"data_source={source}", auditContext, ct);

    private static Task WriteBulkSummaryAsync<T>(
        NocturneDbContext context,
        string action,
        int count,
        string scope,
        IAuditContext? auditContext,
        CancellationToken ct)
        => auditContext.IsSystemMutation()
            ? Task.CompletedTask
            : AppendSummaryAsync<T>(context, action, count, scope, auditContext, ct);

    /// <summary>
    /// Appends the one summary row a bulk operation records: the entity type, how many rows it
    /// covered, the scope it was issued against, and the actor. <c>EntityId</c> is null — the row
    /// describes a set, not a record. A system actor's row always says so
    /// (<see cref="SystemAuditContext.SystemAuthType"/>), which <see cref="IDeletionAttribution"/> reads.
    /// </summary>
    private static async Task AppendSummaryAsync<T>(
        NocturneDbContext context,
        string action,
        int count,
        string scope,
        IAuditContext? auditContext,
        CancellationToken ct)
    {
        if (count == 0)
            return;

        var summary = MutationAuditLogEntity.Create(
            context.TenantId,
            auditContext,
            MutationAuditInterceptor.EntityName(typeof(T)),
            null,
            action,
            JsonSerializer.Serialize(new BulkSummary(count, scope), MutationAuditInterceptor.JsonOptions),
            context.NowAtStoredPrecision());
        if (auditContext.IsSystemMutation())
            summary.AuthType = SystemAuditContext.SystemAuthType;

        context.Set<MutationAuditLogEntity>().Add(summary);
        await context.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Builds one "delete" audit row per affected record, snapshotting its stored values as
    /// <see cref="MutationAuditInterceptor.BuildDeleteSnapshot"/> records them.
    /// Returns an empty list for system/unattributed mutations: these helpers write audit rows
    /// themselves rather than through <c>MutationAuditInterceptor</c>, so they have to apply the
    /// same skip — a connector's reconcile sweep is high-volume and has no human actor, and
    /// recording it added ~77k actorless rows a week to <c>mutation_audit_log</c> in production.
    /// </summary>
    private static List<MutationAuditLogEntity> BuildDeleteAuditEntries<T>(
        NocturneDbContext context,
        List<T> affectedRecords,
        IAuditContext? auditContext) where T : class, IAuditable
    {
        if (AuditedEntityIds.IsHashed(typeof(T)))
            throw new InvalidOperationException(
                $"{typeof(T).Name} audit rows record a keyed hash of the id, which the bulk delete helpers do not write.");

        if (auditContext.IsSystemMutation())
            return [];

        var now = context.NowAtStoredPrecision();
        var entityTypeName = MutationAuditInterceptor.EntityName(typeof(T));

        return affectedRecords.Select(record =>
        {
            var entry = context.Entry(record);
            return MutationAuditLogEntity.Create(
                context.TenantId,
                auditContext,
                entityTypeName,
                MutationAuditInterceptor.GetEntityId(entry),
                "delete",
                MutationAuditInterceptor.BuildDeleteSnapshot(entry),
                now);
        }).ToList();
    }

    private static readonly ConcurrentDictionary<Type, PropertyInfo> IdProperties = new();

    private static Guid IdOf<T>(T entity) where T : class
        => (Guid)IdProperties.GetOrAdd(typeof(T), t => t.GetProperty("Id")!).GetValue(entity)!;
}
