using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using static Nocturne.Infrastructure.Data.Services.Deduplication.DuplicateMatching;

namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>
/// Links each newly written record into the duplicate group of a matching record from the same event,
/// or into a group of its own, in the transaction that flags the new duplicates
/// (<see cref="DuplicateGroupPrimaries.FlagInsertedLinksAsync"/>).
/// </summary>
public sealed class DuplicateLinker(INocturneDbContextFactory contexts, ILogger<DuplicateLinker> logger) : IDuplicateLinker
{
    /// <inheritdoc />
    public async Task<DeduplicationBatchResult> DeduplicateBatchAsync(
        RecordType recordType,
        IReadOnlyList<DeduplicationInput> records,
        CancellationToken ct = default)
    {
        if (records.Count == 0)
            return new DeduplicationBatchResult(0, 0, 0, 0);

        var started = new HashSet<Guid>();

        // Small batches go straight through; only large backfill batches pay the sort.
        if (records.Count <= DedupChunkSize)
            return await DeduplicateChunkAsync(recordType, records, started, ct);

        // Sort by event time and process in chunks so each chunk's matching-window query
        // spans only a narrow range. Chunks run in time order and each is persisted before
        // the next, so a record at a chunk boundary still matches its neighbour in the
        // adjacent chunk through the freshly-written rows the next window query re-reads
        // (the +/-MatchingWindow expansion covers the seam); DuplicateReconciler.ReconcileNewLinksAsync collapses
        // any residual cross-chunk pair idempotently.
        var processed = 0;
        var groupsCreated = 0;
        var recordsLinked = 0;
        var duplicateGroups = 0;
        var hidden = new HashSet<Guid>();
        var promoted = new HashSet<Guid>();
        var joined = new List<Guid>();
        var streamPromoted = new HashSet<Guid>();

        foreach (var chunk in TimeOrderedChunks(records, r => r.Mills))
        {
            var result = await DeduplicateChunkAsync(recordType, chunk, started, ct);
            processed += result.Processed;
            groupsCreated += result.GroupsCreated;
            recordsLinked += result.RecordsLinked;
            duplicateGroups += result.DuplicateGroups;
            // A later chunk can move a primary an earlier one set.
            hidden.ExceptWith(result.Promoted);
            promoted.ExceptWith(result.Hidden);
            hidden.UnionWith(result.Hidden);
            promoted.UnionWith(result.Promoted);
            joined.AddRange(result.Joined);
            streamPromoted.UnionWith(result.StreamPromoted);
        }

        return new DeduplicationBatchResult(processed, groupsCreated, recordsLinked, duplicateGroups)
        {
            Hidden = [.. hidden],
            Promoted = [.. promoted.Except(records.Select(r => r.RecordId))],
            Joined = joined,
            StreamPromoted = [.. streamPromoted],
        };
    }

    /// <inheritdoc />
    public async Task<DeduplicationBatchResult> RelinkAsync(
        RecordType recordType,
        IReadOnlyList<DeduplicationInput> records,
        CancellationToken ct = default)
    {
        if (records.Count == 0)
            return new DeduplicationBatchResult(0, 0, 0, 0);

        await using var db = await contexts.CreateAsync(ct);
        return await LinkedRecordTypes.UnderWriteLockAsync(db, async token =>
        {
            await db.PlanForEachArrayAsync(records.Count, token);
            return await RelinkLockedAsync(db, recordType, records, token);
        }, ct);
    }

    /// <summary>The body of <see cref="RelinkAsync"/>, run under its write lock.</summary>
    private async Task<DeduplicationBatchResult> RelinkLockedAsync(
        NocturneDbContext db, RecordType recordType, IReadOnlyList<DeduplicationInput> records, CancellationToken ct)
    {
        var repeatable = records.Where(r => r.Criteria.RepeatableAt is not null).ToList();
        List<DeduplicationInput> others = [.. records.Except(repeatable)];
        var staying = await MatchingTheirGroupAsync(db, recordType, others, ct);
        List<DeduplicationInput> leaving =
        [
            .. others.Where(r => !staying.Contains(r.RecordId)),
            .. await NoLongerRepeatedAsync(db, recordType, repeatable, ct),
        ];
        Guid[] leavingIds = [.. leaving.Select(r => r.RecordId)];

        await DuplicateGroupPrimaries.LockGroupsOfAsync(db, recordType, leavingIds, ct);
        var before = await DuplicateGroupPrimaries.ServedGroupsAsync(db, recordType, leavingIds, ct);

        var moved = new HashSet<Guid>(leavingIds);
        moved.UnionWith(await DuplicateGroupPrimaries.LeaveGroupsAsync(db, recordType, leavingIds, ct));

        var started = new HashSet<Guid>();
        var groupsCreated = 0;
        var recordsLinked = 0;
        var duplicateGroups = 0;
        var joined = new List<Guid>();
        foreach (var chunk in TimeOrderedChunks(leaving, r => r.Mills))
        {
            var linked = await LinkChunkAsync(db, recordType, chunk, started, logger, ct);
            groupsCreated += linked.GroupsCreated;
            recordsLinked += linked.RecordsLinked;
            duplicateGroups += linked.DuplicateGroups;
            joined.AddRange(linked.Joined);
            moved.UnionWith(linked.Hidden);
            moved.UnionWith(linked.Promoted);
        }

        // Linking flags only the new copies, and a record that left a group as a copy still holds its flag.
        await DuplicateGroupPrimaries.RepairFlagsAsync(db, recordType, leavingIds, ct);

        var recordTypeStr = RecordTypeKeys.Key(recordType);
        var hidden = (await db.LinkedRecords.AsNoTracking()
                .Where(lr => lr.RecordType == recordTypeStr && !lr.IsPrimary && moved.Contains(lr.RecordId))
                .Select(lr => lr.RecordId)
                .ToListAsync(ct))
            .ToHashSet();
        return new DeduplicationBatchResult(records.Count, groupsCreated, recordsLinked, duplicateGroups)
        {
            Hidden = [.. hidden],
            Promoted = [.. moved.Except(hidden)],
            Joined = joined,
            Separated = await SeparatedAsync(db, recordType, before, ct),
        };
    }

    /// <summary><see cref="DeduplicationBatchResult.Separated"/> of the groups <paramref name="before"/> that were served.</summary>
    /// <remarks>
    /// A group with a record that was in none of them is one clients hold already, under that record's id. When the record
    /// that named an old group has joined such a one, clients still hold the old document, which stands for what it left.
    /// </remarks>
    private static async Task<IReadOnlyList<Guid>> SeparatedAsync(
        NocturneDbContext db, RecordType recordType, IReadOnlyList<GroupRows> before, CancellationToken ct)
    {
        List<GroupRows> shared = [.. before.Where(group => group.Members.Count > 1)];
        if (shared.Count == 0)
            return [];

        var members = shared.SelectMany(group => group.Members).ToHashSet();
        var held = shared.Select(group => group.Identity).ToHashSet();
        var after = await DuplicateGroupPrimaries.ServedGroupsAsync(db, recordType, [.. members], ct);
        var separated = after.Where(group => group.Members.All(members.Contains) && !group.Members.Any(held.Contains)).ToList();
        foreach (var old in shared.Where(old => after.All(group => group.Identity != old.Identity)))
        {
            if (separated.Find(group => group.Members.Any(old.Members.Contains)) is { } left)
                separated.Remove(left);
        }

        return [.. separated.Select(group => group.Primary)];
    }

    /// <summary>
    /// The records that no longer belong in their group after the source gave <paramref name="corrected"/> another time
    /// or amount: each copy that is not the dose the group is shown by any more, whichever of the two was corrected.
    /// When another source's copy shows the group, the copy that still matches it is that dose.
    /// Another source's copy stays, as it does for every source. One of <paramref name="corrected"/> without a link is
    /// among them, to be linked.
    /// </summary>
    /// <remarks>
    /// The links that stay get the new time, and are stamped as new, so that the next reconcile joins the group with that
    /// of a dose it now repeats (<see cref="DuplicateReconciler.ReconcileNewLinksAsync"/>).
    /// </remarks>
    private static async Task<List<DeduplicationInput>> NoLongerRepeatedAsync(
        NocturneDbContext db, RecordType recordType, IReadOnlyList<DeduplicationInput> corrected, CancellationToken ct)
    {
        if (corrected.Count == 0)
            return [];

        var key = RecordTypeKeys.Key(recordType);
        var links = await DuplicateGroupPrimaries.GroupLinksAsync(db, recordType, [.. corrected.Select(r => r.RecordId)], ct);
        var info = await LinkedRecordTypes.LoadRecordInfoAsync(db, recordType, [.. links.Select(l => l.RecordId)], ct);
        Guid[] members = [.. links.Select(l => l.RecordId)];
        var linkedAt = await db.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && members.Contains(lr.RecordId))
            .ToDictionaryAsync(lr => lr.RecordId, lr => lr.SourceTimestamp, ct);
        List<DeduplicationInput> leaving = [.. corrected.Where(r => !linkedAt.ContainsKey(r.RecordId))];
        var correctedIds = corrected.Select(r => r.RecordId).ToHashSet();
        var exact = AgreesExactly(recordType);
        foreach (var (group, ofSource) in links.GroupBy(l => l.CanonicalId).SelectMany(
            group => group.GroupBy(l => l.DataSource, StringComparer.OrdinalIgnoreCase), (group, ofSource) => (group, ofSource)))
        {
            if (!ofSource.Any(l => correctedIds.Contains(l.RecordId)))
                continue;

            var primary = group.Where(l => l.IsPrimary).Select(l => (Guid?)l.RecordId).FirstOrDefault();
            var shown = primary is { } id ? info.GetValueOrDefault(id) : null;
            bool IsTheDoseShown(GroupLink link) =>
                shown is not null && CriteriaMatch(recordType, shown.Criteria, info[link.RecordId].Criteria);
            long FromTheDoseShown(GroupLink link) =>
                primary is { } lead ? Math.Abs(linkedAt[lead] - info[link.RecordId].Criteria.RepeatableAt!.Value) : 0;

            var copies = ofSource
                .Where(l => info.TryGetValue(l.RecordId, out var ri) && ri is { IsDeleted: false, Criteria.RepeatableAt: not null })
                .OrderByDescending(l => l.IsPrimary).ThenByDescending(IsTheDoseShown)
                .ThenBy(FromTheDoseShown).ThenBy(l => correctedIds.Contains(l.RecordId)).ThenBy(l => l.RecordId)
                .Select(l => (Link: l, info[l.RecordId].Criteria))
                .ToList();
            if (copies.Count == 0 || copies[0].Criteria.RepeatableChanged)
                continue;

            // Of carbs, one stays as long as it is close to a record that stays, as it joined: linking
            // would only put it back.
            List<(long At, MatchCriteria Criteria)> staying = [(copies[0].Criteria.RepeatableAt!.Value, copies[0].Criteria)];
            if (!exact)
                staying.AddRange(group
                    .Where(l => info.TryGetValue(l.RecordId, out var ri) && ri is { IsDeleted: false, Criteria.RepeatableAt: null })
                    .Select(l => (linkedAt[l.RecordId], info[l.RecordId].Criteria)));
            var apart = copies.Skip(1).Where(c => !c.Criteria.RepeatableChanged).ToList();
            bool Stays(MatchCriteria copy) => exact
                ? staying.TrueForAll(s => IsRepeat(recordType, s.Criteria, copy))
                : staying.Exists(s => Math.Abs(s.At - copy.RepeatableAt!.Value) <= RepeatReachMillis(recordType, copy)
                    && CriteriaMatch(recordType, s.Criteria, copy));
            for (int next; (next = apart.FindIndex(c => Stays(c.Criteria))) >= 0; apart.RemoveAt(next))
                staying.Add((apart[next].Criteria.RepeatableAt!.Value, apart[next].Criteria));

            leaving.AddRange(apart.Select(c => new DeduplicationInput(c.Link.RecordId, c.Criteria.RepeatableAt!.Value, c.Link.DataSource, c.Criteria)));
        }

        foreach (var record in corrected.Where(r => !r.Criteria.RepeatableChanged
            && linkedAt.TryGetValue(r.RecordId, out var at) && at != r.Mills))
        {
            await db.LinkedRecords
                .Where(lr => lr.RecordType == key && lr.RecordId == record.RecordId)
                .ExecuteUpdateAsync(s => s.SetProperty(lr => lr.SourceTimestamp, record.Mills), ct);
        }

        var now = db.NowAtStoredPrecision();
        Guid[] judged = [.. correctedIds];
        await db.LinkedRecords.Where(lr => lr.RecordType == key && judged.Contains(lr.RecordId))
            .ExecuteUpdateAsync(s => s.SetProperty(lr => lr.SysCreatedAt, now), ct);

        return leaving;
    }

    /// <summary>The ids of <paramref name="records"/> that match another live record of the group they are linked into.</summary>
    private static async Task<HashSet<Guid>> MatchingTheirGroupAsync(
        NocturneDbContext db, RecordType recordType, IReadOnlyList<DeduplicationInput> records, CancellationToken ct)
    {
        var recordTypeStr = RecordTypeKeys.Key(recordType);
        Guid[] ids = [.. records.Select(r => r.RecordId)];
        var groupOf = (await db.LinkedRecords.AsNoTracking()
                .Where(lr => lr.RecordType == recordTypeStr && ids.Contains(lr.RecordId))
                .Select(lr => new { lr.RecordId, lr.CanonicalId })
                .ToListAsync(ct))
            .ToLookup(link => link.RecordId, link => link.CanonicalId);
        var members = await LinkedRecordTypes.LoadGroupMembersAsync(
            db, recordTypeStr, [.. groupOf.SelectMany(groups => groups).Distinct()],
            new Dictionary<Guid, LinkedRecordEntity>(), ct);
        var info = await LinkedRecordTypes.LoadRecordInfoAsync(
            db, recordType, [.. members.Values.SelectMany(group => group).Select(m => m.RecordId)], ct);

        return
        [
            .. records
                .Where(record => groupOf[record.RecordId]
                    .SelectMany(canonical => members.GetValueOrDefault(canonical, []))
                    .Any(member => member.RecordId != record.RecordId
                        && info.TryGetValue(member.RecordId, out var other)
                        && !other.IsDeleted
                        && CriteriaMatch(recordType, other.Criteria, record.Criteria)))
                .Select(record => record.RecordId),
        ];
    }

    /// <summary>
    /// Links a single bounded chunk of records to canonical groups in one matching-window query.
    /// Callers must keep <paramref name="records"/> within <see cref="DuplicateMatching.DedupChunkSize"/> and time
    /// contiguous; <see cref="DeduplicateBatchAsync"/> is the entry point that enforces both.
    /// <paramref name="started"/> holds the groups the batch's chunks started, and takes this one's
    /// (<see cref="DeduplicationBatchResult.Joined"/>).
    /// </summary>
    private async Task<DeduplicationBatchResult> DeduplicateChunkAsync(
        RecordType recordType,
        IReadOnlyList<DeduplicationInput> records,
        HashSet<Guid> started,
        CancellationToken ct)
    {
        if (records.Count == 0)
            return new DeduplicationBatchResult(0, 0, 0, 0);

        await using var db = await contexts.CreateAsync(ct);
        var (result, startedByNow) = await LinkedRecordTypes.UnderWriteLockAsync(db, async token =>
        {
            await db.PlanForEachArrayAsync(records.Count, token);
            // The stream lock before the first glucose link is written: the order GlucoseStreamFlags states.
            if (recordType == RecordType.SensorGlucose)
                await GlucoseStreamFlags.LockAsync(db, token);
            // A copy per attempt: a retry judges again the groups an attempt that rolled back started.
            var attempt = new HashSet<Guid>(started);
            return (await LinkChunkAsync(db, recordType, records, attempt, logger, token), attempt);
        }, ct);
        started.UnionWith(startedByNow);
        return result;
    }

    /// <summary>The links a chunk of records would get, before any is stored.</summary>
    /// <param name="NewLinks">The records' links, and those of the pruned singletons they join.</param>
    /// <param name="Repick">The groups whose primary is picked again once the links are stored; the others keep theirs.</param>
    /// <param name="AlreadyLinked">Whether each record linked before is its group's primary.</param>
    /// <param name="Joined">As <see cref="DeduplicationBatchResult.Joined"/>.</param>
    /// <param name="Untold">The groups the write under way is to tell of (<see cref="UntoldGroups.Claim"/>).</param>
    /// <param name="RestoredLinks">How many of <paramref name="NewLinks"/> are the pruned singletons'.</param>
    /// <param name="GroupsCreated">As <see cref="DeduplicationBatchResult.GroupsCreated"/>.</param>
    /// <param name="DuplicateGroups">As <see cref="DeduplicationBatchResult.DuplicateGroups"/>.</param>
    private sealed record LinkPlan(
        List<LinkedRecordEntity> NewLinks, HashSet<Guid> Repick, Dictionary<Guid, bool> AlreadyLinked,
        List<Guid> Joined, HashSet<Guid> Untold, int RestoredLinks, int GroupsCreated, int DuplicateGroups);

    /// <summary>The records of the group <paramref name="unstored"/> would join if it were stored and linked now.</summary>
    /// <remarks>Not for use inside a write, whose <see cref="UntoldGroups"/> planning a link notes.</remarks>
    internal static async Task<IReadOnlyList<Guid>> CopiesOfUnstoredAsync(
        NocturneDbContext db, RecordType recordType, DeduplicationInput unstored, CancellationToken ct)
    {
        var links = (await PlanLinksAsync(db, recordType, [unstored], [], NullLogger.Instance, ct)).NewLinks;
        var group = links.Single(l => l.RecordId == unstored.RecordId);
        var stored = await db.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == group.RecordType && lr.CanonicalId == group.CanonicalId)
            .Select(lr => lr.RecordId)
            .ToListAsync(ct);
        return [.. stored, .. links.Where(l => l != group).Select(l => l.RecordId)];
    }

    /// <summary>Which group each of <paramref name="records"/> joins or starts. It writes nothing to the store.</summary>
    private static async Task<LinkPlan> PlanLinksAsync(
        NocturneDbContext db,
        RecordType recordType,
        IReadOnlyList<DeduplicationInput> records,
        HashSet<Guid> started,
        ILogger logger,
        CancellationToken ct)
    {
        var joined = new List<Guid>();
        var untold = new HashSet<Guid>();
        var recordTypeStr = RecordTypeKeys.Key(recordType);
        var wideEligible = WideMatchableTypes.Contains(recordType);
        var deviceEvents = recordType == RecordType.DeviceEvent;

        // 1. Compute union time window. Wide-eligible types load the wider window so the wide
        //    fallback below sees the same candidates a standalone query would; the tight scan is
        //    bounded by binary search on the tight window either way, so its results are unchanged.
        //    Device events load the window an inferred change spans too.
        var loadWindowMillis = deviceEvents ? Math.Max(WideMatchingWindowMillis, InferenceWindowMillis)
            : wideEligible ? WideMatchingWindowMillis
            : MatchingWindowMillis;
        var minMills = records.Min(r => r.Mills) - loadWindowMillis;
        var maxMills = records.Max(r => r.Mills) + loadWindowMillis;

        // 2. One query: all linked_records in the window for this type.
        //    Read-only: matched against, never mutated — the new links are constructed fresh
        //    below and AddRange'd. AsNoTracking avoids change-tracker snapshots, which for a
        //    wide-window historical backfill batch (thousands of records spanning months) would
        //    otherwise materialize tens of thousands of tracked entities and exhaust memory.
        var allPotentialMatches = await db.LinkedRecords
            .AsNoTracking()
            .Where(lr => lr.RecordType == recordTypeStr)
            .Where(lr => lr.SourceTimestamp >= minMills && lr.SourceTimestamp <= maxMills)
            .ToListAsync(ct);

        // 2b. The window's records whose singleton link was pruned, as the groups they were. One that
        //     a record joins is stored with it. The chunk's own records are never their own candidates.
        var inputIdSet = records.Select(r => r.RecordId).ToHashSet();
        var unlinked = (await LinkedRecordTypes.UnlinkedAsync(db, recordType, minMills, maxMills, ct))
            .Where(u => !inputIdSet.Contains(u.RecordId))
            .ToDictionary(u => u.CanonicalId);
        allPotentialMatches.AddRange(unlinked.Values);

        // 3. The members behind each candidate group, read by the tight source guard and the
        //    wide pass. Mutated as this chunk assigns records, so a second record of the same
        //    source sees the group its predecessor just joined.
        var trackSources = wideEligible || TracksTightSources(recordType);
        Dictionary<Guid, List<LinkedRecordTypes.GroupMember>> groupMembers = new();
        if (trackSources)
        {
            groupMembers = await LinkedRecordTypes.LoadGroupMembersAsync(
                db,
                recordTypeStr, allPotentialMatches.Select(m => m.CanonicalId).Distinct().ToList(), unlinked, ct);
        }

        // 3b. One query: the criteria and soft-deleted status behind every candidate link, read by
        //     both the tight matcher below and the wide pass, and for the source guard those of the
        //     chunk's own records and of the group members outside the window: a deleted one there
        //     holds its source no more than one inside does, as the merge judges it.
        var referencedIds = allPotentialMatches.Select(m => m.RecordId).ToHashSet();
        if (trackSources)
        {
            referencedIds.UnionWith(inputIdSet);
            referencedIds.UnionWith(groupMembers.Values.SelectMany(members => members).Select(m => m.RecordId));
        }
        var info = await LinkedRecordTypes.LoadRecordInfoAsync(db, recordType, referencedIds, ct);

        // A record not stored yet (CopiesOfUnstoredAsync) is judged as it will be once it is.
        foreach (var record in records)
            info.TryAdd(record.RecordId, new RecordInfo(record.Criteria, IsDeleted: false));
        await LinkedRecordTypes.MarkPersonActsAsync(db, recordType, info, ct);

        bool Matches(Guid recordId, MatchCriteria criteria) =>
            info.TryGetValue(recordId, out var candidate)
            && !candidate.IsDeleted
            && CriteriaMatch(recordType, candidate.Criteria, criteria);

        HashSet<string>? HeldAgainst(Guid canonical, DeduplicationInput record) =>
            groupMembers.TryGetValue(canonical, out var members)
                ? SourcesHeldAgainst(members, new LinkedRecordTypes.GroupMember(record.RecordId, record.DataSource), info)
                : null;

        // A member whose record no longer exists is not in info, and counts as one that is served.
        bool HoldsServedRecord(Guid canonical) =>
            !groupMembers.TryGetValue(canonical, out var members)
            || members.Any(m => !info.TryGetValue(m.RecordId, out var member) || !(member.IsDeleted || member.NeverServed));

        bool Refused(Guid canonical, DeduplicationInput record, bool asRepeat = false) =>
            RefusesTightJoin(
                recordType, new LinkedRecordTypes.GroupMember(record.RecordId, record.DataSource),
                groupMembers.GetValueOrDefault(canonical), info, asRepeat);

        // 4. One query: which input records are already linked?
        var inputIds = records.Select(r => r.RecordId).ToList();
        var alreadyLinked = await db.LinkedRecords
            .Where(lr => lr.RecordType == recordTypeStr && inputIds.Contains(lr.RecordId))
            .Select(lr => new { lr.RecordId, lr.IsPrimary })
            .ToDictionaryAsync(lr => lr.RecordId, lr => lr.IsPrimary, ct);

        // 5. Pre-compute structures so the per-record loop is O(log M + window) instead of O(N*(M+N)):
        //    - sortedMatches: timestamp-sorted, sliced via binary search
        //    - existingCanonicals: O(1) "is this canonical already in DB?" check for IsPrimary
        //    - newCanonicalsSeen: O(1) "did this batch already create a primary for this canonical?"
        //    - newCanonicalReps: one (mills, canonicalId, criteria) per new canonical for intra-batch
        //      matching — record-vs-canonical instead of record-vs-every-prior-record
        allPotentialMatches.Sort((a, b) => a.SourceTimestamp.CompareTo(b.SourceTimestamp));
        var sortedTimestamps = new long[allPotentialMatches.Count];
        for (int i = 0; i < allPotentialMatches.Count; i++)
        {
            sortedTimestamps[i] = allPotentialMatches[i].SourceTimestamp;
        }

        var existingCanonicals = new HashSet<Guid>(allPotentialMatches.Count);
        foreach (var m in allPotentialMatches)
        {
            existingCanonicals.Add(m.CanonicalId);
        }

        var newCanonicalsSeen = new HashSet<Guid>();
        var newCanonicalReps = new List<(long mills, Guid canonicalId, MatchCriteria criteria, string dataSource)>();

        // Every record this chunk assigns, joined or newly minted. allPotentialMatches is read
        // before any link is written, so without this the wide scan would not see records assigned
        // earlier in the same chunk — and the ambiguity guard would count fewer candidates than the
        // persisted state holds, merging where two sequential batches would refuse. The tight path
        // deliberately keeps using newCanonicalReps: one representative per canonical is enough
        // there because its members match each other by transitivity.
        var chunkAssignments = new List<(long mills, Guid canonicalId, MatchCriteria criteria, string dataSource)>();

        // Canonical groups whose primary may need re-deriving once the new links are persisted.
        var repickCanonicals = new HashSet<Guid>();

        var newLinks = new List<LinkedRecordEntity>();

        // A record takes its group only from a primary it outranks (RankOf): a device event from one of
        // lower precedence, a device's own record from a relay's copy. Among records of one rank the
        // group keeps its first primary, and so the tracker run that primary started.
        bool OutranksPrimary(Guid canonical, DeduplicationInput record)
        {
            var primary = allPotentialMatches.FirstOrDefault(m => m.CanonicalId == canonical && m.IsPrimary)
                ?? newLinks.FirstOrDefault(l => l.CanonicalId == canonical && l.IsPrimary);
            return primary is null
                || RankOf(recordType, record.Criteria, record.DataSource)
                    < RankOf(recordType, info.TryGetValue(primary.RecordId, out var ri) ? ri.Criteria : null, primary.DataSource);
        }

        // Asked before the other matches: another source's record beside this one can be a copy of the neighbouring dose,
        // and the record that started the group can lie outside the tight window.
        Guid? GroupHoldingRepeat(DeduplicationInput record, int lo, int hi) =>
            allPotentialMatches[lo..hi]
                .Where(m => info.TryGetValue(m.RecordId, out var other) && !other.IsDeleted && IsRepeat(recordType, other.Given, record.Criteria))
                .Select(m => m.CanonicalId)
                .Concat(chunkAssignments.Where(a => IsRepeat(recordType, a.criteria, record.Criteria)).Select(a => a.canonicalId))
                .Where(canonical => !Refused(canonical, record, asRepeat: true))
                .Select(canonical => (Guid?)canonical)
                .FirstOrDefault();

        // A record can join through a hidden copy alone, when a person corrected the copy the group is shown by.
        bool HidesACorrection(Guid canonical, DeduplicationInput record) =>
            allPotentialMatches.Find(m => m.CanonicalId == canonical && m.IsPrimary) is { } primary
            && info.TryGetValue(primary.RecordId, out var shown) && shown is { IsDeleted: false, HeldByPerson: true }
            && !CriteriaMatch(recordType, shown.Criteria, record.Criteria);

        var restoredLinks = 0;
        var groupsCreated = 0;
        var duplicateGroups = 0;

        foreach (var record in records)
        {
            if (alreadyLinked.ContainsKey(record.RecordId))
                continue;

            var windowStart = record.Mills - MatchingWindowMillis;
            var windowEnd = record.Mills + MatchingWindowMillis;

            // Match against existing canonical groups: scan only the timestamp slice.
            int lo = LowerBoundTimestamp(sortedTimestamps, windowStart);
            int hi = UpperBoundTimestamp(sortedTimestamps, windowEnd);

            Guid? canonicalId = record.Criteria.RepeatableAt is null ? null : GroupHoldingRepeat(record, lo, hi);
            if (canonicalId is not null)
                duplicateGroups++;

            for (int i = lo; canonicalId is null && i < hi; i++)
            {
                var m = allPotentialMatches[i];
                if (Matches(m.RecordId, record.Criteria) && !Refused(m.CanonicalId, record))
                {
                    canonicalId = m.CanonicalId;
                    duplicateGroups++;
                    LogCrossSourceMatch(
                        logger, recordType, record.DataSource, m.DataSource, m.SourceTimestamp - record.Mills, wide: false);
                }
            }

            // Intra-batch match: scan canonicals created earlier in this batch, not records.
            // Records sharing a canonical share matching criteria by transitivity, so checking
            // one representative per canonical is sufficient.
            if (canonicalId == null)
            {
                foreach (var (priorMills, priorCanonical, priorCriteria, priorSource) in newCanonicalReps)
                {
                    if (Math.Abs(priorMills - record.Mills) <= MatchingWindowMillis
                        && CriteriaMatch(recordType, priorCriteria, record.Criteria)
                        && !Refused(priorCanonical, record))
                    {
                        canonicalId = priorCanonical;
                        duplicateGroups++;
                        LogCrossSourceMatch(
                            logger, recordType, record.DataSource, priorSource, priorMills - record.Mills, wide: false);
                        break;
                    }
                }
            }

            // An inferred device change and a recorded one of it (InferenceMatch). The nearest is
            // taken: the inference stands for one change in its window, so any recorded one there is
            // that change.
            if (canonicalId == null && deviceEvents)
            {
                var inferenceLo = LowerBoundTimestamp(sortedTimestamps, record.Mills - InferenceWindowMillis);
                var inferenceHi = UpperBoundTimestamp(sortedTimestamps, record.Mills + InferenceWindowMillis);
                var inferenceCandidates = new List<(Guid CanonicalId, long Mills, string DataSource)>();
                for (int i = inferenceLo; i < inferenceHi; i++)
                {
                    var m = allPotentialMatches[i];
                    if (info.TryGetValue(m.RecordId, out var recordInfo)
                        && !recordInfo.IsDeleted
                        && InferenceMatch(recordInfo.Criteria, m.SourceTimestamp, record.Criteria, record.Mills))
                    {
                        inferenceCandidates.Add((m.CanonicalId, m.SourceTimestamp, m.DataSource));
                    }
                }

                foreach (var (priorMills, priorCanonical, priorCriteria, priorSource) in chunkAssignments)
                {
                    if (InferenceMatch(priorCriteria, priorMills, record.Criteria, record.Mills))
                        inferenceCandidates.Add((priorCanonical, priorMills, priorSource));
                }

                foreach (var candidate in inferenceCandidates
                    .OrderBy(c => Math.Abs(c.Mills - record.Mills)).ThenBy(c => c.CanonicalId))
                {
                    if (Refused(candidate.CanonicalId, record))
                        continue;

                    canonicalId = candidate.CanonicalId;
                    duplicateGroups++;
                    LogCrossSourceMatch(
                        logger, recordType, record.DataSource, candidate.DataSource, candidate.Mills - record.Mills, wide: true);
                    break;
                }
            }

            // Wide fallback: exactly one exact-value candidate group in the wide window, with no
            // member that holds this record's source against it (HoldsSourceAgainst). Records
            // assigned earlier in this chunk are candidates too, so a wide pair split across a batch
            // resolves the same way it would across two batches.
            if (canonicalId == null && wideEligible && CanEstablishCrossSource(record.DataSource))
            {
                var wideLo = LowerBoundTimestamp(sortedTimestamps, record.Mills - WideMatchingWindowMillis);
                var wideHi = UpperBoundTimestamp(sortedTimestamps, record.Mills + WideMatchingWindowMillis);

                var wideCandidates = new List<(Guid CanonicalId, long Mills, string DataSource)>();
                for (int i = wideLo; i < wideHi; i++)
                {
                    var m = allPotentialMatches[i];
                    if (info.TryGetValue(m.RecordId, out var recordInfo)
                        && !recordInfo.IsDeleted
                        && CriteriaMatch(recordType, recordInfo.Criteria, record.Criteria, exact: true))
                    {
                        wideCandidates.Add((m.CanonicalId, m.SourceTimestamp, m.DataSource));
                    }
                }

                foreach (var (priorMills, priorCanonical, priorCriteria, priorSource) in chunkAssignments)
                {
                    if (Math.Abs(priorMills - record.Mills) <= WideMatchingWindowMillis
                        && CriteriaMatch(recordType, priorCriteria, record.Criteria, exact: true))
                    {
                        wideCandidates.Add((priorCanonical, priorMills, priorSource));
                    }
                }

                var wideCanonical = SingleCandidateCanonical(wideCandidates.Select(c => c.CanonicalId));

                // groupMembers reflects only this context's view. A concurrent ingest of the same
                // source into the same group can still slip past between this read and the write;
                // that race is pre-existing and self-corrects on the next reconcile pass.
                if (wideCanonical is not null
                    && HeldAgainst(wideCanonical.Value, record) is { } candidateSources
                    && CanEstablishCrossSource(candidateSources)
                    && !candidateSources.Contains(record.DataSource))
                {
                    canonicalId = wideCanonical;
                    duplicateGroups++;

                    // Chunk-minted groups need re-deriving too: this chunk's records are not
                    // sorted on the fast path, so a later-timestamped record can mint the group
                    // that an earlier one then joins.
                    if (!HidesACorrection(wideCanonical.Value, record))
                        repickCanonicals.Add(wideCanonical.Value);

                    var closest = wideCandidates
                        .Where(c => c.CanonicalId == wideCanonical.Value)
                        .OrderBy(c => Math.Abs(c.Mills - record.Mills))
                        .First();
                    LogCrossSourceMatch(
                        logger, recordType, record.DataSource, closest.DataSource, closest.Mills - record.Mills, wide: true);
                }
            }

            bool isNewCanonical = false;
            if (canonicalId == null)
            {
                canonicalId = Guid.CreateVersion7();
                groupsCreated++;
                isNewCanonical = true;
            }
            else if (recordType == RecordType.StateSpan
                || (OutranksPrimary(canonicalId.Value, record) && !HidesACorrection(canonicalId.Value, record)))
            {
                repickCanonicals.Add(canonicalId.Value);
            }

            if (isNewCanonical || !HoldsServedRecord(canonicalId.Value))
            {
                started.Add(canonicalId.Value);
                UntoldGroups.Started(canonicalId.Value);
            }
            else if (!started.Contains(canonicalId.Value))
            {
                if (UntoldGroups.Claim(canonicalId.Value))
                {
                    started.Add(canonicalId.Value);
                    untold.Add(canonicalId.Value);
                }
                else
                {
                    joined.Add(record.RecordId);
                }
            }

            // IsPrimary iff this is the first link this batch creates for a not-already-existing canonical.
            var isPrimary = !existingCanonicals.Contains(canonicalId.Value)
                            && newCanonicalsSeen.Add(canonicalId.Value);

            if (unlinked.Remove(canonicalId.Value, out var restored))
            {
                newLinks.Add(restored);
                restoredLinks++;
            }

            newLinks.Add(new LinkedRecordEntity
            {
                CanonicalId = canonicalId.Value,
                RecordType = recordTypeStr,
                RecordId = record.RecordId,
                SourceTimestamp = record.Mills,
                DataSource = record.DataSource,
                IsPrimary = isPrimary
            });

            if (isNewCanonical)
            {
                newCanonicalReps.Add((record.Mills, canonicalId.Value, record.Criteria, record.DataSource));
            }

            chunkAssignments.Add((record.Mills, canonicalId.Value, record.Criteria, record.DataSource));

            // Keep the group's members current within this chunk so a later same-source record
            // sees the group it just joined and refuses to join it.
            if (trackSources)
            {
                if (!groupMembers.TryGetValue(canonicalId.Value, out var assignedMembers))
                {
                    assignedMembers = [];
                    groupMembers[canonicalId.Value] = assignedMembers;
                }

                assignedMembers.Add(new LinkedRecordTypes.GroupMember(record.RecordId, record.DataSource));
            }
        }

        return new LinkPlan(
            newLinks, repickCanonicals, alreadyLinked, joined, untold, restoredLinks, groupsCreated, duplicateGroups);
    }

    /// <summary>
    /// <see cref="DeduplicateBatchAsync"/> in the transaction that is open on <paramref name="db"/>, which holds the dedup write
    /// lock (<see cref="LinkedRecordTypes.LockWritesAsync"/>) and for glucose the stream lock.
    /// </summary>
    internal static async Task LinkInTransactionAsync(
        NocturneDbContext db, RecordType recordType, IReadOnlyList<DeduplicationInput> records, ILogger logger, CancellationToken ct)
    {
        var started = new HashSet<Guid>();
        foreach (var chunk in TimeOrderedChunks(records, r => r.Mills))
            await LinkChunkAsync(db, recordType, chunk, started, logger, ct);
    }

    /// <summary>The body of <see cref="DeduplicateChunkAsync"/>, run under its write lock.</summary>
    private static async Task<DeduplicationBatchResult> LinkChunkAsync(
        NocturneDbContext db,
        RecordType recordType,
        IReadOnlyList<DeduplicationInput> records,
        HashSet<Guid> started,
        ILogger logger,
        CancellationToken ct)
    {
        var (newLinks, repickCanonicals, alreadyLinked, joined, untold, restoredLinks, groupsCreated, duplicateGroups) =
            await PlanLinksAsync(db, recordType, records, started, logger, ct);
        var recordTypeStr = RecordTypeKeys.Key(recordType);

        // 6. Bulk insert
        IReadOnlyList<Guid> streamPromoted = [];
        if (newLinks.Count > 0)
        {
            if (ArrayInsertScope.IsOpen)
            {
                await db.InsertByArraysAsync(newLinks, ct);
            }
            else
            {
                db.LinkedRecords.AddRange(newLinks);
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
            }
            streamPromoted = await DuplicateGroupPrimaries.FlagInsertedLinksAsync(
                db, recordType, [.. newLinks.Where(l => !l.IsPrimary).Select(l => l.RecordId)], ct);
        }

        // 7. A wide join reaches up to ten minutes back, so it can land earlier than the group's
        //    primary — and unlike reconcile-merged groups, ingest-formed groups are never revisited
        //    by MergeDuplicateGroupsAsync. Re-derive the primary here, or the event time the group
        //    displays would depend on which connector synced first. A state span joined on the tight
        //    path is re-derived too, since a copy can supersede the primary (see PickSurvivor), and so
        //    is a record that outranks the primary. Other tight joins keep their first primary.
        var repicked = repickCanonicals.Count > 0
            ? await DuplicateGroupPrimaries.RepickWithStreamsAsync(db, recordType, repickCanonicals.ToArray(), ct)
            : Repicked.None;

        await LoopRecords.WithholdLinkedAsync(db, recordType, [.. records.Where(r => !alreadyLinked.ContainsKey(r.RecordId))], ct);

        var tells = untold.Count == 0
            ? []
            : await db.LinkedRecords.AsNoTracking()
                .Where(lr => lr.RecordType == recordTypeStr && lr.IsPrimary && untold.Contains(lr.CanonicalId))
                .Select(lr => lr.RecordId)
                .ToListAsync(ct);

        return new DeduplicationBatchResult(
            Processed: records.Count,
            GroupsCreated: groupsCreated,
            RecordsLinked: newLinks.Count - restoredLinks,
            DuplicateGroups: duplicateGroups)
        {
            // A copy a MissedLinks pass linked before its own write did is hidden for that write's clients too.
            Hidden =
            [
                .. newLinks.Where(l => !l.IsPrimary).Select(l => l.RecordId)
                    .Union(alreadyLinked.Where(l => !l.Value).Select(l => l.Key))
                    .Union(repicked.Demoted).Except(repicked.Live),
            ],
            Promoted = [.. repicked.Live.Union(tells).Except(records.Select(r => r.RecordId))],
            Joined = joined,
            StreamPromoted = [.. streamPromoted.Union(repicked.StreamPromoted)],
        };
    }
}
