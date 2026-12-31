using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// What a soft delete does to the other copies in the duplicate groups of the rows it deletes.
/// </summary>
public enum DuplicateDelete
{
    /// <summary>
    /// A source going away (a connector or data source removed, a source's time range swept), or a
    /// person deleting their entry of a device change another record also describes: the other records
    /// still stand for it, so a group whose primary went is repointed onto a live copy
    /// (<see cref="DuplicateGroupPrimaries.RepointAwayFromAsync"/>).
    /// </summary>
    PromoteSurvivor,

    /// <summary>
    /// A user deleting one record: every copy goes with it, so a bolus reported by both the pump
    /// and the AID app stops counting in IOB/COB.
    /// </summary>
    EveryCopy,
}

/// <summary>
/// Keeps a duplicate group readable once its primary is soft-deleted. Reads show a group through
/// its primary (<see cref="ReadVisibilityFilter.ExcludeDuplicates{TEntity}"/>), so a deleted
/// primary hides every other source's copy with it; and the promoted copy's own row did not
/// change, so a v3 history client would never be sent it. Every primary move, here or in
/// <see cref="DuplicateLinker"/> and <see cref="DuplicateReconciler"/>, is written by <see cref="SetPrimariesAsync"/>.
/// </summary>
/// <remarks>
/// The repoint writes by statement and tracks nothing, so the context may be the caller's scope
/// context with changes of its own pending.
/// </remarks>
internal static class DuplicateGroupPrimaries
{
    /// <summary>The record type rows of <typeparamref name="TEntity"/> are linked under, or null.</summary>
    public static RecordType? RecordTypeOf<TEntity>() => RecordTypeOf(typeof(TEntity));

    /// <inheritdoc cref="RecordTypeOf{TEntity}"/>
    public static RecordType? RecordTypeOf(Type entityType) => V4RecordTables.RecordTypeOf(entityType);

    /// <summary>
    /// Moves the primary of every group one of <paramref name="deletedIds"/> is the primary of onto
    /// the group's survivor, and stamps each promoted live copy's <c>SysUpdatedAt</c> from
    /// <paramref name="touchAt"/>, <see cref="NocturneDbContext.SystemTimestampGroupSize"/> rows to a
    /// millisecond. A group the deleted rows were only a duplicate in keeps its primary, which is stamped
    /// too when the delete moved the identity the group is served under (<see cref="ReidentifiedAsync"/>).
    /// </summary>
    public static async Task<GroupRepoint> RepointAwayFromAsync(
        NocturneDbContext ctx,
        RecordType recordType,
        IReadOnlyCollection<Guid> deletedIds,
        DateTime touchAt,
        CancellationToken ct)
    {
        if (deletedIds.Count == 0)
            return GroupRepoint.None;

        var key = RecordTypeKeys.Key(recordType);
        var ids = deletedIds.ToArray();
        var canonicals = await ctx.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && lr.IsPrimary && ids.Contains(lr.RecordId))
            .Select(lr => lr.CanonicalId)
            .Distinct()
            .ToArrayAsync(ct);

        // Stryker disable once Conditional : the false variant repicks no groups, which returns none and differs only in the locks taken on PostgreSQL, which no SQLite test sees; the true variant returns none for every delete and is killed by the repoint announce tests
        var repicked = canonicals.Length == 0 ? Repicked.None : await RepickWithStreamsAsync(ctx, recordType, canonicals, ct);
        return await StampAsync(
            ctx, recordType, repicked,
            await ReidentifiedAsync(ctx, recordType, ids, deleted: true, repicked.Live, ct), touchAt, ct);
    }

    /// <summary>
    /// Gives every group one of <paramref name="restoredIds"/> is linked into, and whose primary is
    /// not live, a live primary, and stamps each promoted copy's <c>SysUpdatedAt</c> from
    /// <paramref name="touchAt"/>. A group whose primary is live keeps it, unless a restored record
    /// outranks it (<see cref="DuplicateMatching.RankOf(RecordType, IReadOnlyDictionary{Guid, DuplicateMatching.RecordInfo})"/>):
    /// a person's entry a delete demoted in favour of an inferred copy, or a device's own record a delete
    /// demoted in favour of a relay's copy, takes its group back. A primary that stays is stamped when the
    /// restore moved the identity its group is served under (<see cref="ReidentifiedAsync"/>).
    /// </summary>
    public static async Task<GroupRepoint> RepointRestoredGroupsAsync(
        NocturneDbContext ctx,
        RecordType recordType,
        IReadOnlyCollection<Guid> restoredIds,
        DateTime touchAt,
        CancellationToken ct)
    {
        if (restoredIds.Count == 0)
            return GroupRepoint.None;

        var key = RecordTypeKeys.Key(recordType);
        var ids = restoredIds.ToArray();
        var canonicals = await ctx.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && ids.Contains(lr.RecordId))
            .Select(lr => lr.CanonicalId)
            .Distinct()
            .ToArrayAsync(ct);
        if (canonicals.Length == 0)
            return GroupRepoint.None;

        // Before the headless test, so it and the repick read one committed state (<see cref="LockGroupsAsync"/>).
        await LockGroupsAsync(ctx, recordType, canonicals, ct);
        var primaries = await ctx.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && lr.IsPrimary && canonicals.Contains(lr.CanonicalId))
            .Select(lr => new { lr.CanonicalId, lr.RecordId })
            .ToListAsync(ct);
        var live = await LiveIdsAsync(ctx, recordType, primaries.Select(p => p.RecordId).Distinct().ToArray(), ct);
        var headed = primaries.Where(p => live.Contains(p.RecordId)).Select(p => p.CanonicalId).ToHashSet();
        Guid[] repick =
        [
            .. canonicals.Where(c => !headed.Contains(c)),
            .. await OutrankedByAsync(ctx, recordType, [.. headed], ids, ct),
        ];

        // Stryker disable once Conditional : the false variant repicks no groups, which chunks nothing and returns none; the true variant returns none for every restore and is killed by the restore repoint announce test
        var repicked = repick.Length == 0 ? Repicked.None : await RepickLockedAsync(ctx, recordType, repick, ct);
        return await StampAsync(
            ctx, recordType, repicked,
            await ReidentifiedAsync(ctx, recordType, ids, deleted: false, repicked.Live, ct), touchAt, ct);
    }

    /// <summary>
    /// Takes each of <paramref name="recordIds"/>, live rows whose values no longer match their duplicate group, out
    /// of it. Each group left behind gets a live primary. That primary is stamped whether or not it is a new one,
    /// because the group may have been served under the identity of the record that left. The caller links
    /// the records again and then derives their flags (<see cref="RepairFlagsAsync"/>), in this transaction and under
    /// the dedup write lock.
    /// </summary>
    /// <returns>The live primaries of the groups left behind.</returns>
    public static async Task<IReadOnlyList<Guid>> LeaveGroupsAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] recordIds, CancellationToken ct)
    {
        RequireTransaction(ctx);
        if (recordIds.Length == 0)
            return [];

        var key = RecordTypeKeys.Key(recordType);
        var canonicals = await ctx.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && recordIds.Contains(lr.RecordId))
            .Select(lr => lr.CanonicalId)
            .Distinct()
            .ToArrayAsync(ct);
        if (canonicals.Length == 0)
            return [];

        await LockGroupsAsync(ctx, recordType, canonicals, ct);
        await StayedCopies.KeepAsync(ctx, recordType, recordIds, ct);
        await ctx.LinkedRecords
            .Where(lr => lr.RecordType == key && recordIds.Contains(lr.RecordId))
            .ExecuteDeleteAsync(ct);
        await RepickLockedAsync(ctx, recordType, canonicals, ct);

        var primaries = await ctx.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && lr.IsPrimary && canonicals.Contains(lr.CanonicalId))
            .Select(lr => lr.RecordId)
            .ToArrayAsync(ct);
        Guid[] live = [.. await LiveIdsAsync(ctx, recordType, primaries, ct)];
        await TouchAsync(ctx, recordType, live, ctx.NowAtStoredPrecision(), ct);
        return live;
    }

    private static async Task<GroupRepoint> StampAsync(
        NocturneDbContext ctx, RecordType recordType, Repicked repicked, IReadOnlyList<Guid> reidentified,
        DateTime touchAt, CancellationToken ct)
    {
        await TouchAsync(ctx, recordType, [.. repicked.Live, .. reidentified], touchAt, ct);
        return new GroupRepoint(repicked.Live, reidentified, repicked.StreamPromoted, repicked.Demoted);
    }

    /// <summary>
    /// The live primaries of the groups <paramref name="changed"/> are linked into that kept their place
    /// (none of <paramref name="changed"/> or <paramref name="promoted"/>) but whose group is now served
    /// under another identity (<see cref="DuplicateGroupServing.IdentityOf"/>), because
    /// <paramref name="changed"/> were just deleted, or just restored when <paramref name="deleted"/> is
    /// false. A client holds such a group under its old identity and is sent nothing of a hidden copy, so
    /// the primary is stamped and sent again as a promoted copy is (<see cref="GroupRepoint.Reidentified"/>).
    /// Read with the history clamp lifted, as the repick is.
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> ReidentifiedAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] changed, bool deleted, IReadOnlyList<Guid> promoted,
        CancellationToken ct)
    {
        var table = Table(recordType);
        var changedIds = changed.ToHashSet();
        var skipped = promoted.ToHashSet();
        var seen = new HashSet<Guid>();
        var reidentified = new List<Guid>();
        foreach (var chunk in changed.Chunk(RepickChunkSize))
        {
            var groups = (await GroupLinksAsync(ctx, recordType, chunk, ct))
                .GroupBy(l => l.CanonicalId)
                .Where(g => seen.Add(g.Key))
                .Select(g => (Links: g, Primary: g.Where(l => l.IsPrimary).Select(l => (Guid?)l.RecordId).FirstOrDefault()))
                .Where(g => g.Primary is { } primary && !changedIds.Contains(primary) && !skipped.Contains(primary))
                .ToList();
            if (groups.Count == 0)
                continue;

            Guid[] members = [.. groups.SelectMany(g => g.Links.Select(l => l.RecordId)).Distinct()];
            var arrivals = await ctx.WriteWithHistoryClampLiftedAsync(token => table.ArrivalsAsync(ctx, members, token), ct);
            foreach (var (group, keptPrimary) in groups)
            {
                var primary = keptPrimary!.Value;
                if (!arrivals.TryGetValue(primary, out var held) || !held.Live)
                    continue;

                var stored = group
                    .Where(l => arrivals.ContainsKey(l.RecordId))
                    .Select(l => (Id: l.RecordId, At: arrivals[l.RecordId], l.IsPrimary, Changed: changedIds.Contains(l.RecordId)))
                    .ToList();
                var now = DuplicateGroupServing.IdentityOf(
                    stored.Where(m => m.At.Live).Select(m => (m.Id, m.At.Arrived, m.IsPrimary)));
                var before = DuplicateGroupServing.IdentityOf(
                    stored.Where(m => deleted ? m.At.Live || m.Changed : m.At.Live && !m.Changed).Select(m => (m.Id, m.At.Arrived, m.IsPrimary)));
                if (now != before)
                    reidentified.Add(primary);
            }
        }

        return reidentified;
    }

    /// <summary>
    /// The duplicate groups <paramref name="recordIds"/> are linked into that have a live primary, as v1 and v3 serve them.
    /// Read with the history clamp lifted, as <see cref="ReidentifiedAsync"/> is.
    /// </summary>
    internal static async Task<IReadOnlyList<GroupRows>> ServedGroupsAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] recordIds, CancellationToken ct)
    {
        var links = await GroupLinksAsync(ctx, recordType, recordIds, ct);
        if (links.Count == 0)
            return [];

        Guid[] members = [.. links.Select(l => l.RecordId).Distinct()];
        var arrivals = await ctx.WriteWithHistoryClampLiftedAsync(token => Table(recordType).ArrivalsAsync(ctx, members, token), ct);
        var groups = new List<GroupRows>();
        foreach (var group in links.GroupBy(l => l.CanonicalId))
        {
            var live = group.Where(l => arrivals.TryGetValue(l.RecordId, out var arrival) && arrival.Live).ToList();
            if (live.Where(l => l.IsPrimary).Select(l => (Guid?)l.RecordId).FirstOrDefault() is { } primary
                && DuplicateGroupServing.IdentityOf(live.Select(l => (l.RecordId, arrivals[l.RecordId].Arrived, l.IsPrimary))) is { } identity)
                groups.Add(new GroupRows(primary, identity, [.. live.Select(l => l.RecordId)]));
        }

        return groups;
    }

    /// <summary>The groups of <paramref name="canonicals"/> whose primary one of <paramref name="recordIds"/> outranks.</summary>
    private static async Task<IEnumerable<Guid>> OutrankedByAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] canonicals, Guid[] recordIds, CancellationToken ct)
    {
        if (canonicals.Length == 0)
            return [];

        var key = RecordTypeKeys.Key(recordType);
        var links = await ctx.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && canonicals.Contains(lr.CanonicalId)
                && (lr.IsPrimary || recordIds.Contains(lr.RecordId)))
            .ToListAsync(ct);
        var rank = DuplicateMatching.RankOf(recordType, await RankInfoAsync(ctx, recordType, [.. links.Select(l => l.RecordId).Distinct()], ct));
        return links.GroupBy(l => l.CanonicalId)
            .Where(group => group.FirstOrDefault(l => l.IsPrimary) is { } primary
                && group.Any(l => !l.IsPrimary && rank(l) < rank(primary)))
            .Select(group => group.Key);
    }

    /// <summary>
    /// Soft-deletes <paramref name="entity"/>, a tracked row of <paramref name="ctx"/>, together with
    /// every other copy in its duplicate group, in one transaction, so a failure leaves them all live.
    /// This is a user deleting one record: the dose or reading is gone whichever source reported it,
    /// so no other copy may be promoted to keep counting (<see cref="DuplicateDelete"/>).
    /// </summary>
    /// <param name="ctx">The context tracking <paramref name="entity"/>.</param>
    /// <param name="entity">The row to delete.</param>
    /// <param name="recordType">The record type its links are under; null deletes the row alone.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="stillCopy">
    /// Which of the group's records are still copies of the row, for a type whose edit can make one another record
    /// and leave it linked. The others stay, and the caller gives them a primary
    /// (<see cref="RepointAwayFromAsync"/>). Null takes every one.
    /// </param>
    /// <returns>
    /// What the saves wrote, the other copies deleted with the row that the caller's history clamp
    /// shows it, the ids of every other copy deleted, those the clamp hides included, and the glucose
    /// readings the delete made canonical (<see cref="GlucoseStreamFlags"/>).
    /// </returns>
    public static Task<(int Saved, IReadOnlyList<TEntity> Copies, IReadOnlyList<Guid> CopyIds, IReadOnlyList<Guid> StreamPromoted)> SoftDeleteAsync<TEntity>(
        NocturneDbContext ctx, TEntity entity, RecordType? recordType, CancellationToken ct,
        Expression<Func<TEntity, bool>>? stillCopy = null)
        where TEntity : class, IIdentified, ISoftDeletable =>
        ctx.ExecuteInTransactionAsync<(int, IReadOnlyList<TEntity>, IReadOnlyList<Guid>, IReadOnlyList<Guid>)>(async token =>
        {
            var deletedAt = ctx.NowAtStoredPrecision();
            entity.DeletedAt = deletedAt;
            var rows = stillCopy is null ? ctx.Set<TEntity>() : ctx.Set<TEntity>().Where(stillCopy);
            List<TEntity> copies = [];
            Guid[] copyIds = [];
            if (recordType is { } type)
            {
                copyIds = await GroupMatesAsync(ctx, type, [entity.Id], token);
                if (copyIds.Length > 0)
                    copies = await GroupCopies(rows).Where(e => copyIds.Contains(e.Id)).ToListAsync(token);
                foreach (var copy in copies)
                    copy.DeletedAt = deletedAt;
            }

            var saved = await ctx.SaveChangesAsync(token);
            var hidden = await HiddenRowsAsync(ctx, rows, copyIds, copies.Select(c => c.Id), token);
            saved += await SaveHiddenAsync(ctx, hidden, e => e.DeletedAt = deletedAt, token);
            IReadOnlyList<Guid> deletedCopyIds = [.. copies.Select(c => c.Id), .. hidden.Select(h => h.Id)];
            // Stryker disable once Conditional : the true variant runs the call for another type, which finds no reading among its ids and returns none, and on PostgreSQL differs only in the walk a wide delete or restore requests, which no SQLite test sees; the false variant is killed by the glucose delete and restore tests
            var streamPromoted = recordType == RecordType.SensorGlucose
                ? await GlucoseStreamFlags.AfterRowsChangedAsync(ctx, [entity.Id, .. deletedCopyIds], token)
                : [];
            return (saved, copies, deletedCopyIds, streamPromoted);
        }, ct: ct);

    /// <summary>
    /// The rows of <paramref name="rows"/> among <paramref name="ids"/> other than
    /// <paramref name="shown"/>, read tracked with the history clamp lifted
    /// (<see cref="HistoryClampLiftExtensions"/>): the copies in a group of a record the caller can
    /// see that its clamp hides from it. Read only for a clamped caller, as no other is missing a row.
    /// The rows go only to <see cref="SaveHiddenAsync{TEntity}"/> and to the delete audit of a bulk delete
    /// (<see cref="AuditedBulkDeleteExtensions"/>), never back to the caller.
    /// </summary>
    internal static async Task<List<TEntity>> HiddenRowsAsync<TEntity>(
        NocturneDbContext ctx, IQueryable<TEntity> rows, IReadOnlyCollection<Guid> ids, IEnumerable<Guid> shown,
        CancellationToken ct)
        where TEntity : class
    {
        var missing = ids.Except(shown).ToArray();
        if (!ctx.HistoryClamped || missing.Length == 0)
            return [];

        return await ctx.WriteWithHistoryClampLiftedAsync(
            token => GroupCopies(rows).Where(e => missing.Contains(EF.Property<Guid>(e, "Id"))).ToListAsync(token), ct);
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the rows <see cref="HiddenRowsAsync{TEntity}"/> read, saves
    /// them with the history clamp lifted, then detaches them, so nothing later reads them off the
    /// context. The caller has saved every other pending change first: the lifted save writes only these
    /// rows, by key, and the audit rows the save adds for them.
    /// </summary>
    /// <returns>What the save wrote.</returns>
    /// <exception cref="InvalidOperationException">The context has another change pending.</exception>
    internal static async Task<int> SaveHiddenAsync<TEntity>(
        NocturneDbContext ctx, IReadOnlyList<TEntity> hidden, Action<TEntity> change, CancellationToken ct)
        where TEntity : class
    {
        if (hidden.Count == 0)
            return 0;

        foreach (var row in hidden)
            change(row);
        ctx.ChangeTracker.DetectChanges();
        var rows = hidden.ToHashSet(ReferenceEqualityComparer.Instance);
        if (ctx.ChangeTracker.Entries().Any(e => e.State != EntityState.Unchanged && !rows.Contains(e.Entity)))
            throw new InvalidOperationException("A lifted save of hidden copies would write other pending changes.");
        var saved = await ctx.WriteWithHistoryClampLiftedAsync(token => ctx.SaveChangesAsync(token), ct);
        foreach (var row in hidden)
            ctx.Entry(row).State = EntityState.Detached;
        return saved;
    }

    /// <summary>
    /// <paramref name="query"/> widened to every live copy in the duplicate groups of the rows it
    /// matches, for a bulk delete made with <see cref="DuplicateDelete.EveryCopy"/>. Unchanged when
    /// <typeparamref name="T"/> takes no part in deduplication or no matched row is linked.
    /// </summary>
    /// <returns>
    /// The widened query, which the caller's history clamp still narrows, and the ids of the live
    /// copies the clamp hides from it, read with the clamp lifted (<see cref="LiveIdsAsync"/>), for the
    /// delete to write by id and give back to no one.
    /// </returns>
    /// <remarks>
    /// Runs in the delete's transaction and plans it for the rows matched, or for the group members when only
    /// they are enough to hash (<see cref="ArrayFilterPlans"/>). The delete plans the same transaction for the
    /// rows it writes.
    /// </remarks>
    public static async Task<(IQueryable<T> Rows, IReadOnlyList<Guid> Hidden)> WithGroupMatesAsync<T>(
        NocturneDbContext ctx, IQueryable<T> query, CancellationToken ct)
        where T : class, ISoftDeletable
    {
        if (RecordTypeOf<T>() is not { } recordType)
            return (query, []);

        var ids = await query.Where(e => e.DeletedAt == null)
            .Select(e => EF.Property<Guid>(e, "Id")).ToArrayAsync(ct);
        await ctx.PlanForEachArrayAsync(ids.Length, ct);
        var mates = typeof(T) == typeof(StateSpanEntity)
            ? await SameCategoryMatesAsync(ctx, ids, ct)
            : await GroupMatesAsync(ctx, recordType, ids, ct);
        if (mates.Length == 0)
            return (query, []);

        Guid[] all = [.. ids, .. mates];
        if (ids.Length < ArrayFilterPlans.HashedArrayLength)
            await ctx.PlanForEachArrayAsync(all.Length, ct);
        var rows = GroupCopies(ctx.Set<T>()).Where(e => all.Contains(EF.Property<Guid>(e, "Id")));
        if (!ctx.HistoryClamped)
            return (rows, []);

        var shown = await GroupCopies(ctx.Set<T>()).Where(e => mates.Contains(EF.Property<Guid>(e, "Id")))
            .Select(e => EF.Property<Guid>(e, "Id")).ToArrayAsync(ct);
        var hidden = await LiveIdsAsync(ctx, recordType, [.. mates.Except(shown)], ct);
        return (rows, [.. hidden]);
    }

    /// <summary>
    /// The live state spans linked beside one of <paramref name="ids"/> of their own category. Spans are linked
    /// within one category, so one an edit gave another category since is no copy.
    /// </summary>
    private static async Task<Guid[]> SameCategoryMatesAsync(NocturneDbContext ctx, Guid[] ids, CancellationToken ct)
    {
        var links = await GroupLinksAsync(ctx, RecordType.StateSpan, ids, ct);
        Guid[] members = [.. links.Select(l => l.RecordId).Distinct()];
        if (members.Length == 0)
            return [];

        await ctx.PlanForEachArrayAsync(members.Length, ct);
        var categoryOf = await ctx.StateSpans.Where(s => members.Contains(s.Id))
            .Select(s => new { s.Id, s.Category }).ToDictionaryAsync(s => s.Id, s => s.Category, ct);
        foreach (var hidden in await HiddenRowsAsync(ctx, ctx.StateSpans.AsNoTracking(), members, categoryOf.Keys, ct))
            categoryOf[hidden.Id] = hidden.Category;
        var own = ids.ToHashSet();
        return
        [
            .. links.GroupBy(l => l.CanonicalId).SelectMany(group =>
                {
                    var categories = group.Where(l => own.Contains(l.RecordId))
                        .Select(l => categoryOf.GetValueOrDefault(l.RecordId)).ToHashSet();
                    return group.Where(l => !own.Contains(l.RecordId)
                        && categoryOf.TryGetValue(l.RecordId, out var category) && categories.Contains(category));
                })
                .Select(l => l.RecordId)
                .Distinct(),
        ];
    }

    /// <summary>
    /// Those of <paramref name="deletedIds"/> whose duplicate group still holds a live record, which needs a primary
    /// of its own. A group deleted whole keeps its primary, which a restore shows again.
    /// </summary>
    internal static async Task<IReadOnlyCollection<Guid>> BesideLiveMatesAsync(
        NocturneDbContext ctx, RecordType recordType, IReadOnlyCollection<Guid> deletedIds, CancellationToken ct)
    {
        var links = await GroupLinksAsync(ctx, recordType, [.. deletedIds], ct);
        var deleted = deletedIds.ToHashSet();
        Guid[] mates = [.. links.Select(l => l.RecordId).Where(id => !deleted.Contains(id)).Distinct()];
        var live = mates.Length == 0 ? [] : (await LiveIdsAsync(ctx, recordType, mates, ct)).ToHashSet();
        var standing = links.Where(l => live.Contains(l.RecordId)).Select(l => l.CanonicalId).ToHashSet();
        return [.. links.Where(l => standing.Contains(l.CanonicalId) && deleted.Contains(l.RecordId)).Select(l => l.RecordId).Distinct()];
    }

    /// <summary>
    /// <paramref name="set"/> with the inferred sensor starts that detection turned off hides: they are
    /// still copies of their group, and a person's delete of the group, and its restore, reach them.
    /// </summary>
    internal static IQueryable<T> GroupCopies<T>(IQueryable<T> set) where T : class
        => set.IgnoreQueryFilters([NocturneDbContext.InferredSensorSessionFilterKey]);

    /// <summary>The other records linked into the duplicate groups of <paramref name="ids"/>.</summary>
    internal static async Task<Guid[]> GroupMatesAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] ids, CancellationToken ct)
    {
        var own = ids.ToHashSet();
        return [.. (await GroupLinksAsync(ctx, recordType, ids, ct))
            .Select(l => l.RecordId)
            .Where(id => !own.Contains(id))
            .Distinct()];
    }

    /// <summary>Every link of the duplicate groups <paramref name="ids"/> are linked into, theirs included.</summary>
    internal static Task<List<GroupLink>> GroupLinksAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] ids, CancellationToken ct) =>
        GroupLinksAsync(ctx, [recordType], ids, ct);

    /// <summary>
    /// Every link of the duplicate groups <paramref name="ids"/> are linked into as any of
    /// <paramref name="recordTypes"/>, theirs included: one id can lead groups of several types.
    /// </summary>
    /// <remarks>
    /// The groups are read in one statement and their links in the next, so no statement joins the links to
    /// themselves. PostgreSQL plans that join, on tables not yet analysed (after a first import, a restore or
    /// a seed), as a nested loop over every link the tenant holds for every link it holds, which runs past
    /// the statement timeout. Every request read of a duplicate group goes through here. A long list is planned
    /// for its values (<see cref="ArrayFilterPlans.LookUpPlannedForAsync"/>).
    /// </remarks>
    internal static async Task<List<GroupLink>> GroupLinksAsync(
        NocturneDbContext ctx, IReadOnlyCollection<RecordType> recordTypes, Guid[] ids, CancellationToken ct) =>
        ids.Length == 0
            ? []
            : await ctx.LookUpPlannedForAsync(ids.Length, token => ReadGroupLinksAsync(ctx, recordTypes, ids, token), ct);

    private static async Task<List<GroupLink>> ReadGroupLinksAsync(
        NocturneDbContext ctx, IReadOnlyCollection<RecordType> recordTypes, Guid[] ids, CancellationToken ct)
    {
        var ofTypes = OfTypes([.. recordTypes.Select(RecordTypeKeys.Key)]);
        var groups = await ctx.LinkedRecords.AsNoTracking()
            .Where(ofTypes)
            .Where(lr => ids.Contains(lr.RecordId))
            .Select(lr => new { lr.RecordType, lr.CanonicalId })
            .Distinct()
            .ToListAsync(ct);
        if (groups.Count == 0)
            return [];

        Guid[] canonicals = [.. groups.Select(g => g.CanonicalId).Distinct()];
        var held = groups.Select(g => (g.RecordType, g.CanonicalId)).ToHashSet();
        return [.. (await ctx.LinkedRecords.AsNoTracking()
                .Where(ofTypes)
                .Where(lr => canonicals.Contains(lr.CanonicalId))
                .Select(lr => new GroupLink(lr.RecordType, lr.CanonicalId, lr.RecordId, lr.IsPrimary, lr.DataSource))
                .ToListAsync(ct))
            .Where(l => held.Contains((l.RecordType, l.CanonicalId)))];
    }

    /// <summary>
    /// Whether a record of <paramref name="hidden"/> leads its duplicate group, or one of <paramref name="shown"/> does
    /// not, which their flags deny. One statement over <paramref name="recordTypes"/> together, so an id that two types
    /// share can answer true for the other type.
    /// </summary>
    /// <remarks>
    /// The links are read and not tested with <c>EXISTS</c>: PostgreSQL costs that as if it stops at the first match, and
    /// here there is almost never one.
    /// </remarks>
    internal static async Task<bool> AnyMisflaggedAsync(
        NocturneDbContext ctx, IReadOnlyCollection<RecordType> recordTypes, Guid[] hidden, Guid[] shown, CancellationToken ct)
    {
        Guid[] ids = [.. hidden, .. shown];
        if (ids.Length == 0)
            return false;

        var links = await ctx.LookUpPlannedForAsync(
            ids.Length,
            token => ctx.LinkedRecords.AsNoTracking()
                .Where(OfTypes([.. recordTypes.Select(RecordTypeKeys.Key)]))
                .Where(lr => ids.Contains(lr.RecordId))
                .Select(lr => new { lr.RecordId, lr.IsPrimary })
                .ToListAsync(token),
            ct);
        var (hiddenIds, shownIds) = (hidden.ToHashSet(), shown.ToHashSet());
        return links.Any(l => (l.IsPrimary ? hiddenIds : shownIds).Contains(l.RecordId));
    }

    private static Expression<Func<LinkedRecordEntity, bool>> OfTypes(string[] keys)
    {
        if (keys.Length != 1)
            return lr => keys.Contains(lr.RecordType);

        var key = keys[0];
        return lr => lr.RecordType == key;
    }

    /// <summary>
    /// Each of <paramref name="ids"/> that survives its duplicate group, with the group's other records.
    /// A record that is not linked survives alone, and a copy another record survives is absent.
    /// </summary>
    internal static async Task<Dictionary<Guid, IReadOnlyList<Guid>>> SurvivorsAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] ids, CancellationToken ct)
    {
        var links = await GroupLinksAsync(ctx, recordType, ids, ct);
        var groupOf = links.ToLookup(l => l.RecordId);
        var members = links.ToLookup(l => l.CanonicalId, l => l.RecordId);
        var survivors = new Dictionary<Guid, IReadOnlyList<Guid>>();
        foreach (var id in ids)
        {
            if (!groupOf.Contains(id))
                survivors[id] = [];
            else if (groupOf[id].Where(l => l.IsPrimary).Select(l => (Guid?)l.CanonicalId).FirstOrDefault() is { } group)
                survivors[id] = [.. members[group].Where(member => member != id)];
        }

        return survivors;
    }

    /// <summary>
    /// <paramref name="read"/> over the survivors of the duplicate groups of <paramref name="rows"/>: each row
    /// no other record survives, and the survivor of each row that is a copy. A read that filters on what a
    /// copy holds and its survivor need not (the device it names, the kind of record it is) finds the change
    /// through the survivor.
    /// </summary>
    /// <remarks>
    /// The rows can be every record of a kind the tenant holds, so a list long enough to hash has its groups
    /// read by id in a transaction planned for it (<see cref="ArrayFilterPlans"/>).
    /// </remarks>
    internal static async Task<TResult> ReadSurvivorsAsync<TEntity, TResult>(
        NocturneDbContext ctx, RecordType recordType, IQueryable<TEntity> rows,
        Func<IQueryable<TEntity>, CancellationToken, Task<TResult>> read, CancellationToken ct)
        where TEntity : class, IDuplicateFlagged
    {
        var ids = await rows.Select(e => e.Id).ToArrayAsync(ct);
        return await ReadSurvivorsOfAsync(ctx, recordType, ids, read, ct);
    }

    /// <summary><see cref="ReadSurvivorsAsync{TEntity, TResult}"/> over the rows <paramref name="ids"/> name.</summary>
    private static Task<TResult> ReadSurvivorsOfAsync<TEntity, TResult>(
        NocturneDbContext ctx, RecordType recordType, Guid[] ids,
        Func<IQueryable<TEntity>, CancellationToken, Task<TResult>> read, CancellationToken ct)
        where TEntity : class, IDuplicateFlagged =>
        ctx.ReadPlannedForAsync(ids.Length, async token =>
        {
            var primaries = (await GroupLinksAsync(ctx, recordType, ids, token)).Where(l => l.IsPrimary).Select(l => l.RecordId);
            Guid[] survivors = [.. ids.Union(primaries)];
            return await read(ctx.Set<TEntity>().ExcludeDuplicates().Where(e => survivors.Contains(e.Id)), token);
        }, ct);

    /// <summary>
    /// The newest of the survivors <see cref="ReadSurvivorsAsync{TEntity, TResult}"/> reads for <paramref name="rows"/>
    /// that <paramref name="kept"/> keeps, or null when there is none.
    /// </summary>
    /// <param name="ctx">The read's context.</param>
    /// <param name="recordType">The type the rows' groups are linked as.</param>
    /// <param name="rows">Rows of the entity's set under its filters, so the newest of them that is no copy is a survivor.</param>
    /// <param name="kept">The survivors a caller takes, applied to the newest row too.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <remarks>
    /// The newest survivor is no older than the newest row that is no copy, and is itself no copy, so it is a record
    /// stamped at or after that row, of any kind: a row, or the primary of a group a row is in. The rows are counted,
    /// and those records only as far as the rows' count. When the records are fewer, only their groups are read, and
    /// the rows only among their members; otherwise, or when every row is a copy, the rows' own groups are read. So
    /// the ids read and sent grow with the fewer of the two, not with every row.
    /// </remarks>
    internal static async Task<TEntity?> ReadNewestSurvivorAsync<TEntity>(
        NocturneDbContext ctx, RecordType recordType, IQueryable<TEntity> rows,
        Func<IQueryable<TEntity>, IQueryable<TEntity>> kept, CancellationToken ct)
        where TEntity : class, IDuplicateFlagged, IObservationTimestamped
    {
        Task<TEntity?> NewestAsync(IQueryable<TEntity> survivors, CancellationToken token) =>
            kept(survivors).AsNoTracking().OrderByDescending(e => e.Timestamp).FirstOrDefaultAsync(token);

        var newest = await kept(rows.ExcludeDuplicates()).OrderByDescending(e => e.Timestamp)
            .Select(e => new { e.Timestamp, Rows = rows.Count() })
            .FirstOrDefaultAsync(ct);
        if (newest is null)
            return await ReadSurvivorsAsync<TEntity, TEntity?>(ctx, recordType, rows, NewestAsync, ct);

        var since = newest.Timestamp;
        var fromThen = kept(ctx.Set<TEntity>().ExcludeDuplicates()).Where(e => e.Timestamp >= since);
        if (await fromThen.OrderByDescending(e => e.Timestamp).ThenByDescending(e => e.Id).Take(newest.Rows).CountAsync(ct)
            >= newest.Rows)
            return await ReadSurvivorsAsync<TEntity, TEntity?>(ctx, recordType, rows, NewestAsync, ct);

        Guid[] later = await fromThen.Select(e => e.Id).ToArrayAsync(ct);
        return await ctx.ReadPlannedForAsync(later.Length, async token =>
        {
            var links = await GroupLinksAsync(ctx, recordType, later, token);
            Guid[] reached = [.. later.Union(links.Select(l => l.RecordId))];
            var stillToPlan = later.Length >= ArrayFilterPlans.HashedArrayLength ? 0 : reached.Length;
            return await ctx.ReadPlannedForAsync(stillToPlan, async inner =>
            {
                var ofRows = (await rows.Where(e => reached.Contains(e.Id)).Select(e => e.Id).ToListAsync(inner)).ToHashSet();
                var members = links.ToLookup(l => l.CanonicalId, l => l.RecordId);
                var primaries = links.Where(l => l.IsPrimary && members[l.CanonicalId].Any(ofRows.Contains))
                    .Select(l => l.RecordId).ToHashSet();
                Guid[] survivors = [.. later.Where(id => ofRows.Contains(id) || primaries.Contains(id))];
                return await NewestAsync(ctx.Set<TEntity>().ExcludeDuplicates().Where(e => survivors.Contains(e.Id)), inner);
            }, token);
        }, ct);
    }

    /// <summary>
    /// Canonical groups <see cref="RepickAsync"/> loads the links of at a time, so a delete of a
    /// whole source holds one chunk's links in memory rather than every group's.
    /// </summary>
    internal const int RepickChunkSize = 1000;

    /// <summary>
    /// Moves each group's <see cref="LinkedRecordEntity.IsPrimary"/> onto
    /// <see cref="DuplicateMatching.PickSurvivor(IEnumerable{LinkedRecordEntity}, Func{Guid, bool}, Func{Guid, DuplicateMatching.SpanEnd}, Func{LinkedRecordEntity, int})"/>,
    /// <see cref="RepickChunkSize"/> groups at a time. A group with no primary at all renders as
    /// nothing, so it is given one here too.
    /// </summary>
    /// <returns>The ids of the live records made primary.</returns>
    public static async Task<IReadOnlyList<Guid>> RepickAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] canonicalIds, CancellationToken ct)
    {
        return (await RepickWithStreamsAsync(ctx, recordType, canonicalIds, ct)).Live;
    }

    /// <summary>
    /// <see cref="RepickAsync"/>, with everything else its flag moves changed, for a caller that announces
    /// them once it has committed.
    /// </summary>
    internal static async Task<Repicked> RepickWithStreamsAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] canonicalIds, CancellationToken ct)
    {
        // Before the read, so a copy deleted meanwhile is not promoted (<see cref="LockGroupsAsync"/>).
        await LockGroupsAsync(ctx, recordType, canonicalIds, ct);
        return await RepickLockedAsync(ctx, recordType, canonicalIds, ct);
    }

    /// <summary><see cref="RepickAsync"/> of groups whose links this transaction has locked.</summary>
    private static async Task<Repicked> RepickLockedAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] canonicalIds, CancellationToken ct)
    {
        var promotedLive = new List<Guid>();
        var streamPromoted = new List<Guid>();
        var demoted = new List<Guid>();
        foreach (var chunk in canonicalIds.Chunk(RepickChunkSize))
        {
            var repicked = await RepickChunkAsync(ctx, recordType, chunk, ct);
            promotedLive.AddRange(repicked.Live);
            streamPromoted.AddRange(repicked.StreamPromoted);
            demoted.AddRange(repicked.Demoted);
        }

        return new Repicked(promotedLive, streamPromoted, demoted);
    }

    private static async Task<Repicked> RepickChunkAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] canonicalIds, CancellationToken ct)
    {
        var key = RecordTypeKeys.Key(recordType);
        var rows = await ctx.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && canonicalIds.Contains(lr.CanonicalId))
            .ToListAsync(ct);
        var ids = rows.Select(r => r.RecordId).Distinct().ToArray();
        var spanEnds = recordType == RecordType.StateSpan ? await LiveSpanEndsAsync(ctx, ids, ct) : [];
        var live = recordType == RecordType.StateSpan
            ? spanEnds.Keys.ToHashSet()
            : await LiveIdsAsync(ctx, recordType, ids, ct);
        var rank = DuplicateMatching.RankOf(recordType, await RankInfoAsync(ctx, recordType, ids, ct));

        var changes = new List<PrimaryChange>();
        var promotedLive = new List<Guid>();
        foreach (var group in rows.GroupBy(r => r.CanonicalId))
        {
            var survivor = DuplicateMatching.PickSurvivor(group, live.Contains, spanEnds.GetValueOrDefault, rank);
            if (survivor.IsPrimary)
                continue;

            changes.AddRange(group.Where(r => r.IsPrimary).Select(r => new PrimaryChange(r.RecordId, false)));
            changes.Add(new PrimaryChange(survivor.RecordId, true));
            if (live.Contains(survivor.RecordId))
                promotedLive.Add(survivor.RecordId);
        }

        var streamPromoted = await SetPrimariesAsync(ctx, recordType, changes, ct);
        return new Repicked(
            promotedLive, streamPromoted,
            [.. changes.Where(c => !c.IsPrimary && live.Contains(c.RecordId)).Select(c => c.RecordId)]);
    }

    /// <summary>
    /// What <see cref="DuplicateMatching.RankOf(RecordType, IReadOnlyDictionary{Guid, DuplicateMatching.RecordInfo})"/>
    /// reads of <paramref name="ids"/> beyond their links: the criteria of device events. Every other type
    /// ranks by the link's data source alone.
    /// </summary>
    private static async Task<IReadOnlyDictionary<Guid, DuplicateMatching.RecordInfo>> RankInfoAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] ids, CancellationToken ct) =>
        recordType == RecordType.DeviceEvent
            ? await LinkedRecordTypes.LoadRecordInfoAsync(ctx, recordType, [.. ids], ct)
            : new Dictionary<Guid, DuplicateMatching.RecordInfo>();

    /// <summary>Ids <see cref="SetPrimariesAsync"/> writes per statement.</summary>
    internal const int SetPrimariesChunkSize = 10_000;

    /// <summary>
    /// Makes each record's link its group's primary or not, as <paramref name="changes"/> says, and
    /// sets each record's <see cref="IDuplicateFlagged.IsDuplicate"/> from its link as it then stands,
    /// in the caller's transaction. Every change to <see cref="LinkedRecordEntity.IsPrimary"/> of a
    /// stored link goes through here.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The chunk's links are locked first, in record order, whether or not their primary changes, so
    /// no other transaction can move them until this one commits. The flag is then derived from the
    /// links the statement sees rather than from <paramref name="changes"/>, so a caller whose plan
    /// was overtaken by a concurrent writer still leaves the flag equal to the committed link.
    /// SQLite takes no row locks; its write transactions are serialised on the whole database.
    /// </para>
    /// <para>
    /// One statement per direction over an array of ids, and only rows that differ are written, so
    /// an unchanged row gains no dead tuple. EF statements rather than a <c>VALUES</c> join keep one
    /// path for PostgreSQL and the SQLite unit tests.
    /// </para>
    /// </remarks>
    /// <returns>The glucose readings the flag moves made canonical, stamped; a background caller ignores them.</returns>
    /// <exception cref="InvalidOperationException">No transaction is open on a relational context.</exception>
    public static async Task<IReadOnlyList<Guid>> SetPrimariesAsync(
        NocturneDbContext ctx, RecordType recordType, IReadOnlyCollection<PrimaryChange> changes, CancellationToken ct)
    {
        RequireTransaction(ctx);
        await LockStreamsAsync(ctx, recordType, ct);
        var key = RecordTypeKeys.Key(recordType);
        List<Guid> streamPromoted = [];
        foreach (var chunk in changes.OrderBy(c => c.RecordId).Chunk(SetPrimariesChunkSize))
        {
            var ids = chunk.Select(c => c.RecordId).ToArray();
            var promote = chunk.Where(c => c.IsPrimary).Select(c => c.RecordId).ToArray();
            var demote = chunk.Where(c => !c.IsPrimary).Select(c => c.RecordId).ToArray();

            await LockLinksAsync(ctx, key, ids, ct);

            if (promote.Length > 0)
                await ctx.LinkedRecords
                    .Where(lr => lr.RecordType == key && promote.Contains(lr.RecordId) && !lr.IsPrimary)
                    .ExecuteUpdateAsync(s => s.SetProperty(lr => lr.IsPrimary, true), ct);
            if (demote.Length > 0)
                await ctx.LinkedRecords
                    .Where(lr => lr.RecordType == key && demote.Contains(lr.RecordId) && lr.IsPrimary)
                    .ExecuteUpdateAsync(s => s.SetProperty(lr => lr.IsPrimary, false), ct);

            streamPromoted.AddRange((await DeriveAndRecomputeStreamsAsync(ctx, recordType, ids, ct)).StreamPromoted);
        }

        return streamPromoted;
    }

    /// <summary>
    /// Sets the flag of the records whose links this transaction has just inserted. A link not yet
    /// committed is invisible to every other transaction, so it needs no lock and no primary change
    /// (<see cref="SetPrimariesAsync"/>).
    /// </summary>
    /// <returns>The glucose readings the flags made canonical.</returns>
    /// <exception cref="InvalidOperationException">No transaction is open on a relational context.</exception>
    public static async Task<IReadOnlyList<Guid>> FlagInsertedLinksAsync(
        NocturneDbContext ctx, RecordType recordType, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
    {
        RequireTransaction(ctx);
        await LockStreamsAsync(ctx, recordType, ct);
        List<Guid> streamPromoted = [];
        foreach (var chunk in recordIds.Order().Chunk(SetPrimariesChunkSize))
            streamPromoted.AddRange((await DeriveAndRecomputeStreamsAsync(ctx, recordType, chunk, ct)).StreamPromoted);
        return streamPromoted;
    }

    /// <summary>
    /// Sets the flag of each of <paramref name="recordIds"/> that disagrees with its link. The links
    /// are locked first, as <see cref="SetPrimariesAsync"/> locks them, so a repair and a primary move
    /// wait for each other and whichever runs second derives from what the first committed.
    /// </summary>
    /// <remarks>
    /// The caller also holds the tenant's dedup write lock (<see cref="LinkedRecordTypes.UnderWriteLockAsync{T}"/>),
    /// under which every link is inserted. Without it a repair could clear a flag whose non-primary
    /// link another transaction is inserting: that transaction finds the flag already set and writes
    /// nothing, and the repair does not see the uncommitted link. Locks are taken in the order
    /// <see cref="GlucoseStreamFlags"/> states: dedup write lock, then for glucose the stream lock
    /// (<see cref="GlucoseStreamFlags.LockAsync"/>), then the links. A glucose row the repair shows or
    /// hides has its bucket's stream flags recomputed in the same transaction.
    /// </remarks>
    /// <returns>The rows whose flag was rewritten.</returns>
    /// <exception cref="InvalidOperationException">No transaction is open on a relational context.</exception>
    public static async Task<int> RepairFlagsAsync(
        NocturneDbContext ctx, RecordType recordType, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
    {
        RequireTransaction(ctx);
        await ctx.PlanForEachArrayAsync(recordIds.Count, ct);
        await LockStreamsAsync(ctx, recordType, ct);
        var key = RecordTypeKeys.Key(recordType);
        var repaired = 0;
        foreach (var chunk in recordIds.Order().Chunk(SetPrimariesChunkSize))
        {
            await LockLinksAsync(ctx, key, chunk, ct);
            repaired += (await DeriveAndRecomputeStreamsAsync(ctx, recordType, chunk, ct)).Derived;
        }

        return repaired;
    }

    /// <summary>
    /// Locks the links of <paramref name="recordIds"/> until the transaction ends, in record order, so
    /// two lockers of overlapping sets queue rather than deadlock. SQLite takes no row locks; its write
    /// transactions are serialised on the whole database.
    /// </summary>
    private static async Task LockLinksAsync(NocturneDbContext ctx, string key, Guid[] recordIds, CancellationToken ct)
    {
        if (!ctx.Database.IsNpgsql())
            return;

        await ctx.Database.ExecuteSqlAsync($"""
            SELECT id FROM linked_records
            WHERE tenant_id = {ctx.TenantId} AND record_type = {key} AND record_id = ANY ({recordIds})
            ORDER BY record_id
            FOR UPDATE
            """, ct);
    }

    /// <summary>
    /// Locks every link of the groups <paramref name="canonicalIds"/> until the transaction ends, in
    /// record order, after the stream lock for glucose: the order <see cref="SetPrimariesAsync"/> takes
    /// them in. A merge and a repick take them before they read the groups, so a primary another
    /// transaction moves in one of them, or a copy a delete takes under <see cref="LockGroupsOfAsync"/>,
    /// is committed before the read or waits for it: the merge never leaves a group with two primaries
    /// or none, and the repick never promotes such a copy.
    /// </summary>
    public static async Task LockGroupsAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] canonicalIds, CancellationToken ct)
    {
        await LockStreamsAsync(ctx, recordType, ct);
        if (!ctx.Database.IsNpgsql() || canonicalIds.Length == 0)
            return;

        var key = RecordTypeKeys.Key(recordType);
        await ctx.Database.ExecuteSqlAsync($"""
            SELECT id FROM linked_records
            WHERE tenant_id = {ctx.TenantId} AND record_type = {key} AND canonical_id = ANY ({canonicalIds})
            ORDER BY record_id
            FOR UPDATE
            """, ct);
    }

    /// <summary>
    /// Locks every link of the groups <paramref name="recordIds"/> are linked into, in record order, for a
    /// soft delete or restore that is about to write those records and then move their groups' primaries.
    /// A merge and the audit's repair lock links before they write the records they flag; locking the
    /// whole groups first keeps a delete in that order too, so it cannot deadlock with them over the same
    /// group. The insert-time linker flags the rows it has just linked before its repick locks their
    /// groups' links, so a delete covering both such a copy and a committed member of its group can still
    /// meet it; PostgreSQL breaks that as a deadlock and the aborted transaction retries. Glucose takes
    /// nothing here unless its stream locks are deferred (<see cref="GlucoseStreamFlags.IsDeferred"/>): its
    /// delete takes the stream lock only after its rows are written, and a link lock ahead of the stream
    /// lock would invert the order the other glucose writers take them in (<see cref="GlucoseStreamFlags"/>
    /// says why, and why a deferred delete locks).
    /// </summary>
    /// <remarks>
    /// The groups are read in one statement and their links locked in the next, each joining its id
    /// array to the links. With the read folded into the lock as a subquery, a planner without
    /// statistics for the tenant can nest one scan of the tenant's links inside another. Planned for
    /// its array, which the callers' transactions ask for (<see cref="ArrayFilterPlans"/>), a join to
    /// the array is a hash join on the link column or a probe of an index of it, which
    /// <c>SourceDeleteGroupLockPlanTests</c> pins; neither bounds the cost by the ids, since a hash
    /// join reads every link of the tenant.
    /// </remarks>
    public static async Task LockGroupsOfAsync(
        NocturneDbContext ctx, RecordType recordType, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
    {
        if (recordType == RecordType.SensorGlucose && !GlucoseStreamFlags.IsDeferred(ctx))
            return;
        if (!ctx.Database.IsNpgsql() || recordIds.Count == 0)
            return;

        var key = RecordTypeKeys.Key(recordType);
        var ids = recordIds.ToArray();
        var canonicals = await ctx.Database.SqlQuery<Guid>($"""
            SELECT DISTINCT l.canonical_id AS "Value"
            FROM unnest({ids}) AS r(id)
            JOIN linked_records l ON l.record_id = r.id
            WHERE l.tenant_id = {ctx.TenantId} AND l.record_type = {key}
            """).ToArrayAsync(ct);
        if (canonicals.Length == 0)
            return;

        await ctx.Database.ExecuteSqlAsync($"""
            SELECT l.id
            FROM unnest({canonicals}) AS g(id)
            JOIN linked_records l ON l.canonical_id = g.id
            WHERE l.tenant_id = {ctx.TenantId} AND l.record_type = {key}
            ORDER BY l.record_id
            FOR UPDATE OF l
            """, ct);
    }

    /// <summary>
    /// <see cref="DeriveFlagsAsync"/>, then, for glucose readings whose flag moved, their buckets' stream
    /// flags: a duplicate hidden or shown changes which streams a bucket holds.
    /// </summary>
    /// <returns>
    /// The number of rows whose duplicate flag was rewritten, and the glucose readings the recompute made
    /// canonical (none when no flag moved or for another type).
    /// </returns>
    private static async Task<(int Derived, IReadOnlyList<Guid> StreamPromoted)> DeriveAndRecomputeStreamsAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] ids, CancellationToken ct)
    {
        var derived = await DeriveFlagsAsync(ctx, recordType, ids, ct);
        if (derived > 0)
            await SitePlacementSettlement.AfterRowsChangedAsync(ctx, V4RecordTables.EntityOf(recordType), ids, ct);
        return (derived, derived > 0 && recordType == RecordType.SensorGlucose
            ? await GlucoseStreamFlags.AfterRowsChangedAsync(ctx, ids, ct)
            : []);
    }

    /// <summary>The stream lock ahead of a glucose link or flag write (<see cref="GlucoseStreamFlags.LockAsync"/>).</summary>
    private static Task LockStreamsAsync(NocturneDbContext ctx, RecordType recordType, CancellationToken ct) =>
        recordType == RecordType.SensorGlucose ? GlucoseStreamFlags.LockAsync(ctx, ct) : Task.CompletedTask;

    private static void RequireTransaction(NocturneDbContext ctx)
    {
        if (ctx.Database.IsRelational() && ctx.Database.CurrentTransaction is null)
            throw new InvalidOperationException(
                "Primaries change in the transaction of the link change they belong to; none is open.");
    }

    /// <summary>
    /// Sets each of <paramref name="ids"/>' flag to whether it has a non-primary link, with the history
    /// clamp lifted (<see cref="HistoryClampLiftExtensions"/>): a clamped caller's link change reaches
    /// records older than its window, which the clamp would silently leave stale. The statement sets
    /// only the flag and returns a count.
    /// </summary>
    private static Task<int> DeriveFlagsAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] ids, CancellationToken ct) =>
        ids.Length == 0
            ? Task.FromResult(0)
            : ctx.WriteWithHistoryClampLiftedAsync(token => Table(recordType).DeriveFlagsAsync(ctx, ids, token), ct);

    private static DeduplicatedTable Table(RecordType recordType) =>
        V4RecordTables.Of(recordType) ?? throw new ArgumentOutOfRangeException(nameof(recordType), recordType, null);

    /// <remarks>
    /// Soft-deleted rows keep their links, so they keep their flag too. The statement writes only rows
    /// that disagree with their link, so negating the flag sets it to the link.
    /// </remarks>
    internal static Task<int> Derive<TEntity>(
        NocturneDbContext ctx, DbSet<TEntity> rows, RecordType recordType, Guid[] ids, CancellationToken ct)
        where TEntity : class, IDuplicateFlagged =>
        Disagreeing(ctx, rows.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey, NocturneDbContext.InferredSensorSessionFilterKey]), recordType, ids)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsDuplicate, e => !e.IsDuplicate), ct);

    /// <summary>
    /// The rows of <paramref name="rows"/> among <paramref name="ids"/> whose
    /// <see cref="IDuplicateFlagged.IsDuplicate"/> is not whether a non-primary link names them: the
    /// flag's rule, stated once.
    /// </summary>
    /// <remarks>
    /// The links are bounded by <paramref name="ids"/> as well as by the row. The planner may run the
    /// <c>EXISTS</c> as one hashed lookup, and unbounded that reads every non-primary link of the
    /// tenant for each statement.
    /// </remarks>
    private static IQueryable<TEntity> Disagreeing<TEntity>(
        NocturneDbContext ctx, IQueryable<TEntity> rows, RecordType recordType, Guid[] ids)
        where TEntity : class, IDuplicateFlagged
    {
        var key = RecordTypeKeys.Key(recordType);
        return rows.Where(e => ids.Contains(e.Id)
            && e.IsDuplicate != ctx.LinkedRecords.Any(lr =>
                lr.RecordType == key && ids.Contains(lr.RecordId) && lr.RecordId == e.Id && !lr.IsPrimary));
    }

    /// <summary>Rows <see cref="DisagreeingPagesAsync"/> reads per page.</summary>
    internal const int AuditPageSize = 10_000;

    /// <summary>
    /// Every row of <paramref name="recordType"/>, soft-deleted included, whose flag disagrees with its
    /// link, read <paramref name="pageSize"/> rows at a time and yielded a page at a time when the page
    /// holds any. Each page is two statements in key order, the page's keys
    /// and then its disagreeing rows, each read whole, so no reader is open while the caller repairs a
    /// page on the same context. A row whose key moves on during the walk is read again at its new
    /// place. <c>sys_updated_at</c> is stamped from the API clock before the save commits, so a row
    /// that commits after the walk has passed its stamp is missed by this walk and read by the next.
    /// </summary>
    /// <remarks>
    /// The eight tables with a tenant-led history index are walked on their non-partial
    /// <c>(tenant_id, sys_updated_at, id)</c> index, and state spans, whose history index is led by
    /// the category, by id. The flag's partial read indexes cannot serve the
    /// walk: a wrongly flagged row is exactly one they leave out.
    /// </remarks>
    public static IAsyncEnumerable<DisagreeingRow[]> DisagreeingPagesAsync(
        NocturneDbContext ctx, RecordType recordType, int pageSize, CancellationToken ct) =>
        Table(recordType).DisagreeingPagesAsync(ctx, pageSize, ct);

    private abstract record PageKey(Guid Id);

    private sealed record UpdateKey(DateTime At, Guid Id) : PageKey(Id);

    private sealed record IdKey(Guid Id) : PageKey(Id);

    internal static IAsyncEnumerable<DisagreeingRow[]> ByUpdate<TEntity>(
        NocturneDbContext ctx, DbSet<TEntity> set, RecordType recordType, int pageSize, CancellationToken ct)
        where TEntity : class, IDuplicateFlagged, ISystemTimestamped
    {
        var rows = set.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey, NocturneDbContext.InferredSensorSessionFilterKey]).AsNoTracking();
        return PagesAsync<TEntity, UpdateKey>(
            ctx, recordType, pageSize,
            after => (after is null
                    ? rows
                    // The redundant lower bound is what the planner ranges the index on; the
                    // disjunction alone is not recognised as a range.
                    : rows.Where(e => e.SysUpdatedAt >= after.At
                        && (e.SysUpdatedAt > after.At || e.Id.CompareTo(after.Id) > 0)))
                .OrderBy(e => e.SysUpdatedAt).ThenBy(e => e.Id),
            (page, last) => page.Where(e => e.SysUpdatedAt <= last.At
                && (e.SysUpdatedAt < last.At || e.Id.CompareTo(last.Id) <= 0)),
            e => new UpdateKey(e.SysUpdatedAt, e.Id),
            ct);
    }

    internal static IAsyncEnumerable<DisagreeingRow[]> ById<TEntity>(
        NocturneDbContext ctx, DbSet<TEntity> set, RecordType recordType, int pageSize, CancellationToken ct)
        where TEntity : class, IDuplicateFlagged
    {
        var rows = set.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey, NocturneDbContext.InferredSensorSessionFilterKey]).AsNoTracking();
        return PagesAsync<TEntity, IdKey>(
            ctx, recordType, pageSize,
            after => (after is null ? rows : rows.Where(e => e.Id.CompareTo(after.Id) > 0)).OrderBy(e => e.Id),
            (page, last) => page.Where(e => e.Id.CompareTo(last.Id) <= 0),
            e => new IdKey(e.Id),
            ct);
    }

    /// <summary>
    /// The walk of <see cref="DisagreeingPagesAsync"/> over one key: <c>after</c> gives the rows
    /// strictly after a key (every row for null) in key order, <c>upTo</c> narrows rows to those at or
    /// before a key, so a page's second statement ranges the same index entries as its first, and
    /// <c>keyOf</c> reads a row's key. The second statement sends the page's ids, so it is planned for them
    /// (<see cref="ArrayFilterPlans"/>), in a transaction that ends before the page is yielded.
    /// </summary>
    private static async IAsyncEnumerable<DisagreeingRow[]> PagesAsync<TEntity, TKey>(
        NocturneDbContext ctx,
        RecordType recordType,
        int pageSize,
        Func<TKey?, IQueryable<TEntity>> after,
        Func<IQueryable<TEntity>, TKey, IQueryable<TEntity>> upTo,
        Expression<Func<TEntity, TKey>> keyOf,
        [EnumeratorCancellation] CancellationToken ct)
        where TEntity : class, IDuplicateFlagged
        where TKey : PageKey
    {
        TKey? cursor = null;
        while (true)
        {
            var keys = await after(cursor).Take(pageSize).Select(keyOf).ToListAsync(ct);
            if (keys.Count == 0)
                yield break;

            var last = keys[^1];
            var page = upTo(after(cursor), last);
            var disagreeing = await ctx.ReadPlannedForAsync(keys.Count, token =>
                Disagreeing(ctx, page, recordType, [.. keys.Select(k => k.Id)])
                    .Select(e => new DisagreeingRow(e.Id, e.IsDuplicate))
                    .ToArrayAsync(token), ct);
            if (disagreeing.Length > 0)
                yield return disagreeing;

            if (keys.Count < pageSize)
                yield break;
            cursor = last;
        }
    }

    /// <summary>
    /// Which of <paramref name="ids"/> are live, read with the history clamp lifted
    /// (<see cref="HistoryClampLiftExtensions"/>): a copy older than a clamped caller's window is still
    /// a survivor the repick may promote. An inferred start hidden while detection is off is live too:
    /// it is a copy the group keeps, and shows again when detection comes back on.
    /// </summary>
    internal static Task<HashSet<Guid>> LiveIdsAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] ids, CancellationToken ct) =>
        ids.Length == 0
            ? Task.FromResult(new HashSet<Guid>())
            : ctx.WriteWithHistoryClampLiftedAsync(
                token => V4RecordTables.Of(recordType)?.LiveIdsAsync(ctx, ids, token) ?? Task.FromResult(new HashSet<Guid>()),
                ct);

    /// <summary>
    /// How each live state span among <paramref name="ids"/> ended, keyed by id, read with the history
    /// clamp lifted as <see cref="LiveIdsAsync"/> is.
    /// </summary>
    private static async Task<Dictionary<Guid, DuplicateMatching.SpanEnd>> LiveSpanEndsAsync(
        NocturneDbContext ctx, Guid[] ids, CancellationToken ct) =>
        (await ctx.WriteWithHistoryClampLiftedAsync(token => ctx.StateSpans.AsNoTracking()
            .Where(s => s.DeletedAt == null && ids.Contains(s.Id))
            .Select(s => new { s.Id, s.SupersededById, s.EndTimestamp })
            .ToListAsync(token), ct))
        .ToDictionary(s => s.Id, s => new DuplicateMatching.SpanEnd(s.SupersededById, s.EndTimestamp));

    internal static async Task<HashSet<Guid>> Live<TEntity>(IQueryable<TEntity> rows, Guid[] ids, CancellationToken ct)
        where TEntity : class, IIdentified, ISoftDeletable =>
        (await GroupCopies(rows).AsNoTracking().Where(e => e.DeletedAt == null && ids.Contains(e.Id)).Select(e => e.Id).ToListAsync(ct))
        .ToHashSet();

    /// <summary>
    /// Stamps the promoted copies with the history clamp lifted (<see cref="HistoryClampLiftExtensions"/>):
    /// a copy promoted from outside a clamped caller's window must still reach v3 history clients.
    /// </summary>
    private static Task TouchAsync(
        NocturneDbContext ctx, RecordType recordType, IReadOnlyList<Guid> ids, DateTime touchAt, CancellationToken ct) =>
        ids.Count == 0
            ? Task.CompletedTask
            : ctx.WriteWithHistoryClampLiftedAsync(token => Table(recordType).Touch(ctx, ids, touchAt, token), ct);

    internal static async Task<int> Touch<TEntity>(
        IQueryable<TEntity> rows, IReadOnlyList<Guid> ids, DateTime touchAt, CancellationToken ct)
        where TEntity : class, IIdentified, ISystemTimestamped
    {
        var touched = 0;
        foreach (var (group, stamp) in NocturneDbContext.StampGroups(ids.Order(), touchAt))
        {
            touched += await rows.Where(e => group.Contains(e.Id))
                .ExecuteUpdateAsync(
                    s => s.SetProperty(e => EF.Property<DateTime>(e, nameof(ISystemTimestamped.SysUpdatedAt)), stamp), ct);
        }

        return touched;
    }
}

/// <summary>
/// The live primaries a delete or restore changed the duplicate groups of
/// (<see cref="DuplicateGroupPrimaries.RepointAwayFromAsync"/>, <see cref="DuplicateGroupPrimaries.RepointRestoredGroupsAsync"/>).
/// </summary>
/// <param name="Promoted">The live records made their group's primary.</param>
/// <param name="Reidentified">
/// The live primaries that kept their place in a group now served under another identity
/// (<see cref="DuplicateGroupServing.IdentityOf"/>). A client is sent each again as an update, but it was
/// not promoted: nothing that reacts to a record becoming its group's primary runs for it.
/// </param>
/// <param name="StreamPromoted">
/// The glucose readings the repoint's flag moves made canonical in a bucket, and stamped
/// (<see cref="GlucoseStreamFlags"/>); empty for any other type.
/// </param>
/// <param name="Demoted">The live records that were their group's primary and are now a hidden copy.</param>
internal readonly record struct GroupRepoint(
    IReadOnlyList<Guid> Promoted, IReadOnlyList<Guid> Reidentified, IReadOnlyList<Guid> StreamPromoted,
    IReadOnlyList<Guid> Demoted)
{
    /// <summary>No group changed.</summary>
    public static GroupRepoint None { get; } = new([], [], [], []);
}

/// <summary>
/// The live records a repick made primary, the glucose readings its flag moves made canonical and the live
/// records that were primary before it.
/// </summary>
internal readonly record struct Repicked(
    IReadOnlyList<Guid> Live, IReadOnlyList<Guid> StreamPromoted, IReadOnlyList<Guid> Demoted)
{
    public static Repicked None { get; } = new([], [], []);
}

/// <summary>Whether a record's link is to be its duplicate group's primary.</summary>
internal readonly record struct PrimaryChange(Guid RecordId, bool IsPrimary);

/// <summary>A row whose flag disagrees with its link, and the flag it holds.</summary>
internal readonly record struct DisagreeingRow(Guid Id, bool IsDuplicate);

/// <summary>
/// A link of a duplicate group (<see cref="DuplicateGroupPrimaries.GroupLinksAsync(NocturneDbContext, IReadOnlyCollection{RecordType}, Guid[], CancellationToken)"/>),
/// with the source its record names.
/// </summary>
internal readonly record struct GroupLink(string RecordType, Guid CanonicalId, Guid RecordId, bool IsPrimary, string DataSource);
