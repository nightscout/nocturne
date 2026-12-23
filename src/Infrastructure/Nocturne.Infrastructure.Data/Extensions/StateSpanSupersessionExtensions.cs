using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Keeps supersession true when a span is removed (soft-deleted or purged), arrives outside the upsert
/// (restored, or written by a replace), or is written over (<see cref="StateSpanSettlement"/>): an open
/// span of an exclusive category ends at its first live successor (<see cref="StateSpanSuccession"/>).
/// </summary>
/// <remarks>
/// Supersession ends only an open span, so the end it gave is told apart by the pointer and the
/// superseder's start, with no record of the span's own end. Only such an end, or an open span, is
/// moved; an end an uploader, a fold or a person gave never is. The foreign key's <c>SetNull</c> ran as
/// a referential trigger, which ignores Row Level Security, so neither a removal nor an arrival is narrowed by the caller's
/// 24 hour history clamp: a span the clamp hides would be left ended by a removed span, or open beside
/// an arrived one, and its successor may be hidden too. The clamp is lifted
/// (<see cref="HistoryClampLiftExtensions"/>) for reads that only decide the writes, and for the
/// writes, which set the end, the pointer and the row's update stamp, the stamp so that a history
/// client is sent the changed row. Both write by statement and track nothing.
/// </remarks>
internal static class StateSpanSupersessionExtensions
{
    /// <summary>What a span was written with.</summary>
    internal readonly record struct WrittenEnd(DateTime? End, Guid? SupersededById, bool ReopenedIntoWindow, DateTime StampedAt);

    /// <summary>Why the spans <see cref="ReopenSupersededAsync"/> releases from no longer end them.</summary>
    public enum ReleaseCause
    {
        /// <summary>
        /// They are written again straight after, which settles their supersession anew: a write moved them
        /// (<see cref="StateSpanSettlement.Moved"/>), or the pump-suspension rebuild reset them to fold their records again.
        /// </summary>
        Rewritten,

        /// <summary>They were soft-deleted.</summary>
        Deleted,

        /// <summary>
        /// They are being purged, which takes the pointer of every span that names one.
        /// </summary>
        Purged,

        /// <summary>
        /// They are being purged and their source written again straight after: a live span they ended is
        /// released as for <see cref="Rewritten"/>.
        /// </summary>
        Replaced,
    }

    /// <summary>
    /// Undoes what <paramref name="removedIds"/> did to the other spans they superseded. A live span
    /// whose end is its superseder's start is reopened and ended at its next live successor other than
    /// a removed one, if it has one, or, when <paramref name="cause"/> is <see cref="ReleaseCause.Deleted"/> or
    /// <see cref="ReleaseCause.Purged"/> and its superseder had an end of its own
    /// (<see cref="StateSpanSuccession.RemovedSupersederEnd"/>), at that end if no successor starts
    /// before it. A copy of one event it would leave open while the group's shown copy is ended keeps its end
    /// (<see cref="HoldReleasedCopiesAsync"/>). A span whose end is another loses only
    /// <see cref="StateSpanEntity.SupersededById"/>. A soft-deleted span they ended loses that end and its
    /// pointer, whatever the cause: once its superseder has moved or gone, a restore could no longer tell the
    /// end from the span's own, and the restore settles an open span anew. A
    /// soft delete calls it once every row is stamped, a purge before its rows go, while the superseders'
    /// starts can still be read.
    /// </summary>
    /// <param name="ctx">The context the spans are released through.</param>
    /// <param name="removedIds">The spans that no longer end what they ended.</param>
    /// <param name="cause">Why they no longer do.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>What each span written was written with, by id.</returns>
    public static async Task<IReadOnlyDictionary<Guid, WrittenEnd>> ReopenSupersededAsync(
        this NocturneDbContext ctx, IReadOnlyCollection<Guid> removedIds, ReleaseCause cause, CancellationToken ct)
    {
        if (removedIds.Count == 0)
            return new Dictionary<Guid, WrittenEnd>();

        var removed = removedIds.ToHashSet();
        var rowIds = removed.ToArray();
        var ids = rowIds.Select(id => (Guid?)id).ToArray();
        return await ctx.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                await ctx.PlanForEachArrayAsync(ids.Length, token);
                var superseded = await ctx.StateSpans.IncludingDeleted().AsNoTracking()
                    .Where(s => ids.Contains(s.SupersededById) && !rowIds.Contains(s.Id))
                    .Join(
                        ctx.StateSpans.IncludingDeleted(),
                        s => s.SupersededById,
                        d => (Guid?)d.Id,
                        (s, d) => new { Span = s, Superseder = d })
                    .ToListAsync(token);
                if (superseded.Count == 0)
                    return (IReadOnlyDictionary<Guid, WrittenEnd>)new Dictionary<Guid, WrittenEnd>();

                var touchedAt = ctx.NowAtStoredPrecision();
                var kept = superseded
                    .Where(r => r.Span.DeletedAt == null && !StateSpanSuccession.EndsAtSuperseder(r.Span, r.Superseder.StartTimestamp))
                    .Select(r => r.Span)
                    .ToList();
                var deletedReopened = superseded
                    .Where(r => r.Span.DeletedAt != null && StateSpanSuccession.EndsAtSuperseder(r.Span, r.Superseder.StartTimestamp))
                    .Select(r => r.Span)
                    .ToList();
                var cleared = new Dictionary<Guid, DateTime>();
                var nextGroup = 0;
                await ClearAsync(kept, s => s.SetProperty(e => e.SupersededById, (Guid?)null));
                HashSet<Guid> marked = [.. deletedReopened.Where(s => WithheldSpanSources.ReopenedIntoWindow(ctx, s, end: null)).Select(s => s.Id)];
                await ClearAsync(deletedReopened, s => s
                    .SetProperty(e => e.EndTimestamp, (DateTime?)null)
                    .SetProperty(e => e.SupersededById, (Guid?)null)
                    .SetProperty(e => e.ReopenedIntoWindow, e => marked.Contains(e.Id)));
                var reopening = superseded
                    .Where(r => r.Span.DeletedAt == null && StateSpanSuccession.EndsAtSuperseder(r.Span, r.Superseder.StartTimestamp))
                    .ToList();
                Dictionary<Guid, DateTime?> endsBy = [];
                if (cause is ReleaseCause.Deleted or ReleaseCause.Purged)
                {
                    var lines = reopening
                        .Where(r => StateSpanSuccessionRule.LineScoped(r.Superseder.Category))
                        .ToList();
                    var chain = await SupersederChainsAsync(ctx, lines.Select(r => r.Superseder), removed, token);
                    endsBy = lines.ToDictionary(
                        r => r.Span.Id, r => StateSpanSuccession.RemovedSupersederEnd(r.Superseder, chain, removed));
                }

                List<StateSpanEntity> released = [.. reopening.Select(r => r.Span)];
                var written = await EndAtSuccessorsAsync(
                    ctx, released, s => !removed.Contains(s.Id), writeUnchanged: true, touchedAt, endsBy,
                    firstGroup: nextGroup, token);
                foreach (var span in kept)
                    written[span.Id] = new WrittenEnd(span.EndTimestamp, null, span.ReopenedIntoWindow, cleared[span.Id]);
                foreach (var span in deletedReopened)
                    written[span.Id] = new WrittenEnd(null, null, marked.Contains(span.Id), cleared[span.Id]);
                await HoldReleasedCopiesAsync(ctx, released, removed, written, token);
                return written;

                async Task ClearAsync(
                    List<StateSpanEntity> spans,
                    Action<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<StateSpanEntity>> set)
                {
                    if (spans.Count == 0)
                        return;

                    foreach (var (targets, stamp) in NocturneDbContext.StampGroups(
                        spans.Select(s => s.Id).Order(), touchedAt, nextGroup))
                    {
                        nextGroup++;
                        await ctx.StateSpans.IncludingDeleted().Where(s => targets.Contains(s.Id)).ExecuteUpdateAsync(
                            s =>
                            {
                                set(s);
                                s.SetProperty(e => e.UpdatedAt, stamp).SetProperty(e => e.SysUpdatedAt, stamp);
                            },
                            token);
                        foreach (var id in targets)
                            cleared[id] = stamp;
                    }
                }
            },
            ct);
    }

    /// <summary>
    /// Gives each of <paramref name="released"/>, the live spans the release wrote, as stored before it, that
    /// <paramref name="written"/> leaves open its stored end back, with no pointer, while the shown copy of its
    /// group, other than a <paramref name="removed"/> span, holds it as the release and the caller's pending
    /// writes leave that copy (<see cref="HoldsEnd"/>), and corrects its entry in <paramref name="written"/>. A
    /// span the caller writes an end or pointer of itself reads as the caller leaves it, as
    /// <see cref="TakeReleased(NocturneDbContext, IReadOnlyDictionary{Guid, WrittenEnd})"/> does.
    /// </summary>
    /// <remarks>
    /// A shown copy is not held by a hidden copy whose own end arrived after the span that superseded both, so
    /// the release reopens it. Runs inside the release's lift, as the copies it writes may be ones the caller's
    /// clamp hides.
    /// </remarks>
    private static async Task HoldReleasedCopiesAsync(
        NocturneDbContext ctx, IReadOnlyList<StateSpanEntity> released, IReadOnlySet<Guid> removed,
        Dictionary<Guid, WrittenEnd> written, CancellationToken ct)
    {
        var pending = ctx.ChangeTracker.Entries<StateSpanEntity>()
            .Where(e => e.Property(s => s.EndTimestamp).IsModified || e.Property(s => s.SupersededById).IsModified)
            .ToDictionary(e => e.Entity.Id, e => e.Entity.EndTimestamp);
        List<StateSpanEntity> open = [.. released.Where(s => EndAfter(s) is null)];
        if (open.Count == 0)
            return;

        var groups = await CopyGroupsAsync(ctx, [.. open.Select(s => s.Id)], track: false, ct);
        List<StateSpanEntity> held = [.. open.Where(copy => groups.Of(copy.Id)
            .Any(s => !removed.Contains(s.Id) && HoldsEnd(s, EndAfter(s), copy)))];
        if (held.Count == 0)
            return;

        Guid[] ids = [.. held.Select(s => s.Id)];
        DateTime?[] ends = [.. held.Select(s => s.EndTimestamp)];
        bool[] marks = [.. held.Select(s => s.ReopenedIntoWindow)];
        await ctx.StateSpans.Where(s => ids.Contains(s.Id)).ExecuteUpdateAsync(
            s => s
                .SetProperty(e => e.EndTimestamp, e => ends[Array.IndexOf(ids, e.Id)])
                .SetProperty(e => e.SupersededById, (Guid?)null)
                .SetProperty(e => e.ReopenedIntoWindow, e => marks[Array.IndexOf(ids, e.Id)]),
            ct);
        foreach (var span in held)
        {
            written[span.Id] = written[span.Id] with
            {
                End = span.EndTimestamp,
                SupersededById = null,
                ReopenedIntoWindow = span.ReopenedIntoWindow,
            };
        }

        DateTime? EndAfter(StateSpanEntity span) =>
            pending.TryGetValue(span.Id, out var end) ? end
            : written.TryGetValue(span.Id, out var w) ? w.End
            : span.EndTimestamp;
    }

    /// <summary>
    /// Ends at its first live successor each open or superseded span whose first successor
    /// <paramref name="arrivedIds"/> may now be: those starting before an arrived span of their
    /// category (in PumpMode, of their line) that are open or ended after its start, and, unless
    /// <paramref name="asGiven"/>, the arrived spans themselves.
    /// </summary>
    /// <param name="ctx">The context the spans arrived through.</param>
    /// <param name="arrivedIds">Spans restored, or written as given.</param>
    /// <param name="asGiven">Whether the arrived spans keep the ends they were written with.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>What each span written was written with, by id.</returns>
    public static async Task<IReadOnlyDictionary<Guid, WrittenEnd>> SupersedeByArrivedAsync(
        this NocturneDbContext ctx, IReadOnlyCollection<Guid> arrivedIds, bool asGiven, CancellationToken ct)
    {
        if (arrivedIds.Count == 0)
            return new Dictionary<Guid, WrittenEnd>();

        var ids = arrivedIds.ToArray();
        return await ctx.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                await ctx.PlanForEachArrayAsync(ids.Length, token);
                var arrived = (await ctx.StateSpans.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(token))
                    .Where(s => StateSpanSuccession.ExclusiveCategories.Contains(s.Category))
                    .ToList();
                if (arrived.Count == 0)
                    return (IReadOnlyDictionary<Guid, WrittenEnd>)new Dictionary<Guid, WrittenEnd>();

                var spans = await OverlappingAsync(ctx, arrived, token);
                var arrivedIdSet = arrived.Select(s => s.Id).ToHashSet();
                if (!asGiven)
                {
                    foreach (var span in arrived)
                        spans.TryAdd(span.Id, span);
                }

                var superseders = await ctx.SupersedersAsync(spans.Values, token);
                var movable = spans.Values
                    .Where(s => !(asGiven && arrivedIdSet.Contains(s.Id)))
                    .Where(s => StateSpanSuccession.IsMovable(s, superseders))
                    .ToList();
                return await EndAtSuccessorsAsync(
                    ctx, movable, _ => true, writeUnchanged: false, ctx.NowAtStoredPrecision(), endsBy: null,
                    firstGroup: 0, token);
            },
            ct);
    }

    /// <summary>
    /// The span each of <paramref name="superseders"/> names, and in turn the span each one of those that
    /// is also in <paramref name="removed"/> names, live or not, as stored, by its id: what
    /// <see cref="StateSpanSuccession.RemovedSupersederEnd"/> follows.
    /// </summary>
    /// <remarks>
    /// One recursive statement on PostgreSQL, stepping by primary key through <c>superseded_by_id</c>: a
    /// step joined on <c>end_timestamp</c>, which no index covers, is quadratic in the length of the chain.
    /// The lateral step with <c>OFFSET 0</c> pins a nested loop of primary key lookups: on a table with no
    /// statistics the planner expects a few rows and hashes the whole table once per link instead.
    /// Its <paramref name="removed"/> array is as long as the data at most, which
    /// <see cref="ReopenSupersededAsync"/> plans for in the transaction this runs in. Elsewhere it reads one
    /// link per query.
    /// </remarks>
    private static async Task<Dictionary<Guid, StateSpanEntity>> SupersederChainsAsync(
        NocturneDbContext ctx, IEnumerable<StateSpanEntity> superseders, IReadOnlySet<Guid> removed, CancellationToken ct)
    {
        if (!ctx.Database.IsNpgsql())
        {
            var chain = new Dictionary<Guid, StateSpanEntity>();
            List<StateSpanEntity> next = [.. superseders];
            while (next.Count > 0)
            {
                var found = await ctx.SupersedersAsync(
                    next.Where(s => s.SupersededById is { } by && !chain.ContainsKey(by)), ct);
                foreach (var (id, span) in found)
                    chain[id] = span;
                next = [.. found.Values.Where(s => removed.Contains(s.Id))];
            }

            return chain;
        }

        var seeds = superseders.Select(s => s.SupersededById).OfType<Guid>().Distinct().ToArray();
        if (seeds.Length == 0)
            return [];

        var removedIds = removed.ToArray();
        var tenant = ctx.TenantId;
        return await ctx.StateSpans.FromSql($"""
            SELECT * FROM state_spans WHERE tenant_id = {tenant} AND id IN (
                WITH RECURSIVE chain AS (
                    SELECT s.id, s.superseded_by_id FROM state_spans s
                    WHERE s.tenant_id = {tenant} AND s.id = ANY({seeds})
                    UNION
                    SELECT s.id, s.superseded_by_id FROM chain c
                    JOIN LATERAL (
                        SELECT x.id, x.superseded_by_id FROM state_spans x
                        WHERE x.tenant_id = {tenant} AND x.id = c.superseded_by_id OFFSET 0) s ON true
                    WHERE c.id = ANY({removedIds}))
                SELECT id FROM chain)
            """)
            .IncludingDeleted().AsNoTracking()
            .ToDictionaryAsync(s => s.Id, ct);
    }

    /// <summary>The span each of <paramref name="spans"/> names as its superseder, live or not, as stored, by its id.</summary>
    public static async Task<Dictionary<Guid, StateSpanEntity>> SupersedersAsync(
        this NocturneDbContext ctx, IEnumerable<StateSpanEntity> spans, CancellationToken ct)
    {
        var pointers = spans.Select(s => s.SupersededById).OfType<Guid>().Distinct().ToArray();
        return pointers.Length == 0
            ? []
            : await ctx.StateSpans.IncludingDeleted().AsNoTracking()
                .Where(s => pointers.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);
    }

    /// <summary>
    /// The end supersession gave <paramref name="span"/>, the start of the span it names, when its end
    /// is that; null for an uploaded end or none.
    /// </summary>
    public static DateTime? SupersededEnd(StateSpanEntity span, IReadOnlyDictionary<Guid, StateSpanEntity> superseders) =>
        SupersededEnd(span, span.SupersededById is { } by ? superseders.GetValueOrDefault(by) : null);

    /// <inheritdoc cref="SupersededEnd(StateSpanEntity, IReadOnlyDictionary{Guid, StateSpanEntity})"/>
    /// <param name="span">The span.</param>
    /// <param name="superseder">The span it names, as stored, or null.</param>
    public static DateTime? SupersededEnd(StateSpanEntity span, StateSpanEntity? superseder) =>
        superseder is not null && span.SupersededById == superseder.Id && superseder.StartTimestamp == span.EndTimestamp
            ? superseder.StartTimestamp
            : null;

    /// <summary>
    /// Gives the tracked <paramref name="spans"/> the ends <see cref="SupersedeByArrivedAsync"/> wrote
    /// to them, as their stored values, so that what is answered is what is stored.
    /// </summary>
    public static void AcceptWrittenEnds(
        this NocturneDbContext ctx, IReadOnlyDictionary<Guid, WrittenEnd> written, IEnumerable<StateSpanEntity> spans)
    {
        foreach (var span in spans)
        {
            if (written.TryGetValue(span.Id, out var end))
                Accept(ctx.Entry(span), end);
        }
    }

    /// <summary>
    /// Ends the copies of one event, linked into one duplicate group, together. Each open copy of the group of
    /// one of <paramref name="ending"/>, a match of it as the linker matches (<see cref="DuplicateMatching.CriteriaMatch"/>)
    /// and started no later than it, takes its end, tracked for the save. Each of <paramref name="reopened"/>, a
    /// span written open again, keeps its stored end while the shown copy of its group holds it
    /// (<see cref="HoldsEnd"/>), whether or not the caller's history clamp hides either, unless it now starts
    /// after that end.
    /// </summary>
    /// <remarks>
    /// Copies of one event from two sources that start at one instant do not end each other, and a fold or an
    /// edit reads, ends and reopens only the shown copy. A hidden copy left open would be the one
    /// <see cref="DuplicateReconciler.RepairStateSpanPrimariesAsync"/> shows next, since
    /// an open copy wins the group. A copy that started later is not reached: it can still be running, as Loop's
    /// device status copy of an override is when the treatment copy before it ends. A reopened copy keeps its
    /// end without the pointer the upload dropped: an upload opens a superseded end only when the span that
    /// gave it no longer does (<see cref="StateSpanSettlement.EndTaken"/>).
    /// </remarks>
    /// <returns>The ids of the copies that now end nothing (<see cref="StateSpanSuccession.EndsNothing"/>).</returns>
    public static async Task<List<Guid>> EndCopiesTogetherAsync(
        this NocturneDbContext ctx, IReadOnlyList<StateSpanEntity> ending, IReadOnlyList<StateSpanEntity> reopened,
        CancellationToken ct)
    {
        var groups = await CopyGroupsAsync(
            ctx, [.. ending.Select(s => s.Id), .. reopened.Select(s => s.Id)], track: true, ct);
        var tracked = ctx.ChangeTracker.Entries<StateSpanEntity>()
            .Select(e => e.Entity)
            .ToHashSet(ReferenceEqualityComparer.Instance);
        var endingIds = ending.Select(s => s.Id).ToHashSet();
        var endingNothing = new List<Guid>();
        foreach (var copy in groups.Members.Values.Where(s => tracked.Contains(s) && s.EndTimestamp is null))
        {
            copy.EndTimestamp = groups.Of(copy.Id)
                .Where(s => endingIds.Contains(s.Id) && OfOneEvent(s, copy))
                .Min(s => s.EndTimestamp);
            if (StateSpanSuccession.EndsNothing(copy))
                endingNothing.Add(copy.Id);
        }

        foreach (var copy in reopened.Where(s => s.EndTimestamp is null))
        {
            if (!groups.Of(copy.Id).Any(s => HoldsEnd(s, s.EndTimestamp, copy)))
                continue;

            var end = ctx.Entry(copy).Property(s => s.EndTimestamp);
            if (end.OriginalValue >= copy.StartTimestamp)
                end.CurrentValue = end.OriginalValue;
        }

        return endingNothing;
    }

    /// <summary>
    /// Whether <paramref name="shown"/>, read as ending at <paramref name="shownEnd"/>, keeps
    /// <paramref name="copy"/>, a copy of its group written open, at its stored end: it is the group's shown
    /// copy, reads ended, and is a match of the copy that started no earlier (<see cref="OfOneEvent"/>).
    /// <see cref="EndCopiesTogetherAsync"/> gives the reason.
    /// </summary>
    private static bool HoldsEnd(StateSpanEntity shown, DateTime? shownEnd, StateSpanEntity copy) =>
        !shown.IsDuplicate && shownEnd is not null && OfOneEvent(shown, copy);

    /// <summary>
    /// Whether <paramref name="mate"/> is a match of <paramref name="copy"/> as the linker matches
    /// (<see cref="DuplicateMatching.CriteriaMatch"/>) that started no earlier.
    /// </summary>
    private static bool OfOneEvent(StateSpanEntity mate, StateSpanEntity copy) =>
        mate.StartTimestamp >= copy.StartTimestamp
        && DuplicateMatching.CriteriaMatch(
            RecordType.StateSpan, MatchCriteriaMapper.From(mate), MatchCriteriaMapper.From(copy));

    /// <summary>The live members of duplicate groups, by id, and the group each is in.</summary>
    private sealed class CopyGroups(
        IReadOnlyList<GroupLink> links, Dictionary<Guid, StateSpanEntity> members)
    {
        private readonly ILookup<Guid, StateSpanEntity> _groups = links
            .Where(l => members.ContainsKey(l.RecordId))
            .ToLookup(l => l.CanonicalId, l => members[l.RecordId]);

        private readonly Dictionary<Guid, Guid> _groupOf = links.ToDictionary(l => l.RecordId, l => l.CanonicalId);

        public IReadOnlyDictionary<Guid, StateSpanEntity> Members => members;

        /// <summary>The live members of the group <paramref name="id"/> is in, itself included.</summary>
        public IEnumerable<StateSpanEntity> Of(Guid id) =>
            _groupOf.TryGetValue(id, out var canonicalId) ? _groups[canonicalId] : [];
    }

    /// <summary>
    /// The live members of the duplicate groups <paramref name="ids"/> are linked into. When
    /// <paramref name="track"/>, those the caller's history clamp shows are read tracked, and the rest come from
    /// <see cref="HiddenMembersAsync"/>; otherwise every one does.
    /// </summary>
    private static async Task<CopyGroups> CopyGroupsAsync(
        NocturneDbContext ctx, Guid[] ids, bool track, CancellationToken ct)
    {
        await ctx.PlanForEachArrayAsync(ids.Length, ct);
        var links = await DuplicateGroupPrimaries.GroupLinksAsync(ctx, RecordType.StateSpan, ids, ct);
        Guid[] linked = [.. links.Select(l => l.RecordId).Distinct()];
        var members = track && linked.Length != 0
            ? await ctx.StateSpans.Where(s => linked.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct)
            : [];
        foreach (var member in await HiddenMembersAsync(ctx, [.. linked.Where(id => !members.ContainsKey(id))], ct))
            members[member.Id] = member;
        return new CopyGroups(links, members);
    }

    /// <summary>
    /// The live spans of <paramref name="ids"/>, read untracked with the caller's history clamp lifted
    /// (<see cref="HistoryClampLiftExtensions"/>), or the span the context tracks for one. They only decide
    /// whether a copy written open keeps its end, and are neither written nor answered.
    /// </summary>
    private static async Task<List<StateSpanEntity>> HiddenMembersAsync(
        NocturneDbContext ctx, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0)
            return [];

        var hidden = await ctx.WriteWithHistoryClampLiftedAsync(token => ctx.StateSpans.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .ToListAsync(token), ct);
        var tracked = ctx.ChangeTracker.Entries<StateSpanEntity>().ToDictionary(e => e.Entity.Id, e => e.Entity);
        return [.. hidden.Select(s => tracked.GetValueOrDefault(s.Id) ?? s)];
    }

    /// <summary>
    /// Settles each tracked span <see cref="ReopenSupersededAsync"/> wrote with what it wrote
    /// (<see cref="StateSpanSettlement.SaveAsync"/> gives the rule).
    /// </summary>
    public static void TakeReleased(this NocturneDbContext ctx, IReadOnlyDictionary<Guid, WrittenEnd> released)
    {
        foreach (var entry in ctx.ChangeTracker.Entries<StateSpanEntity>().ToList())
        {
            if (released.TryGetValue(entry.Entity.Id, out var end))
                TakeReleased(entry, end);
        }
    }

    private static void TakeReleased(EntityEntry<StateSpanEntity> entry, WrittenEnd released)
    {
        var end = entry.Property(e => e.EndTimestamp);
        var pointer = entry.Property(e => e.SupersededById);
        Set(entry.Property(e => e.ReopenedIntoWindow), released.ReopenedIntoWindow);
        if (end.IsModified || pointer.IsModified)
        {
            Stored(end, released.End);
            Stored(pointer, released.SupersededById);
            // The save stamps a span it writes; one it no longer writes keeps the release's stamp.
            if (entry.Properties.Any(p => p.IsModified))
                return;
        }

        Accept(entry, released);

        static void Stored<T>(PropertyEntry<StateSpanEntity, T> property, T value)
        {
            property.OriginalValue = value;
            property.IsModified = !EqualityComparer<T>.Default.Equals(property.CurrentValue, value);
        }
    }

    private static void Accept(EntityEntry<StateSpanEntity> entry, WrittenEnd written)
    {
        Set(entry.Property(e => e.EndTimestamp), written.End);
        Set(entry.Property(e => e.SupersededById), written.SupersededById);
        Set(entry.Property(e => e.ReopenedIntoWindow), written.ReopenedIntoWindow);
        Set(entry.Property(e => e.UpdatedAt), written.StampedAt);
        Set(entry.Property(e => e.SysUpdatedAt), written.StampedAt);
    }

    private static void Set<T>(PropertyEntry<StateSpanEntity, T> property, T value)
    {
        property.CurrentValue = value;
        property.OriginalValue = value;
        property.IsModified = false;
    }

    /// <summary>
    /// The live spans that start before an arrived span of their line (<see cref="StateSpanSuccession.Key"/>)
    /// and are open or end after its start, by id: one read per category of the time the arrived spans
    /// cover, matched to each line's arrived starts in memory.
    /// </summary>
    private static async Task<Dictionary<Guid, StateSpanEntity>> OverlappingAsync(
        NocturneDbContext ctx, IReadOnlyList<StateSpanEntity> arrived, CancellationToken ct)
    {
        var found = new Dictionary<Guid, StateSpanEntity>();
        foreach (var category in arrived.GroupBy(s => s.Category))
        {
            var reaches = StateSpanSuccession.Reaches(category);
            var earliest = category.Min(s => s.StartTimestamp);
            var latest = category.Max(s => s.StartTimestamp);
            var name = category.Key;
            var spans = ctx.StateSpans.AsNoTracking()
                .Where(s => s.Category == name)
                .OverlapsWindow(
                    s => s.StartTimestamp, s => s.EndTimestamp, earliest, latest, OverlapEdges.BothExcluded);
            await foreach (var span in spans.AsAsyncEnumerable().WithCancellation(ct))
            {
                if (reaches(span))
                    found.TryAdd(span.Id, span);
            }
        }

        return found;
    }

    /// <summary>
    /// Writes each of <paramref name="spans"/> ended at its first live <paramref name="eligible"/>
    /// successor, or open when it has none, and no later than its end in <paramref name="endsBy"/>, if
    /// any: every one when <paramref name="writeUnchanged"/>, else only those whose end or pointer moves.
    /// One statement writes every end.
    /// </summary>
    /// <returns>What each span written was written with, by id.</returns>
    private static async Task<Dictionary<Guid, WrittenEnd>> EndAtSuccessorsAsync(
        NocturneDbContext ctx, IReadOnlyList<StateSpanEntity> spans, Func<StateSpanEntity, bool> eligible,
        bool writeUnchanged, DateTime touchedAt, IReadOnlyDictionary<Guid, DateTime?>? endsBy, int firstGroup,
        CancellationToken ct)
    {
        var successors = await SuccessorsAsync(ctx, spans, eligible, ct);
        var moves = spans
            .Select(s => (Span: s, s.Id, Was: (s.EndTimestamp, s.SupersededById),
                Target: EndAtMillisecond(StateSpanSuccession.EndAt(
                    successors.GetValueOrDefault(s.Id), endsBy?.GetValueOrDefault(s.Id)))))
            .Where(s => writeUnchanged || s.Target != s.Was)
            .Select(s => (s.Id, s.Target, Marked: WithheldSpanSources.ReopenedIntoWindow(ctx, s.Span, s.Target.Item1)))
            .ToList();
        if (moves.Count == 0)
            return [];

        await ctx.PlanForEachArrayAsync(moves.Count, ct);
        Dictionary<Guid, WrittenEnd> written = [];
        foreach (var (group, stamp) in NocturneDbContext.StampGroups(moves.OrderBy(m => m.Id), touchedAt, firstGroup))
        {
            Guid[] ids = [.. group.Select(m => m.Id)];
            DateTime?[] ends = [.. group.Select(m => m.Target.Item1)];
            Guid?[] pointers = [.. group.Select(m => m.Target.Item2)];
            bool[] marks = [.. group.Select(m => m.Marked)];
            await ctx.StateSpans.Where(s => ids.Contains(s.Id)).ExecuteUpdateAsync(
                s => s
                    .SetProperty(e => e.EndTimestamp, e => ends[Array.IndexOf(ids, e.Id)])
                    .SetProperty(e => e.SupersededById, e => pointers[Array.IndexOf(ids, e.Id)])
                    .SetProperty(e => e.ReopenedIntoWindow, e => marks[Array.IndexOf(ids, e.Id)])
                    .SetProperty(e => e.UpdatedAt, stamp)
                    .SetProperty(e => e.SysUpdatedAt, stamp),
                ct);
            foreach (var m in group)
                written[m.Id] = new WrittenEnd(m.Target.Item1, m.Target.Item2, m.Marked, stamp);
        }

        return written;
    }

    /// <summary>
    /// <paramref name="target"/> with its end as a save stores it, for <see cref="EndAtSuccessorsAsync"/>,
    /// whose update skips the save.
    /// </summary>
    private static (DateTime? End, Guid? SupersededById) EndAtMillisecond((DateTime? End, Guid? SupersededById) target) =>
        (target.End is { } end ? RecordTime.AtMillisecond(end) : null, target.SupersededById);

    /// <summary>
    /// The first live <paramref name="eligible"/> successor of each of <paramref name="spans"/> that has
    /// one, by span id.
    /// </summary>
    private static async Task<Dictionary<Guid, StateSpanEntity>> SuccessorsAsync(
        NocturneDbContext ctx, IReadOnlyList<StateSpanEntity> spans, Func<StateSpanEntity, bool> eligible,
        CancellationToken ct)
    {
        var exclusive = spans.Where(s => StateSpanSuccession.ExclusiveCategories.Contains(s.Category)).ToList();
        var found = new Dictionary<Guid, StateSpanEntity>();
        if (exclusive.Count == 0)
            return found;

        var candidates = await StateSpanSuccession.LoadCandidatesAsync(
            ctx,
            [.. exclusive.Select(s => StateSpanSuccession.Key(s.Category, s.State, s.StartTimestamp)).Distinct()],
            ct);
        foreach (var span in exclusive)
        {
            var successor = await StateSpanSuccession.FirstStoredAsync(
                ctx,
                span,
                MapperHelpers.DeserializeJson<Dictionary<string, object>>(span.MetadataJson),
                candidates[StateSpanSuccession.Key(span.Category, span.State, span.StartTimestamp)],
                eligible,
                ct);
            if (successor is not null)
                found[span.Id] = successor;
        }

        return found;
    }
}
