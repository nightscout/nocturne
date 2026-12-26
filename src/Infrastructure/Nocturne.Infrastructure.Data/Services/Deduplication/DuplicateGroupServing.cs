using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>
/// A record as v1 and v3 serve it: <see cref="Record"/>, the stored row <see cref="RecordId"/>, under the
/// identity of the stored row whose id <see cref="Id"/> and legacy id <see cref="LegacyId"/> are, which is
/// the record's own unless it is served for a duplicate group (<see cref="DuplicateGroupServing"/>).
/// </summary>
public sealed record ServedRecord<TModel>(TModel Record, Guid RecordId, Guid Id, string? LegacyId)
{
    /// <summary>Whether the record is served under another row's identity.</summary>
    public bool ServedAsAnother => Id != RecordId;
}

/// <summary>
/// A duplicate group with two or more live <paramref name="Members"/>, its live <paramref name="Primary"/> and the
/// <paramref name="Identity"/> it is served under, both among them.
/// </summary>
public sealed record LiveDuplicateGroup<TEntity>(TEntity Primary, TEntity Identity, IReadOnlyList<TEntity> Members);

/// <summary>
/// What v1 and v3 served before a delete took records of a duplicate group, or a record linked with no other.
/// </summary>
/// <param name="Shown">The record it was shown as.</param>
/// <param name="Identity">The record it was served under the id of.</param>
/// <param name="Members">Its live records before the delete, those deleted among them.</param>
/// <param name="Left">Its records that are live after the delete; none when it is no longer served.</param>
public sealed record ServedBeforeDelete<TEntity>(
    TEntity Shown, TEntity Identity, IReadOnlyList<TEntity> Members, IReadOnlyList<TEntity> Left);

/// <summary>When a member of a duplicate group was stored, and whether it is live and may be served.</summary>
internal readonly record struct GroupArrival(DateTime Arrived, bool Live);

/// <summary>
/// The page a read takes of the spans <see cref="DuplicateGroupServing.ReadShownPageAsync{TResult}"/> shows: the
/// first <paramref name="Limit"/> in order of <paramref name="Key"/>, then the id.
/// </summary>
/// <param name="Key">What the page is ordered by.</param>
/// <param name="Descending">Whether the latest key comes first.</param>
/// <param name="Limit">How many spans the page takes.</param>
/// <param name="Through">
/// Given the key of the page's last span, the furthest key the read takes a span at, for a read that runs on past
/// that span (<see cref="HistoryPage.Through"/>); the key itself when null.
/// </param>
public sealed record ShownPage(
    Expression<Func<StateSpanEntity, DateTime>> Key, bool Descending, int Limit, Func<DateTime, DateTime>? Through = null);

/// <summary>
/// How v1 and v3 serve a duplicate group: as its primary, under the identity of its earliest-arrived
/// live member (<see cref="IdentityOf"/>), filled from its other live copies (<see cref="DuplicateCopyFill"/>).
/// A group's primary can move to a copy that arrived later (a device's own record taking it from a
/// relay's copy, <see cref="DuplicateMatching.RankOf(Nocturne.Core.Models.RecordType, Nocturne.Core.Models.MatchCriteria?, string?)"/>),
/// and a client that already holds the group under one id must go on being sent that id, or it would
/// count the record twice. A by-id read, edit or delete that names that id reaches the primary
/// (<see cref="ServedPrimaryIdsAsync{TEntity}"/>). A state span group is shown through a member the
/// reading table serves (<see cref="ReadShownOnceAsync{TResult}"/>), which need not be its primary.
/// </summary>
/// <remarks>
/// A deleted record is served as itself, so its tombstone names the id it was served under. A delete or
/// restore that moves a group's identity while its primary stays touches the primary and sends it again,
/// so history and a socket client get the group under its new id
/// (<see cref="DuplicateGroupPrimaries.RepointAwayFromAsync"/>, <see cref="DuplicateGroupPrimaries.RepointRestoredGroupsAsync"/>).
/// </remarks>
public static class DuplicateGroupServing
{
    /// <summary>
    /// <paramref name="records"/> as v1 and v3 serve them, one result per record in their order: each
    /// live primary of a group served as the group, the live member whose identity the group is served
    /// under replaced by the group, a second record of a group already served null, and every other
    /// record as it is under its own identity. A served primary is a new model when it replaces another
    /// record or <paramref name="fresh"/> is set, else the given one, changed in place.
    /// </summary>
    /// <param name="ctx">The read's context; the copies are read under its tenant and history clamp.</param>
    /// <param name="records">Records just read for a v1 or v3 response.</param>
    /// <param name="toModel">Maps a row of <typeparamref name="TEntity"/> to its model.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <param name="fresh">Whether to leave every given record unchanged, as a write's own models must be.</param>
    public static async Task<IReadOnlyList<ServedRecord<TModel>?>> ServeAsync<TEntity, TModel>(
        NocturneDbContext ctx, IReadOnlyList<TModel> records, Func<TEntity, TModel> toModel, CancellationToken ct,
        bool fresh = false)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged, IWriterStamped
        where TModel : class, IV4Record
    {
        return Serve(records, await LiveGroupsAsync<TEntity>(ctx, [.. records.Select(r => r.Id).Distinct()], ct), toModel, fresh);
    }

    /// <summary><see cref="ServeAsync{TEntity, TModel}"/> of records whose <paramref name="groups"/> are read.</summary>
    public static IReadOnlyList<ServedRecord<TModel>?> Serve<TEntity, TModel>(
        IReadOnlyList<TModel> records, IReadOnlyDictionary<Guid, LiveGroup<TEntity>> groups, Func<TEntity, TModel> toModel, bool fresh = false)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged, IWriterStamped
        where TModel : class, IV4Record
    {
        ServedRecord<TModel>?[] result = [.. records.Select(r => new ServedRecord<TModel>(r, r.Id, r.Id, r.LegacyId))];
        Dictionary<Guid, TModel> given = fresh ? [] : records.DistinctBy(r => r.Id).ToDictionary(r => r.Id);
        var served = new HashSet<Guid>();
        for (var i = 0; i < records.Count; i++)
        {
            if (!groups.TryGetValue(records[i].Id, out var group))
                continue;
            if (!served.Add(group.Primary.Id))
            {
                result[i] = null;
                continue;
            }

            var model = given.GetValueOrDefault(group.Primary.Id) ?? toModel(group.Primary);
            DuplicateCopyFill.Fill(model, [.. group.Copies.Select(toModel)]);
            result[i] = new ServedRecord<TModel>(model, group.Primary.Id, group.Identity.Id, group.Identity.LegacyId);
        }

        return result;
    }

    /// <summary>
    /// <paramref name="read"/> over the state spans of <paramref name="rows"/> v1 and v3 show, one for each
    /// duplicate group: a span in no group or a group's primary, and in a group whose live primary is not among
    /// <paramref name="shown"/>, the member among them stored first, then the lowest id. A span table serves
    /// only some spans (those written from a treatment), and a group may be led by one it does not serve, such
    /// as a device status's copy of an override; the group is still shown, through a member the table serves,
    /// so v1 and v3 lose nothing when the primary moves to a device's own record. <see cref="ServeRowsAsync"/>
    /// then serves each under its group's identity.
    /// </summary>
    /// <param name="ctx">The read's context.</param>
    /// <param name="rows">The spans a read takes, from <paramref name="shown"/>, deleted ones included when it reads them.</param>
    /// <param name="shown">Every live span the reading table serves.</param>
    /// <param name="keepDeleted">Whether every deleted span passes, for a history read that delivers each delete.</param>
    /// <param name="read">The read, over the spans shown (<see cref="ShownAmong"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    /// <remarks>
    /// The live copies among <paramref name="rows"/> are read first, then their groups by id
    /// (<see cref="DuplicateGroupPrimaries.GroupLinksAsync(NocturneDbContext, RecordType, Guid[], CancellationToken)"/>),
    /// in a transaction planned for them when they are enough to hash: a history read from the start holds every
    /// copy the table serves.
    /// </remarks>
    public static async Task<TResult> ReadShownOnceAsync<TResult>(
        NocturneDbContext ctx, IQueryable<StateSpanEntity> rows, IQueryable<StateSpanEntity> shown, bool keepDeleted,
        Func<IQueryable<StateSpanEntity>, CancellationToken, Task<TResult>> read, CancellationToken ct) =>
        await ReadShownAsync(ctx, rows, await ArrivalsAsync(LiveCopies(rows), ct), shown, keepDeleted, read, ct);

    /// <summary>
    /// <see cref="ReadShownOnceAsync{TResult}"/> for a <paramref name="read"/> that takes one <paramref name="page"/>
    /// of the spans shown.
    /// </summary>
    /// <remarks>
    /// The spans <see cref="ShownAmong"/> passes with no copy shown are shown whatever is decided for the copies, so
    /// the page's <see cref="ShownPage.Limit"/>th of them bounds it: the page holds that many spans up to it, and no
    /// copy past it, or past where <see cref="ShownPage.Through"/> carries it, can be on the page. Only the copies up
    /// to there have their groups read; a copy past there is left out of the read, which never reaches it. With
    /// fewer such spans than the limit, every copy is decided.
    /// </remarks>
    public static async Task<TResult> ReadShownPageAsync<TResult>(
        NocturneDbContext ctx, IQueryable<StateSpanEntity> rows, IQueryable<StateSpanEntity> shown, bool keepDeleted,
        ShownPage page, Func<IQueryable<StateSpanEntity>, CancellationToken, Task<TResult>> read, CancellationToken ct)
    {
        var always = ShownAmong(rows, keepDeleted, []);
        var bound = await (page.Descending ? always.OrderByDescending(page.Key) : always.OrderBy(page.Key))
            .Skip(Math.Max(page.Limit - 1, 0))
            .Select(page.Key)
            .Take(1)
            .ToListAsync(ct);
        if (bound is not [var last])
            return await ReadShownOnceAsync(ctx, rows, shown, keepDeleted, read, ct);

        var through = page.Through?.Invoke(last) ?? last;
        var reached = page.Descending ? rows.InWindow(page.Key, through, null) : rows.InWindow(page.Key, null, through);
        return await ReadShownAsync(ctx, rows, await ArrivalsAsync(LiveCopies(reached), ct), shown, keepDeleted, read, ct);
    }

    private readonly record struct CopyArrival(Guid Id, DateTime Arrived);

    private static IQueryable<StateSpanEntity> LiveCopies(IQueryable<StateSpanEntity> spans) =>
        spans.Where(s => s.IsDuplicate && s.DeletedAt == null);

    private static Task<List<CopyArrival>> ArrivalsAsync(IQueryable<StateSpanEntity> spans, CancellationToken ct)
    {
        var arrived = TableOf<StateSpanEntity>()!.ArrivedColumn;
        return spans.Select(s => new CopyArrival(s.Id, EF.Property<DateTime>(s, arrived))).ToListAsync(ct);
    }

    /// <summary><see cref="ReadShownOnceAsync{TResult}"/>, deciding only for the live <paramref name="copies"/> given.</summary>
    private static async Task<TResult> ReadShownAsync<TResult>(
        NocturneDbContext ctx, IQueryable<StateSpanEntity> rows, List<CopyArrival> copies,
        IQueryable<StateSpanEntity> shown, bool keepDeleted,
        Func<IQueryable<StateSpanEntity>, CancellationToken, Task<TResult>> read, CancellationToken ct)
    {
        if (copies.Count == 0)
            return await read(ShownAmong(rows, keepDeleted, []), ct);

        var arrived = TableOf<StateSpanEntity>()!.ArrivedColumn;
        return await ctx.ReadPlannedForAsync(copies.Count, async token =>
        {
            var links = await DuplicateGroupPrimaries.GroupLinksAsync(ctx, RecordType.StateSpan, [.. copies.Select(c => c.Id)], token);
            Guid[] memberIds = [.. links.Select(l => l.RecordId).Distinct()];
            var members = await shown.Where(m => memberIds.Contains(m.Id))
                .Select(m => new { m.Id, Arrived = EF.Property<DateTime>(m, arrived) })
                .ToDictionaryAsync(m => m.Id, m => m.Arrived, token);

            var groupsOf = links.ToLookup(l => l.RecordId, l => l.CanonicalId);
            var linksOf = links.ToLookup(l => l.CanonicalId);
            bool Precedes(GroupLink other, Guid id, DateTime at) =>
                members.TryGetValue(other.RecordId, out var memberAt)
                && (other.IsPrimary || memberAt < at || (memberAt == at && other.RecordId.CompareTo(id) < 0));
            Guid[] shownCopies =
            [
                .. copies
                    .Where(c => !groupsOf[c.Id].Any(group => linksOf[group].Any(other => Precedes(other, c.Id, c.Arrived))))
                    .Select(c => c.Id),
            ];
            return await read(ShownAmong(rows, keepDeleted, shownCopies), token);
        }, ct);
    }

    /// <summary>
    /// <paramref name="rows"/> as <see cref="ReadShownOnceAsync{TResult}"/> shows them, given the live copies
    /// among them it shows, <paramref name="shownCopies"/>.
    /// </summary>
    public static IQueryable<StateSpanEntity> ShownAmong(
        IQueryable<StateSpanEntity> rows, bool keepDeleted, Guid[] shownCopies) =>
        rows.Where(s => (keepDeleted && s.DeletedAt != null)
            || !s.IsDuplicate
            || (s.DeletedAt == null && shownCopies.Contains(s.Id)));

    /// <summary>
    /// <paramref name="rows"/>, spans <see cref="ReadShownOnceAsync{TResult}"/> took, as v1 and v3 serve them: each as stored,
    /// under the identity of its live duplicate group (<see cref="IdentityOf"/>), and a second row of a group
    /// already served null. A span is never filled: every field of it (its end, its metadata) describes the
    /// state it records, which a copy never fills (<see cref="DuplicateCopyFill"/>). A deleted span is served
    /// as itself while a member of its group stays live, since the group is still served and its identity
    /// is sent again when it moves; once none is, under the identity the group had (<see cref="GoneIdentitiesAsync"/>).
    /// </summary>
    public static async Task<IReadOnlyList<ServedRecord<StateSpanEntity>?>> ServeRowsAsync(
        NocturneDbContext ctx, IReadOnlyList<StateSpanEntity> rows, CancellationToken ct)
    {
        ServedRecord<StateSpanEntity>?[] result = [.. rows.Select(r => new ServedRecord<StateSpanEntity>(r, r.Id, r.Id, r.LegacyId))];
        if (rows.Count == 0 || TableOf<StateSpanEntity>() is not { } table)
            return result;

        var groups = await LiveMembersAsync(ctx, table, [.. rows.Select(r => r.Id).Distinct()], ct);
        var gone = await GoneIdentitiesAsync(ctx, table, [.. rows.Where(r => r.DeletedAt != null).DistinctBy(r => r.Id)], ct);
        var served = new HashSet<Guid>();
        for (var i = 0; i < rows.Count; i++)
        {
            var identity = groups.TryGetValue(rows[i].Id, out var group) ? group.Identity
                : gone.TryGetValue(rows[i].Id, out var had) ? had
                : null;
            if (identity is null)
                continue;
            result[i] = served.Add(identity.Id)
                ? new ServedRecord<StateSpanEntity>(rows[i], rows[i].Id, identity.Id, identity.LegacyId)
                : null;
        }

        return result;
    }

    /// <summary>
    /// For each of the <paramref name="deleted"/> spans whose duplicate group has no live member left, the
    /// member the group was served under when that span was deleted: <see cref="IdentityOf"/> over the
    /// members not deleted before it, keyed by the span.
    /// </summary>
    /// <remarks>
    /// A history page can be all deletes, so its lists are planned for as those of
    /// <see cref="LiveMembersAsync{TEntity}"/> are.
    /// </remarks>
    private static Task<Dictionary<Guid, StateSpanEntity>> GoneIdentitiesAsync(
        NocturneDbContext ctx, DeduplicatedTable<StateSpanEntity> table, IReadOnlyList<StateSpanEntity> deleted, CancellationToken ct) =>
        ctx.LookUpPlannedForAsync(deleted.Count, token => ReadGoneIdentitiesAsync(ctx, table, deleted, token), ct);

    private static async Task<Dictionary<Guid, StateSpanEntity>> ReadGoneIdentitiesAsync(
        NocturneDbContext ctx, DeduplicatedTable<StateSpanEntity> table, IReadOnlyList<StateSpanEntity> deleted, CancellationToken ct)
    {
        var byId = new Dictionary<Guid, StateSpanEntity>();
        var links = await DuplicateGroupPrimaries.GroupLinksAsync(ctx, table.RecordType, [.. deleted.Select(s => s.Id)], ct);
        var groups = links.GroupBy(l => l.CanonicalId).Where(g => g.Count() > 1).ToList();
        if (groups.Count == 0)
            return byId;

        Guid[] memberIds = [.. groups.SelectMany(g => g.Select(l => l.RecordId)).Distinct()];
        var stored = await ctx.LookUpPlannedForAsync(memberIds.Length, token => ctx.StateSpans.IncludingDeleted().AsNoTracking()
            .Where(s => memberIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, token), ct);
        foreach (var group in groups)
        {
            var members = group.Where(l => stored.ContainsKey(l.RecordId)).Select(l => (Link: l, Span: stored[l.RecordId])).ToList();
            if (members.Any(m => m.Span.DeletedAt == null))
                continue;

            foreach (var span in deleted.Where(d => members.Any(m => m.Span.Id == d.Id)))
            {
                var then = members.Where(m => m.Span.DeletedAt == null || m.Span.DeletedAt >= span.DeletedAt)
                    .Select(m => (m.Span.Id, table.Arrived(m.Span), m.Link.IsPrimary));
                if (IdentityOf(then) is { } identity)
                    byId[span.Id] = stored[identity];
            }
        }

        return byId;
    }

    /// <summary>
    /// The span a by-id read, update or delete naming each of <paramref name="recordIds"/> reaches, keyed by
    /// the id named: for any live member of a duplicate group, the member <see cref="ReadShownOnceAsync{TResult}"/> shows the
    /// group as, since the group is served once; else the span itself, when it is among
    /// <paramref name="shown"/>. An id that reaches neither is absent.
    /// </summary>
    /// <remarks>
    /// An upload names as many spans as its batch holds, so its lists are planned for as those of
    /// <see cref="LiveMembersAsync{TEntity}"/> are.
    /// </remarks>
    public static Task<IReadOnlyDictionary<Guid, StateSpanEntity>> ReachedSpansAsync(
        NocturneDbContext ctx, IReadOnlyCollection<Guid> recordIds, IQueryable<StateSpanEntity> shown, CancellationToken ct)
    {
        Guid[] ids = [.. recordIds.Distinct()];
        return ctx.LookUpPlannedForAsync(ids.Length, token => ReadReachedSpansAsync(ctx, ids, shown, token), ct);
    }

    private static async Task<IReadOnlyDictionary<Guid, StateSpanEntity>> ReadReachedSpansAsync(
        NocturneDbContext ctx, Guid[] ids, IQueryable<StateSpanEntity> shown, CancellationToken ct)
    {
        var reached = new Dictionary<Guid, StateSpanEntity>();
        if (ids.Length == 0 || TableOf<StateSpanEntity>() is not { } table)
            return reached;

        var groups = await LiveMembersAsync(ctx, table, ids, ct);
        var named = ids.Where(groups.ContainsKey).ToList();
        Guid[] members = [.. named.SelectMany(id => groups[id].Members.Select(m => m.Id)).Distinct()];
        var showing = members.Length == 0
            ? []
            : await ctx.LookUpPlannedForAsync(members.Length, token => ReadShownOnceAsync(
                ctx, shown.Where(s => members.Contains(s.Id)), shown, keepDeleted: false, (spans, inner) => spans.ToListAsync(inner), token), ct);
        foreach (var id in named)
        {
            var group = groups[id].Members.Select(m => m.Id).ToHashSet();
            if (showing.FirstOrDefault(s => group.Contains(s.Id)) is { } member)
                reached[id] = member;
        }

        Guid[] rest = [.. ids.Where(id => !reached.ContainsKey(id))];
        if (rest.Length > 0)
        {
            foreach (var span in await shown.Where(s => rest.Contains(s.Id)).ToListAsync(ct))
                reached[span.Id] = span;
        }

        return reached;
    }

    /// <summary>
    /// For each of <paramref name="recordIds"/> that is the identity of a live duplicate group whose primary
    /// is another row, that primary: the row a by-id read, edit or delete naming the identity reaches.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, Guid>> ServedPrimaryIdsAsync<TEntity>(
        NocturneDbContext ctx, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged, IWriterStamped
    {
        var groups = await LiveGroupsAsync<TEntity>(ctx, [.. recordIds.Distinct()], ct);
        return recordIds
            .Distinct()
            .Where(id => groups.TryGetValue(id, out var group) && group.Identity.Id == id && group.Primary.Id != id)
            .ToDictionary(id => id, id => groups[id].Primary.Id);
    }

    /// <summary><see cref="ServedPrimaryIdsAsync{TEntity}"/> of one record, or null.</summary>
    public static async Task<Guid?> ServedPrimaryIdAsync<TEntity>(
        NocturneDbContext ctx, Guid recordId, CancellationToken ct)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged, IWriterStamped =>
        (await ServedPrimaryIdsAsync<TEntity>(ctx, [recordId], ct)).TryGetValue(recordId, out var primary) ? primary : null;

    /// <summary>
    /// The live duplicate group of each of <paramref name="recordIds"/> that is a live member of one with a live
    /// primary, each group once, as stored.
    /// </summary>
    public static async Task<IReadOnlyList<LiveDuplicateGroup<TEntity>>> GroupsOfAsync<TEntity>(
        NocturneDbContext ctx, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged, IWriterStamped
    {
        if (recordIds.Count == 0 || TableOf<TEntity>() is not { } table)
            return [];

        var groups = await LiveMembersAsync(ctx, table, [.. recordIds.Distinct()], ct);
        return
        [
            .. groups.Values.Distinct()
                .Where(g => g.Primary is not null)
                .Select(g => new LiveDuplicateGroup<TEntity>(g.Primary!, g.Identity, g.Members)),
        ];
    }

    /// <summary>
    /// What v1 and v3 served of the records of <paramref name="deleted"/>, which one write just deleted, each
    /// duplicate group once. A link outlives its record's delete, so the group is read from the links as they stand.
    /// </summary>
    /// <param name="ctx">The read's context; a record its history clamp hides is left out.</param>
    /// <param name="deleted">The records deleted. One that is live again, or that v1 and v3 never serve, is left out.</param>
    /// <param name="copies">Those of them reads already hid as copies.</param>
    /// <param name="serves">Those of a query's records the reading table serves; null when it serves every one.</param>
    /// <param name="ct">Cancels the read.</param>
    public static Task<IReadOnlyList<ServedBeforeDelete<TEntity>>> BeforeDeleteAsync<TEntity>(
        NocturneDbContext ctx, IReadOnlyCollection<Guid> deleted, IReadOnlySet<Guid> copies, Func<IQueryable<TEntity>, IQueryable<TEntity>>? serves,
        CancellationToken ct)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged, IWriterStamped
    {
        Guid[] ids = [.. deleted.Distinct()];
        return ctx.LookUpPlannedForAsync(ids.Length, token => ReadBeforeDeleteAsync(ctx, ids, copies, serves, token), ct);
    }

    private static async Task<IReadOnlyList<ServedBeforeDelete<TEntity>>> ReadBeforeDeleteAsync<TEntity>(
        NocturneDbContext ctx, Guid[] deleted, IReadOnlySet<Guid> copies, Func<IQueryable<TEntity>, IQueryable<TEntity>>? serves, CancellationToken ct)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged, IWriterStamped
    {
        if (deleted.Length == 0 || TableOf<TEntity>() is not { } table)
            return [];

        var groups = (await DuplicateGroupPrimaries.GroupLinksAsync(ctx, table.RecordType, deleted, ct))
            .GroupBy(l => l.CanonicalId)
            .Select(g => (Ids: g.Select(l => l.RecordId).ToHashSet(), Primary: g.Where(l => l.IsPrimary).Select(l => (Guid?)l.RecordId).FirstOrDefault()))
            .ToList();
        var linked = groups.SelectMany(g => g.Ids).ToHashSet();
        groups.AddRange(deleted.Where(id => !linked.Contains(id)).Select(id => (new HashSet<Guid> { id }, (Guid?)id)));

        Guid[] memberIds = [.. linked.Union(deleted)];
        var stored = await ctx.LookUpPlannedForAsync(memberIds.Length, token => ctx.Set<TEntity>().IncludingDeleted().AsNoTracking()
            .Where(e => memberIds.Contains(e.Id))
            .ToListAsync(token), ct);
        var gone = deleted.ToHashSet();
        var before = stored
            .Where(e => (e.DeletedAt == null || gone.Contains(e.Id)) && table.NeverServed?.Invoke(e) != true)
            .ToDictionary(e => e.Id);

        var unserved = serves is null
            ? []
            : before.Keys.Except(await serves(ctx.Set<TEntity>().IncludingDeleted().AsNoTracking())
                .Where(e => memberIds.Contains(e.Id)).Select(e => e.Id).ToListAsync(ct)).ToHashSet();

        var served = new List<ServedBeforeDelete<TEntity>>();
        foreach (var (ids, primary) in groups)
        {
            var members = ids.Where(before.ContainsKey).Select(id => before[id]).OrderBy(table.Arrived).ThenBy(e => e.Id).ToList();
            if (members.All(m => m.DeletedAt == null))
                continue;

            // The delete moved the primary only away from a deleted record that led the group.
            var leading = members.Where(m => m.DeletedAt != null && !copies.Contains(m.Id)).ToList();
            var led = leading.FirstOrDefault(m => m.Id == primary) ?? leading.FirstOrDefault()
                ?? members.FirstOrDefault(m => m.Id == primary);
            var shown = led is null || unserved.Contains(led.Id)
                ? members.FirstOrDefault(m => serves is not null && !unserved.Contains(m.Id))
                : led;
            if (shown is null || IdentityOf(members.Select(m => (m.Id, table.Arrived(m), m == led))) is not { } identity)
                continue;

            served.Add(new ServedBeforeDelete<TEntity>(
                shown, before[identity], members, [.. members.Where(m => m.DeletedAt == null && !unserved.Contains(m.Id))]));
        }

        return served;
    }

    /// <inheritdoc cref="DuplicateGroupPrimaries.AnyMisflaggedAsync"/>
    public static Task<bool> AnyMisflaggedAsync(
        NocturneDbContext ctx, IReadOnlyCollection<RecordType> recordTypes, Guid[] hidden, Guid[] shown, CancellationToken ct) =>
        DuplicateGroupPrimaries.AnyMisflaggedAsync(ctx, recordTypes, hidden, shown, ct);

    /// <summary>The type records of <typeparamref name="TEntity"/> are linked as, or null when they never are.</summary>
    public static RecordType? LinkedAs<TEntity>() => DuplicateGroupPrimaries.RecordTypeOf<TEntity>();

    /// <summary><paramref name="recordIds"/> and every record linked with one of them, live or deleted.</summary>
    public static async Task<IReadOnlyCollection<Guid>> WithLinkedAsync<TEntity>(
        NocturneDbContext ctx, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged, IWriterStamped
    {
        if (recordIds.Count == 0 || TableOf<TEntity>() is not { } table)
            return recordIds;

        var links = await DuplicateGroupPrimaries.GroupLinksAsync(ctx, table.RecordType, [.. recordIds.Distinct()], ct);
        return [.. recordIds.Union(links.Select(l => l.RecordId))];
    }

    /// <summary>
    /// The legacy id of a live copy <paramref name="source"/> stored in the duplicate group of
    /// <paramref name="recordId"/>, other than the record itself, or null when the group holds none.
    /// </summary>
    public static async Task<string?> CopyLegacyIdAsync(
        NocturneDbContext ctx, Guid recordId, string source, CancellationToken ct)
    {
        var named = source.ToLowerInvariant();
        var copies = (await DuplicateGroupPrimaries.GroupLinksAsync(
                ctx, [.. V4RecordTables.Deduplicated.Select(t => t.RecordType)], [recordId], ct))
            .Where(l => l.RecordId != recordId && l.DataSource.ToLowerInvariant() == named);

        foreach (var ofType in copies.GroupBy(c => c.RecordType))
        {
            if (V4RecordTables.Deduplicated.FirstOrDefault(t => RecordTypeKeys.Key(t.RecordType) == ofType.Key) is not { } table)
                continue;

            var records = await table.RecordInfoAsync(ctx, [.. ofType.Select(c => c.RecordId)], ct);
            if (records.OrderBy(r => r.Key).Select(r => r.Value).FirstOrDefault(r => !r.IsDeleted && r.LegacyId is not null)
                is { } live)
                return live.LegacyId;
        }

        return null;
    }

    /// <summary>Which of <paramref name="recordIds"/> share a duplicate group with another record that is live.</summary>
    public static async Task<IReadOnlySet<Guid>> WithLiveCopiesAsync(
        NocturneDbContext ctx, RecordType recordType, Guid[] recordIds, CancellationToken ct)
    {
        var links = await DuplicateGroupPrimaries.GroupLinksAsync(ctx, recordType, recordIds, ct);
        var live = await DuplicateGroupPrimaries.LiveIdsAsync(ctx, recordType, [.. links.Select(l => l.RecordId).Distinct()], ct);
        return links.GroupBy(l => l.CanonicalId)
            .SelectMany(group => group.Select(l => l.RecordId)
                .Where(id => recordIds.Contains(id) && group.Any(l => l.RecordId != id && live.Contains(l.RecordId))))
            .ToHashSet();
    }

    /// <summary>
    /// The member of a duplicate group with the <paramref name="live"/> members given that the group is
    /// served under: the earliest stored, so the id it was first served under, and among members stored
    /// together the primary, which the linker ranked as one batch. Null when no member is live.
    /// </summary>
    internal static Guid? IdentityOf(IEnumerable<(Guid Id, DateTime Arrived, bool IsPrimary)> live) =>
        live.OrderBy(m => m.Arrived)
            .ThenByDescending(m => m.IsPrimary)
            .ThenBy(m => m.Id)
            .Select(m => (Guid?)m.Id)
            .FirstOrDefault();

    private static DeduplicatedTable<TEntity>? TableOf<TEntity>()
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged, IWriterStamped =>
        DuplicateGroupPrimaries.RecordTypeOf<TEntity>() is { } recordType
            ? V4RecordTables.Of(recordType) as DeduplicatedTable<TEntity>
            : null;

    /// <summary>A duplicate group as it is served: its live primary, the member whose id it is served under, and the other live members.</summary>
    public sealed record LiveGroup<TEntity>(TEntity Primary, TEntity Identity, IReadOnlyList<TEntity> Copies);

    private sealed record LiveMembers<TEntity>(IReadOnlyList<TEntity> Members, TEntity Identity, TEntity? Primary);

    /// <summary>
    /// The live duplicate group of each of <paramref name="ids"/> that is the primary or the identity of
    /// one with another live member and a live primary, keyed by that id.
    /// </summary>
    public static async Task<Dictionary<Guid, LiveGroup<TEntity>>> LiveGroupsAsync<TEntity>(
        NocturneDbContext ctx, Guid[] ids, CancellationToken ct)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged, IWriterStamped
    {
        var byId = new Dictionary<Guid, LiveGroup<TEntity>>();
        if (ids.Length == 0 || TableOf<TEntity>() is not { } table)
            return byId;

        foreach (var group in (await LiveMembersAsync(ctx, table, ids, ct)).Values.Distinct())
        {
            if (group.Primary is not { } primary)
                continue;

            var served = new LiveGroup<TEntity>(primary, group.Identity, [.. group.Members.Where(r => r != primary)]);
            byId[primary.Id] = served;
            byId[group.Identity.Id] = served;
        }

        return byId;
    }

    /// <summary>
    /// The live members of the duplicate group of each of <paramref name="ids"/> that has two or more, with
    /// the identity it is served under and its primary when that is live, keyed by every live member. A row
    /// v1 and v3 never serve (<see cref="DeduplicatedTable{T}.NeverServed"/>) is not a member here.
    /// </summary>
    /// <remarks>
    /// A long list is planned for its values (<see cref="ArrayFilterPlans.LookUpPlannedForAsync"/>). The members
    /// can be long enough where <paramref name="ids"/> are not, since every group has two or more.
    /// </remarks>
    private static Task<Dictionary<Guid, LiveMembers<TEntity>>> LiveMembersAsync<TEntity>(
        NocturneDbContext ctx, DeduplicatedTable<TEntity> table, Guid[] ids, CancellationToken ct)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged, IWriterStamped =>
        ctx.LookUpPlannedForAsync(ids.Length, token => ReadLiveMembersAsync(ctx, table, ids, token), ct);

    private static async Task<Dictionary<Guid, LiveMembers<TEntity>>> ReadLiveMembersAsync<TEntity>(
        NocturneDbContext ctx, DeduplicatedTable<TEntity> table, Guid[] ids, CancellationToken ct)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged, IWriterStamped
    {
        var byId = new Dictionary<Guid, LiveMembers<TEntity>>();
        var links = await DuplicateGroupPrimaries.GroupLinksAsync(ctx, table.RecordType, ids, ct);
        var groups = links.GroupBy(l => l.CanonicalId).Where(g => g.Count() > 1).ToList();
        if (groups.Count == 0)
            return byId;

        Guid[] memberIds = [.. groups.SelectMany(g => g.Select(l => l.RecordId)).Distinct()];
        var live = await ctx.LookUpPlannedForAsync(memberIds.Length, token => ctx.Set<TEntity>().AsNoTracking()
            .Where(e => memberIds.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, token), ct);
        if (table.NeverServed is { } neverServed)
            live = live.Where(row => !neverServed(row.Value)).ToDictionary();

        foreach (var group in groups)
        {
            var members = group.Where(l => live.ContainsKey(l.RecordId)).ToList();
            if (members.Count < 2
                || IdentityOf(members.Select(l => (l.RecordId, table.Arrived(live[l.RecordId]), l.IsPrimary))) is not { } identity)
                continue;

            var found = new LiveMembers<TEntity>(
                [.. members.Select(l => live[l.RecordId])],
                live[identity],
                members.Where(l => l.IsPrimary).Select(l => live[l.RecordId]).FirstOrDefault());
            foreach (var member in found.Members)
                byId[member.Id] = found;
        }

        return byId;
    }
}
