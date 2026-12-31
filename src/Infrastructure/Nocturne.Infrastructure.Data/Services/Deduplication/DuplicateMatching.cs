using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>
/// When two records describe one event: the matching windows, the per-type value comparison, the
/// source guards and the rule that picks a group's primary. Shared by insert-time linking
/// (<see cref="DuplicateLinker"/>) and the merge (<see cref="DuplicateReconciler"/>), which must agree.
/// </summary>
internal static class DuplicateMatching
{
    /// <summary><see cref="DuplicateMatchingWindow.Width"/> in milliseconds.</summary>
    internal static readonly long MatchingWindowMillis = (long)DuplicateMatchingWindow.Width.TotalMilliseconds;

    /// <summary>
    /// Second-chance window used only when <see cref="MatchingWindowMillis"/> found no match. Two
    /// connectors reporting the same pump can disagree by minutes when one carries the raw pump
    /// clock and the other a corrected one, and that offset drifts without bound. The wide path
    /// buys the extra reach by dropping the tight path's value tolerances for exact equality and
    /// requiring a single candidate group that holds no record of the incoming record's own
    /// source, so it can only ever collapse a cross-source pair.
    /// </summary>
    internal static readonly TimeSpan WideMatchingWindow = DuplicateMatchingWindow.Drifted;
    internal static readonly long WideMatchingWindowMillis = (long)WideMatchingWindow.TotalMilliseconds;

    /// <summary>
    /// Matched offset above which a cross-source match is logged at Warning rather than Debug —
    /// 60% of <see cref="WideMatchingWindow"/>, so drift is visible while matching still works.
    /// </summary>
    internal static readonly long CrossSourceOffsetWarningMillis =
        (long)(WideMatchingWindow.TotalMilliseconds * 0.6);

    /// <summary>
    /// How far two sources' temp basal durations may disagree and still describe one delivery.
    /// Unlike a value, a duration is a measurement each source rounds for itself: mylife reports
    /// the pump's raw clock quantised to ten seconds while Glooko re-anchors and reports to the
    /// second, so the same eleven-minute temp basal arrives as 650s from one and 654s from the
    /// other. Demanding equality refused those outright — on one two-connector tenant that was
    /// ~2800 unmerged pairs in thirty days against 125 merged, nearly every temp basal doubled.
    /// Ten seconds covers the quantisation without reaching a neighbouring delivery, which on that
    /// tenant still leaves the pairs disagreeing by a minute or more refused.
    /// </summary>
    internal static readonly TimeSpan ExactDurationTolerance = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Record types eligible for <see cref="WideMatchingWindow"/>. Continuous streams
    /// (<see cref="RecordType.SensorGlucose"/>), free-text records (<see cref="RecordType.Note"/>)
    /// and interval records (<see cref="RecordType.StateSpan"/>) are excluded: repeating the same
    /// value inside ten minutes is normal for them, so a wide match would merge distinct events.
    /// </summary>
    internal static readonly HashSet<RecordType> WideMatchableTypes =
    [
        RecordType.Bolus,
        RecordType.CarbIntake,
        RecordType.DeviceEvent,
        RecordType.BGCheck,
        RecordType.TempBasal,
        RecordType.BolusCalculation
    ];

    /// <summary>
    /// Maximum number of records processed per <see cref="DuplicateLinker.DeduplicateBatchAsync"/> matching-window
    /// query. A connector backfill can hand the dedup pass thousands of records spanning months;
    /// sorting by event time and slicing into chunks of this size keeps each window query's time
    /// span narrow so it stays an index range scan over a few hundred rows rather than loading
    /// millions of <c>linked_records</c> for a high-volume tenant.
    /// </summary>
    internal const int DedupChunkSize = 500;

    /// <summary>
    /// A record's match criteria paired with its soft-deleted status, for a state span its
    /// <see cref="SpanEnd"/>, the ids its source keys it by, the <see cref="UpstreamFingerprint"/>
    /// of the document it was written from, and whether v1 and v3 never serve it
    /// (<see cref="DeduplicatedTable{T}.NeverServed"/>), keyed by record id when returned from
    /// <see cref="LinkedRecordTypes.LoadRecordInfoAsync"/>.
    /// </summary>
    internal sealed record RecordInfo(
        MatchCriteria Criteria, bool IsDeleted, SpanEnd Span = default, string? LegacyId = null,
        string? SyncIdentifier = null, string? UpstreamFingerprint = null, bool NeverServed = false)
    {
        /// <summary>Whether a person edited the record, or restored it (<see cref="LinkedRecordTypes.MarkPersonActsAsync"/>).</summary>
        internal bool HeldByPerson { get; init; }

        /// <summary>When a person last did, or null when the audit log does not say.</summary>
        internal DateTime? HeldAt { get; init; }

        /// <summary>When the record was stored, or null for one that is not stored yet.</summary>
        internal DateTime? StoredAt { get; init; }

        /// <summary>
        /// The time and amount the source gave, for <see cref="IsRepeat"/>: those of <see cref="Criteria"/>, or the ones
        /// a person replaced when the audit log still holds them.
        /// </summary>
        internal MatchCriteria Given { get; init; } = Criteria;

        /// <summary>
        /// Whether <paramref name="other"/> is this record written again: the two share a legacy id or a
        /// sync identifier, or both carry the same upstream fingerprint. A connector publish stamps the
        /// fingerprint, and it hashes what the document says (its time, amount and type among them) but
        /// not its id, so a rewrite under a fresh id has the same one. A record with none (a table that
        /// carries no fingerprint, or a row written through the v1 API or created through v4) is never
        /// written again by that route.
        /// </summary>
        internal bool IsWrittenAgainAs(RecordInfo other) =>
            (LegacyId is not null && string.Equals(LegacyId, other.LegacyId, StringComparison.Ordinal))
            || (SyncIdentifier is not null && string.Equals(SyncIdentifier, other.SyncIdentifier, StringComparison.Ordinal))
            || (UpstreamFingerprint is not null
                && string.Equals(UpstreamFingerprint, other.UpstreamFingerprint, StringComparison.Ordinal));
    }

    /// <summary>
    /// How a state span ended, as <see cref="PickSurvivor(IEnumerable{LinkedRecordEntity}, Func{Guid, bool}, Func{Guid, SpanEnd}, Func{LinkedRecordEntity, int})"/>
    /// reads it. Every other record type reads as the default: open, superseded by nothing.
    /// </summary>
    internal readonly record struct SpanEnd(Guid? SupersededById, DateTime? EndTimestamp);

    /// <summary>
    /// Returns the single canonical id present in <paramref name="canonicalIds"/>, or null when
    /// the sequence is empty or spans more than one group. Two candidate groups mean the record
    /// cannot be attributed to one event, so the wide path refuses rather than guessing.
    /// </summary>
    internal static Guid? SingleCandidateCanonical(IEnumerable<Guid> canonicalIds)
    {
        Guid? only = null;
        foreach (var id in canonicalIds)
        {
            if (only is null)
                only = id;
            else if (only.Value != id)
                return null;
        }

        return only;
    }

    /// <summary>
    /// Records a match between two different data sources. Same-source and unknown-source matches
    /// are not logged: the offset being tracked is the clock drift between connectors. Matches the
    /// tight window already handled log at Debug; a <paramref name="wide"/> match logs at
    /// Information, because a drift large enough to need the wide window is the condition being
    /// watched and would be invisible at Debug in production. An offset past
    /// <see cref="CrossSourceOffsetWarningMillis"/> logs at Warning because matching stops working
    /// entirely once the drift passes <see cref="WideMatchingWindow"/>.
    /// </summary>
    internal static void LogCrossSourceMatch(
        ILogger logger,
        RecordType recordType,
        string? incomingSource,
        string? matchedSource,
        long offsetMillis,
        bool wide)
    {
        if (string.IsNullOrEmpty(incomingSource)
            || string.IsNullOrEmpty(matchedSource)
            || string.Equals(incomingSource, matchedSource, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var level = Math.Abs(offsetMillis) > CrossSourceOffsetWarningMillis
            ? LogLevel.Warning
            : wide ? LogLevel.Information : LogLevel.Debug;

        logger.Log(
            level,
            "Cross-source {RecordType} match at {OffsetSeconds}s between {IncomingSource} and {MatchedSource}",
            recordType, Math.Abs(offsetMillis) / 1000.0, incomingSource, matchedSource);
    }

    /// <summary>
    /// True when a data source can establish cross-source provenance: it names one uploader
    /// (<see cref="DataSources.NamesOneUploader"/>) and is not
    /// <see cref="DeduplicationInput.UnknownDataSource"/>, which stands here for a row with no source. Any other
    /// cannot distinguish a second connector's copy of a dose from a manually entered second dose.
    /// </summary>
    internal static bool CanEstablishCrossSource([NotNullWhen(true)] string? dataSource) =>
        DataSources.NamesOneUploader(dataSource)
        && !string.Equals(dataSource, DeduplicationInput.UnknownDataSource, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a canonical group's data sources can establish cross-source provenance: the group
    /// has at least one source and none of them is the unknown sentinel or a source that
    /// <see cref="CanEstablishCrossSource(string?)"/> refuses.
    /// </summary>
    internal static bool CanEstablishCrossSource(HashSet<string> sources) =>
        sources.Count > 0 && sources.All(CanEstablishCrossSource);

    /// <summary>
    /// Whether the tight path refuses to put <paramref name="record"/> into a group of
    /// <paramref name="members"/>. Two same-amount records from one source seconds apart are two doses,
    /// and the tight window's tolerances cannot tell them from one, so a group takes at most one record
    /// per source (<see cref="HoldsSourceAgainst"/>). The exception is a source that holds one event several times
    /// (<see cref="JoinsItsSource"/>).
    /// <see cref="DeduplicationInput.UnknownDataSource"/> counts as one source like any other.
    /// Only dose-like record types are guarded; see <see cref="TracksTightSources"/>.
    /// </summary>
    /// <param name="recordType">The type of the record and the members.</param>
    /// <param name="record">The record that would join.</param>
    /// <param name="members">The members of the group.</param>
    /// <param name="info">The records behind them.</param>
    /// <param name="asRepeat">
    /// Whether <paramref name="record"/> joins because it repeats one member. It must then repeat every member of its
    /// source, so that a row of entries each within reach of the next does not become one.
    /// </param>
    internal static bool RefusesTightJoin(
        RecordType recordType,
        LinkedRecordTypes.GroupMember record,
        IReadOnlyList<LinkedRecordTypes.GroupMember>? members,
        IReadOnlyDictionary<Guid, RecordInfo> info,
        bool asRepeat = false) =>
        TracksTightSources(recordType)
        && members is not null
        && HoldsSourceAgainst(members, record, info)
        && !JoinsItsSource(recordType, members, record, info, asRepeat || AgreesExactly(recordType));

    /// <summary>
    /// The units the fastest supported pump gives in a second, a YpsoPump: 0.555 U/s by the technical data of its user
    /// guide (Ypsomed, "mylife YpsoPump"). The next, a MiniMed 780G at its quick speed, gives 15 U a minute. A slower limit
    /// would hide a dose that was given right after an equal one.
    /// </summary>
    private const double FastestDeliveryPerSecond = 0.555;

    /// <summary>
    /// How far apart one source's records of the event <paramref name="criteria"/> describes can lie. The same carbs twice
    /// in the matching window are one entry, as they are for two sources. A dose can start again only once the pump has
    /// given it (<see cref="MatchCriteria.RepeatableWhileDelivered"/>), so the same dose earlier than that is a copy; no
    /// copy is looked for past the matching window. Any other dose agrees in time.
    /// </summary>
    internal static long RepeatReachMillis(RecordType recordType, MatchCriteria criteria) =>
        recordType == RecordType.CarbIntake ? MatchingWindowMillis
        : criteria is { RepeatableWhileDelivered: true, Insulin: > 0 and var insulin }
            ? (long)Math.Min(MatchingWindowMillis, Math.Ceiling(insulin / FastestDeliveryPerSecond * 1000) - 1)
        : 0;

    /// <summary>Whether one source's records of one event of <paramref name="recordType"/> hold the same amount.</summary>
    internal static bool AgreesExactly(RecordType recordType) => recordType != RecordType.CarbIntake;

    /// <summary>
    /// Whether two records are one event that their source holds twice (<see cref="MatchCriteria.RepeatableAt"/>), by
    /// <see cref="RepeatReachMillis"/> or, when <paramref name="exact"/>, by the same time and amount.
    /// </summary>
    internal static bool IsRepeat(RecordType recordType, MatchCriteria a, MatchCriteria b, bool exact = false)
    {
        var reach = exact ? 0 : Math.Min(RepeatReachMillis(recordType, a), RepeatReachMillis(recordType, b));
        return a.RepeatableAt is { } at && b.RepeatableAt is { } other && Math.Abs(at - other) <= reach
            && string.Equals(a.RepeatableIn, b.RepeatableIn, StringComparison.OrdinalIgnoreCase)
            && !a.RepeatableChanged && !b.RepeatableChanged
            && !Differ(a.SyncIdentifier, b.SyncIdentifier) && !Differ(a.PumpRecordId, b.PumpRecordId)
            && CriteriaMatch(recordType, a, b, exact: exact || AgreesExactly(recordType));

        static bool Differ(string? id, string? other) =>
            !string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(other) && !string.Equals(id, other, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether <paramref name="record"/> may join <paramref name="members"/> of its own source, which holds one event
    /// several times. With <paramref name="everyMember"/> every member of that source must be that event too, since an old
    /// group can hold two doses; one a person gave another time or amount does not count against it when nothing says what
    /// it was.
    /// </summary>
    /// <remarks>
    /// A person who edited or restored a record decided about it, and about the copies they saw beside it: it is not
    /// hidden, and neither are those. A copy that is stored later is. When the log no longer says when they did, no copy is.
    /// </remarks>
    private static bool JoinsItsSource(
        RecordType recordType,
        IReadOnlyList<LinkedRecordTypes.GroupMember> members,
        LinkedRecordTypes.GroupMember record,
        IReadOnlyDictionary<Guid, RecordInfo> info,
        bool everyMember)
    {
        if (!info.TryGetValue(record.RecordId, out var own) || own.HeldByPerson || own.Given.RepeatableAt is null)
            return false;

        var joins = !everyMember;
        foreach (var member in members)
        {
            if (!string.Equals(member.DataSource, record.DataSource, StringComparison.OrdinalIgnoreCase)
                || IsWrittenAgain(member, record, info))
                continue;
            if (!info.TryGetValue(member.RecordId, out var other))
                return false;
            if (other.HeldByPerson && !(other.HeldAt < (own.StoredAt ?? DateTime.MaxValue)))
                return false;
            if (IsRepeat(recordType, own.Given, other.Given))
                joins = true;
            else if (everyMember && !other.Given.RepeatableChanged)
                return false;
        }

        return joins;
    }

    /// <summary>
    /// Whether one of <paramref name="members"/> holds <paramref name="record"/>'s source against it: it
    /// comes from that source and is not the record written again (<see cref="IsWrittenAgain"/>). A
    /// source that withdrew its copy of a linked dose and writes it again rejoins the group rather than
    /// standing beside the surviving copy as a second dose, and a distinct dose of that source stays
    /// apart.
    /// </summary>
    /// <remarks>
    /// Allocates nothing: the merge asks it of every pair of matching groups, and a source that
    /// re-inserts its records on every sync makes those pairs by the hundred thousand.
    /// </remarks>
    internal static bool HoldsSourceAgainst(
        IReadOnlyList<LinkedRecordTypes.GroupMember> members,
        LinkedRecordTypes.GroupMember record,
        IReadOnlyDictionary<Guid, RecordInfo> info)
    {
        for (var i = 0; i < members.Count; i++)
        {
            if (string.Equals(members[i].DataSource, record.DataSource, StringComparison.OrdinalIgnoreCase)
                && !IsWrittenAgain(members[i], record, info))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Whether a merge would join a device change to a group that holds only deleted ones, which describes no change
    /// any more. Linking matches no deleted record, so it never makes that join; a record written again still rejoins.
    /// </summary>
    internal static bool JoinsOnlyDeletedChanges(
        RecordType recordType,
        IReadOnlyList<LinkedRecordTypes.GroupMember> members,
        IReadOnlyList<LinkedRecordTypes.GroupMember> others,
        IReadOnlyDictionary<Guid, RecordInfo> info)
    {
        bool AllDeleted(IReadOnlyList<LinkedRecordTypes.GroupMember> group) =>
            group.All(m => info.TryGetValue(m.RecordId, out var record) && record.IsDeleted);

        return recordType == RecordType.DeviceEvent
            && (AllDeleted(members) || AllDeleted(others))
            && !members.Any(m => info.TryGetValue(m.RecordId, out var first)
                && others.Any(o => info.TryGetValue(o.RecordId, out var second) && first.IsWrittenAgainAs(second)));
    }

    /// <summary>
    /// The sources of the <paramref name="members"/> that hold their source against
    /// <paramref name="record"/>: every source but the record's own, and that one when
    /// <see cref="HoldsSourceAgainst"/>.
    /// </summary>
    internal static HashSet<string> SourcesHeldAgainst(
        IEnumerable<LinkedRecordTypes.GroupMember> members,
        LinkedRecordTypes.GroupMember record,
        IReadOnlyDictionary<Guid, RecordInfo> info) =>
        members.Where(m => !IsWrittenAgain(m, record, info))
            .Select(m => m.DataSource)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether one of two records is the other written again: one source wrote both, one of them is
    /// deleted, and <see cref="RecordInfo.IsWrittenAgainAs"/> holds. Of a device event the delete is
    /// enough: the deleted change never happened, so the other is that change entered again at another
    /// time, where a second dose can be a real one beside the copy of a deleted dose. A record not in
    /// <paramref name="info"/> is never written again.
    /// </summary>
    private static bool IsWrittenAgain(
        LinkedRecordTypes.GroupMember a, LinkedRecordTypes.GroupMember b, IReadOnlyDictionary<Guid, RecordInfo> info) =>
        string.Equals(a.DataSource, b.DataSource, StringComparison.OrdinalIgnoreCase)
        && info.TryGetValue(a.RecordId, out var first)
        && info.TryGetValue(b.RecordId, out var second)
        && (first.IsDeleted || second.IsDeleted)
        && (first.Criteria.EventType is not null || first.IsWrittenAgainAs(second));

    /// <summary>
    /// Whether <see cref="RefusesTightJoin"/> applies to this record type. Sensor glucose and state
    /// spans are exempt: neither is a discrete dose, and one uploader routinely reports the same
    /// reading or the same span twice seconds apart (a repeated device status re-opens the same pump
    /// mode), which must still collapse to one.
    /// </summary>
    internal static bool TracksTightSources(RecordType recordType) =>
        recordType is not (RecordType.SensorGlucose or RecordType.StateSpan);

    /// <summary>
    /// Orders <paramref name="items"/> by event time and slices them into chunks of at most
    /// <see cref="DedupChunkSize"/>, also starting a new chunk wherever two consecutive items sit
    /// more than <paramref name="maxGapMillis"/> apart, or an item sits more than
    /// <paramref name="maxSpanMillis"/> after its chunk's first.
    /// </summary>
    internal static IEnumerable<List<T>> TimeOrderedChunks<T>(
        IEnumerable<T> items, Func<T, long> mills, long maxGapMillis = long.MaxValue,
        long maxSpanMillis = long.MaxValue)
    {
        var chunk = new List<T>();
        var first = 0L;
        var previous = 0L;
        foreach (var item in items.OrderBy(mills))
        {
            var at = mills(item);
            if (chunk.Count == DedupChunkSize
                || (chunk.Count > 0 && (at - previous > maxGapMillis || at - first > maxSpanMillis)))
            {
                yield return chunk;
                chunk = [];
            }

            if (chunk.Count == 0)
                first = at;
            chunk.Add(item);
            previous = at;
        }

        if (chunk.Count > 0)
            yield return chunk;
    }

    /// <summary>
    /// The link a canonical group's <see cref="LinkedRecordEntity.IsPrimary"/> belongs on: the
    /// earliest promotable record, falling back to the earliest overall when the group holds
    /// nothing promotable. Reads hide soft-deleted records and non-primary links alike, so
    /// promoting either a deleted record or an orphaned link renders the whole group as nothing —
    /// a record id missing from <paramref name="rowInfo"/> is an orphaned link and is no more
    /// promotable than a deleted one. <see cref="LinkedRecordEntity.RecordId"/> settles a
    /// timestamp tie, which a cross-source pair normally has; between copies of one source the present primary
    /// stays.
    /// <para>
    /// Among state spans, a member superseded by another live member of its own group is passed
    /// over while a promotable member is not, and of the rest an open one wins over the earliest:
    /// a copy re-reported seconds later closes the earlier copy at its own start, and Loop's
    /// treatment and devicestatus records of one override never close each other but may end
    /// apart. Promoting a closed copy would show the group as ended while it is still in effect.
    /// Between closed copies the earliest still wins, so an observed end is not traded for a
    /// planned one.
    /// </para>
    /// <para>
    /// The record of lowest <see cref="RankOf(RecordType, MatchCriteria?, string?)"/> comes first, and
    /// the earliest only among records of one rank.
    /// </para>
    /// </summary>
    internal static LinkedRecordEntity PickSurvivor(
        RecordType recordType,
        IEnumerable<LinkedRecordEntity> rows,
        IReadOnlyDictionary<Guid, RecordInfo> rowInfo)
        => PickSurvivor(
            rows,
            id => rowInfo.TryGetValue(id, out var ri) && !ri.IsDeleted,
            id => rowInfo.TryGetValue(id, out var ri) ? ri.Span : default,
            RankOf(recordType, rowInfo));

    /// <inheritdoc cref="PickSurvivor(RecordType, IEnumerable{LinkedRecordEntity}, IReadOnlyDictionary{Guid, RecordInfo})"/>
    /// <param name="rows">The group's links.</param>
    /// <param name="isPromotable">Whether a record id names a live record.</param>
    /// <param name="spanEnd">How a record id ended, when it is a state span.</param>
    /// <param name="rank">A link's rank (<see cref="RankOf(RecordType, IReadOnlyDictionary{Guid, RecordInfo})"/>); the lowest comes first.</param>
    internal static LinkedRecordEntity PickSurvivor(
        IEnumerable<LinkedRecordEntity> rows,
        Func<Guid, bool> isPromotable,
        Func<Guid, SpanEnd> spanEnd,
        Func<LinkedRecordEntity, int> rank)
    {
        var ordered = rows.OrderBy(rank).ThenBy(r => r.SourceTimestamp).ThenBy(r => r.RecordId).ToList();
        var live = ordered.Select(r => r.RecordId).Where(isPromotable).ToHashSet();

        var unsuperseded = ordered
            .Where(r => live.Contains(r.RecordId)
                && !(spanEnd(r.RecordId).SupersededById is { } by && live.Contains(by)))
            .ToList();

        var open = unsuperseded.Where(r => spanEnd(r.RecordId).EndTimestamp is null).ToList();
        return open.Find(r => r.IsPrimary && IsTied(r, open[0]))
               ?? open.FirstOrDefault()
               ?? unsuperseded.FirstOrDefault()
               ?? ordered.FirstOrDefault(r => live.Contains(r.RecordId))
               ?? ordered[0];

        // One source's copies of one dose: the one that counts stays, with the edits a person made to it.
        bool IsTied(LinkedRecordEntity a, LinkedRecordEntity b) =>
            a.SourceTimestamp == b.SourceTimestamp && rank(a) == rank(b)
            && string.Equals(a.DataSource, b.DataSource, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// How <see cref="PickSurvivor(IEnumerable{LinkedRecordEntity}, Func{Guid, bool}, Func{Guid, SpanEnd}, Func{LinkedRecordEntity, int})"/>
    /// ranks the links of <paramref name="recordType"/>, by <see cref="RankOf(RecordType, MatchCriteria?, string?)"/>.
    /// </summary>
    /// <param name="recordType">The record type the links are under.</param>
    /// <param name="info">The records behind the links; a record not in it ranks as a person's entry.</param>
    internal static Func<LinkedRecordEntity, int> RankOf(RecordType recordType, IReadOnlyDictionary<Guid, RecordInfo> info) =>
        link => RankOf(recordType, info.TryGetValue(link.RecordId, out var ri) ? ri.Criteria : null, link.DataSource);

    /// <summary>
    /// The rank of a record of <paramref name="recordType"/> in its duplicate group; the lowest survives.
    /// Device events rank first by <see cref="DeviceEventPrecedence"/>. Within one precedence, and for
    /// every other type, a relay's copy (<see cref="RelaysOf"/>) ranks below any other: a relay is a
    /// pipe, so the record belongs to the source it would otherwise hide. A carb intake Google Health
    /// wrote for a food log ranks below a relay's copy too: it is a log typed by hand, and a loop reads
    /// only some of them (<see cref="FoodLogCarbs"/>), so the carbs a pump or loop recorded lead the
    /// group, also when they reach Nocturne through a relay.
    /// </summary>
    /// <param name="recordType">The record's type.</param>
    /// <param name="criteria">The record's criteria, or null when it is not known.</param>
    /// <param name="dataSource">The record's source.</param>
    internal static int RankOf(RecordType recordType, MatchCriteria? criteria, string? dataSource) =>
        (recordType == RecordType.DeviceEvent && criteria is not null && TryKind(criteria, out var eventType)
            ? DeviceEventPrecedence.Rank(eventType, dataSource, criteria.Inferred)
            : DeviceEventPrecedence.PersonsEntry) * 3
        + (recordType == RecordType.CarbIntake && dataSource == DataSources.GoogleHealthConnector ? 2
            : IsRelayCopy(recordType, dataSource) ? 1
            : 0);

    /// <summary>The sources whose copy of a <paramref name="recordType"/> record ranks below any other.</summary>
    internal static FrozenSet<string> RelaysOf(RecordType recordType) =>
        recordType == RecordType.SensorGlucose ? DataSources.GlucoseRelayConnectors : DataSources.RelayConnectors;

    private static bool IsRelayCopy(RecordType recordType, string? dataSource) =>
        dataSource is not null && RelaysOf(recordType).Contains(dataSource);

    private static bool TryKind(MatchCriteria criteria, out DeviceEventType kind) =>
        Enum.TryParse(criteria.EventType, ignoreCase: true, out kind);

    /// <summary>How far apart an inferred change and a recorded record of it can lie (<see cref="InferredDeviceChanges.Reach"/>).</summary>
    internal static readonly long InferenceWindowMillis = (long)InferredDeviceChanges.Reach.TotalMilliseconds;

    /// <summary>
    /// Whether two device events, one inferred and one not, are one change: the recorded one is of a
    /// kind the inferred one can stand for (<see cref="InferredDeviceChanges.IsSameChange"/>) and lies in
    /// its span (<see cref="InferredDeviceChanges.IsWithinSpan"/>). Two recorded events, or two inferred
    /// ones, never match here.
    /// </summary>
    internal static bool InferenceMatch(MatchCriteria a, long aMills, MatchCriteria b, long bMills)
    {
        if (a.Inferred == b.Inferred)
            return false;

        var (inferred, inferredAt, recorded, recordedAt) = a.Inferred ? (a, aMills, b, bMills) : (b, bMills, a, aMills);
        return TryKind(inferred, out var inferredType)
               && TryKind(recorded, out var recordedType)
               && InferredDeviceChanges.IsSameChange(inferredType, recordedType)
               && InferredDeviceChanges.IsWithinSpan(inferredAt, inferred.LatestPossibleMills, recordedAt);
    }

    internal static int LowerBoundTimestamp(long[] sortedTimestamps, long value)
    {
        int lo = 0, hi = sortedTimestamps.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (sortedTimestamps[mid] < value) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    internal static int UpperBoundTimestamp(long[] sortedTimestamps, long value)
    {
        int lo = 0, hi = sortedTimestamps.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (sortedTimestamps[mid] <= value) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>
    /// True when two temp basal durations describe one delivery. Both must be known: an open-ended
    /// temp basal carries no duration, and admitting a null would reduce the wide comparison to
    /// rate alone, which for a stream that repeats the same rate all day is no evidence at all.
    /// </summary>
    internal static bool DurationsAgree(TimeSpan? a, TimeSpan? b) =>
        a.HasValue && b.HasValue && (a.Value - b.Value).Duration() <= ExactDurationTolerance;

    /// <summary>
    /// Per-type value comparison shared by the tight and wide paths. With <paramref name="exact"/>
    /// the criteria tolerances are replaced by equality, since a tolerance-based match minutes
    /// away from the record risks hiding a distinct real dose, and each type adds whatever the wide
    /// window needs to keep the comparison meaningful over ten minutes.
    /// <para>
    /// Internal so the exact-mode type guard can be pinned directly: every caller reaches it
    /// through a <see cref="WideMatchableTypes"/> check already, so the guard is unreachable from
    /// the public surface and would otherwise be an untestable defence.
    /// </para>
    /// </summary>
    internal static bool CriteriaMatch(RecordType recordType, MatchCriteria a, MatchCriteria b, bool exact = false)
    {
        if (exact && !WideMatchableTypes.Contains(recordType))
            return false;

        bool Agree(double aValue, double bValue, double aTolerance, double bTolerance) =>
            PumpStep.Within(aValue, bValue, exact ? 0 : Math.Max(aTolerance, bTolerance));

        return recordType switch
        {
            // An open-ended temp basal carries no duration, and null == null would quietly reduce
            // the exact comparison to rate alone; both intervals must be known. The tight path
            // still never pairs an open-ended temp with a timed one: a legacy cancel maps to an
            // open-ended 0 U/h, which a real timed 0 U/h temp beside it would otherwise absorb.
            RecordType.TempBasal => a.Rate.HasValue && b.Rate.HasValue
                && Agree(a.Rate.Value, b.Rate.Value, a.RateTolerance, b.RateTolerance)
                && (exact ? DurationsAgree(a.Duration, b.Duration) : a.Duration.HasValue == b.Duration.HasValue),
            RecordType.SensorGlucose or RecordType.BGCheck => a.GlucoseValue.HasValue && b.GlucoseValue.HasValue
                && Agree(a.GlucoseValue.Value, b.GlucoseValue.Value, a.GlucoseTolerance, b.GlucoseTolerance),
            RecordType.Bolus => a.Insulin.HasValue && b.Insulin.HasValue
                && Agree(a.Insulin.Value, b.Insulin.Value, a.InsulinTolerance, b.InsulinTolerance),
            RecordType.CarbIntake => a.Carbs.HasValue && b.Carbs.HasValue
                && Agree(a.Carbs.Value, b.Carbs.Value, a.CarbsTolerance, b.CarbsTolerance),
            // A correction-only calculation has no carb input, which the mapper reports as 0, so
            // every such calculation in a ten-minute span would compare exactly equal to every
            // other. Only a calculation that actually carries carbs can wide-match.
            RecordType.BolusCalculation => a.Carbs.HasValue && b.Carbs.HasValue
                && Agree(a.Carbs.Value, b.Carbs.Value, a.CarbsTolerance, b.CarbsTolerance)
                && (!exact || (a.Carbs.Value > 0 && b.Carbs.Value > 0)),
            // The event type is the whole value here, so an absent one leaves nothing to compare and
            // every such event in the window would read as equal to every other.
            // Distinguishing two same-type events relies on the single-candidate and disjoint-source
            // guards instead: when a type genuinely repeats within ten minutes both connectors
            // report both occurrences, which puts two candidates in range and refuses the match.
            RecordType.DeviceEvent => !string.IsNullOrEmpty(a.EventType)
                && string.Equals(a.EventType, b.EventType, StringComparison.OrdinalIgnoreCase),
            RecordType.Note => a.Text is not null && string.Equals(a.Text, b.Text, StringComparison.Ordinal),
            // An unparseable category maps to null, so null == null would collapse every state span
            // whose category the mapper could not read into one group. The states must agree
            // outright: treating an absent one as a wildcard makes the result depend on which span
            // is the argument, and the merge pass compares stored spans in both orders.
            RecordType.StateSpan => a.Category.HasValue && a.Category == b.Category
                && string.Equals(a.State, b.State, StringComparison.OrdinalIgnoreCase)
                && a.Metadata.IsSamePresetAs(b.Metadata),
            _ => false
        };
    }
}
