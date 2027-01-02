using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IDecomposedActivityKeys"/> over the activity state spans, heart rates, step counts and
/// sleep sessions, one context of the scope's reader per call. A span is an activity's only when an
/// activity wrote it (<see cref="StateSpanOrigin.WrittenFromActivity"/>): an exercise treatment is stored
/// in the same categories under the same source.
/// </summary>
public sealed class DecomposedActivityKeys(
    INocturneDbContextFactory contexts, TimeProvider time, IRecordChangePublisher? changes = null,
    ILogger<DecomposedActivityKeys>? logger = null) : IDecomposedActivityKeys
{
    /// <inheritdoc />
    public async Task<HeldLegacyIds> GetHeldLegacyIdsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        HashSet<string> wanted = [.. legacyIds];
        if (wanted.Count == 0)
            return HeldLegacyIds.None;

        await using var db = await contexts.CreateAsync(ct);
        var blocks = RecreationBlocks<string>.From(
        [
            .. (await db.GetBlockingLegacyIdsAsync<StateSpanEntity>(wanted, ct)).Rows(),
            .. (await db.GetBlockingOriginalIdsAsync<HeartRateEntity>(wanted, ct)).Rows(),
            .. (await db.GetBlockingOriginalIdsAsync<StepCountEntity>(wanted, ct)).Rows(),
            .. (await db.GetBlockingOriginalIdsAsync<SleepSessionEntity>(
                wanted, s => s.Source == ActivityStateSpanMapper.StoredSleepSessionSource,
                blocksFrom: ActivityStateSpanMapper.StoredSleepSessionSource, ct)).Rows(),
        ]);
        return blocks.ToHeldLegacyIds();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string?>>> GetFingerprintsFromSourceAsync(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        string[] keys = [.. legacyIds];
        await using var db = await contexts.CreateAsync(ct);
        List<(string Id, string? Fingerprint)> stored =
        [
            .. await Spans(db).FingerprintsFromSourceAsync(SourcedLegacyRows.Spans, source, keys, ct),
            .. await db.HeartRates.FingerprintsFromSourceAsync(SourcedLegacyRows.Original<HeartRateEntity>(), source, keys, ct),
            .. await db.StepCounts.FingerprintsFromSourceAsync(SourcedLegacyRows.Original<StepCountEntity>(), source, keys, ct),
            .. await Sessions(db).FingerprintsFromSourceAsync(SessionKey, source, keys, ct),
        ];

        return stored.GroupBy(r => r.Id, StringComparer.Ordinal).ToDictionary(
            g => g.Key, IReadOnlyList<string?> (g) => [.. g.Select(r => r.Fingerprint)], StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task StampUnfingerprintedAsync(
        string source, IReadOnlyDictionary<string, string> fingerprints, CancellationToken ct = default)
    {
        if (fingerprints.Count == 0)
            return;

        string[] ids = [.. fingerprints.Keys];
        string[] values = [.. ids.Select(id => fingerprints[id])];
        await using var db = await contexts.CreateAsync(ct);
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.PlanForEachArrayAsync(ids.Length, ct);
            await Spans(db).StampUnfingerprintedAsync(SourcedLegacyRows.Spans, source, ids, values, ct);
            await db.HeartRates.StampUnfingerprintedAsync(SourcedLegacyRows.Original<HeartRateEntity>(), source, ids, values, ct);
            await db.StepCounts.StampUnfingerprintedAsync(SourcedLegacyRows.Original<StepCountEntity>(), source, ids, values, ct);
            await Sessions(db).StampUnfingerprintedAsync(SessionKey, source, ids, values, ct);
            await transaction.CommitAsync(ct);
        });
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, DateTime>> GetStoredFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        // The delete below spares a span that a person moved, so it is not named as one the source can lose.
        var spans = Spans(db).AsNoTracking().Where(s => s.StartTimestamp >= from && s.StartTimestamp <= to)
            .Where(s => s.Source == source);
        var moved = await DecomposedTreatmentTables.SpansMovedByAPersonAsync(db, spans, ct);
        List<StoredLegacyId> stored =
        [
            .. await spans.Where(s => !moved.Contains(s.Id)).StoredFromSource(SourcedLegacyRows.Spans, source).ToListAsync(ct),
            .. await db.HeartRates.AsNoTracking().Where(h => h.Timestamp >= from && h.Timestamp <= to)
                .StoredFromSource(SourcedLegacyRows.Original<HeartRateEntity>(), source).ToListAsync(ct),
            .. await db.StepCounts.AsNoTracking().Where(s => s.Timestamp >= from && s.Timestamp <= to)
                .StoredFromSource(SourcedLegacyRows.Original<StepCountEntity>(), source).ToListAsync(ct),
            .. await Sessions(db).AsNoTracking().Where(s => s.StartTime >= from && s.StartTime <= to)
                .StoredFromSource(SessionKey, source).ToListAsync(ct),
        ];

        var byId = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var row in stored)
            byId.TryAdd(row.LegacyId, row.At);
        return byId;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The four tables are swept in one transaction, so a failure on a later table leaves none of an
    /// activity's rows deleted.
    /// </remarks>
    public async Task<IReadOnlySet<string>> DeleteFromSourceAsync(
        string source, IReadOnlySet<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return new HashSet<string>();

        string[] keys = [.. ids];
        var scope = $"data_source={source};legacy_id={string.Join(",", keys)}";
        await using var db = await contexts.CreateAsync(ct);
        var reopened = new HashSet<Guid>();
        var (deleted, written) = await db.ExecuteInTransactionAsync(async token =>
        {
            var spans = Spans(db).FromSource(SourcedLegacyRows.Spans, source, keys);
            await DecomposedTreatmentTables.LockSpansAsync(db, keys, token);
            var moved = await DecomposedTreatmentTables.SpansMovedByAPersonAsync(db, spans, token);
            spans = spans.Where(s => !moved.Contains(s.Id));
            var heartRates = db.HeartRates.FromSource(SourcedLegacyRows.Original<HeartRateEntity>(), source, keys);
            var stepCounts = db.StepCounts.FromSource(SourcedLegacyRows.Original<StepCountEntity>(), source, keys);
            var sessions = Sessions(db).FromSource(SessionKey, source, keys);
            HashSet<string> removed =
            [
                .. await spans.Select(s => s.LegacyId!).ToListAsync(token),
                .. await heartRates.Select(h => h.OriginalId!).ToListAsync(token),
                .. await stepCounts.Select(s => s.OriginalId!).ToListAsync(token),
                .. await sessions.Select(s => s.OriginalId!).ToListAsync(token),
            ];

            List<Type> tables = [];
            if (await db.AuditedSoftDeleteAsync(spans, db.AuditContext, scope, reopened: reopened, ct: token) > 0)
                tables.Add(typeof(StateSpan));
            if (await db.AuditedSoftDeleteAsync(heartRates, db.AuditContext, scope, ct: token) > 0)
                tables.Add(typeof(HeartRate));
            if (await db.AuditedSoftDeleteAsync(stepCounts, db.AuditContext, scope, ct: token) > 0)
                tables.Add(typeof(StepCount));
            if (await db.AuditedSoftDeleteAsync(sessions, db.AuditContext, scope, ct: token) > 0)
                tables.Add(typeof(SleepSession));
            return (removed, tables);
        }, ct: ct);

        if (written.Count > 0)
            await changes.PublishWrittenAsync(written);
        await ReopenedSpans.AnnounceAsync(db, reopened, changes, logger);

        return deleted;
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> WithdrawUneditedSpansAsync(
        string source, IReadOnlySet<string> ids, DateTime? auditedSince, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return new HashSet<string>();

        string[] keys = [.. ids];
        await using var db = await contexts.CreateAsync(ct);
        var reopened = new HashSet<Guid>();
        var deleted = await db.ExecuteInTransactionAsync(async token =>
        {
            reopened.Clear();
            var spans = await StateSpanWithdrawal.DeleteUneditedAsync(
                db, Spans(db).FromSource(SourcedLegacyRows.Spans, source, keys), auditedSince, db.AuditContext,
                $"data_source={source};legacy_id={string.Join(",", keys)}", reopened, token);
            return spans;
        }, ct: ct);

        if (deleted.Count > 0 && changes is not null)
            await changes.PublishAsync(
                RecordsChanged.Of(WriteOrigin.Live, deleted: deleted.Select(StateSpanMapper.ToDomainModel).ToList()), CancellationToken.None);
        await ReopenedSpans.AnnounceAsync(db, reopened, changes, logger);

        return deleted.Select(s => s.LegacyId!).ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string?>> GetHeldUpstreamAsync(
        IReadOnlyCollection<string> ids, bool orHeldBefore = false, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return new Dictionary<string, string?>();

        var forms = LegacyIdCase.LookupForms(ids);
        var rowIds = WriteBackSendAcceptedQuery.RowIds(ids);
        await using var db = await contexts.CreateAsync(ct);
        var rows = await db.ReadPlannedForAsync(ids.Count, async token =>
        {
            List<HeldRow> named =
            [
                .. await Asked(Spans(db).Where(s => (s.LegacyId != null && forms.Contains(s.LegacyId)) || rowIds.Contains(s.Id)))
                    .Select(s => new HeldRow(s.Id, s.LegacyId, s.Source, s.WriteBackSentFingerprint)).ToListAsync(token),
                .. await FromAsync(db.HeartRates, h => new HeldRow(h.Id, h.OriginalId, h.DataSource, h.WriteBackSentFingerprint), token),
                .. await FromAsync(db.StepCounts, c => new HeldRow(c.Id, c.OriginalId, c.DataSource, c.WriteBackSentFingerprint), token),
                .. await FromAsync(Sessions(db), s => new HeldRow(s.Id, s.OriginalId, s.DataSource, s.WriteBackSentFingerprint), token),
            ];
            return named.Where(row => row.Kept is not null || DataSources.IsOfANightscoutSite(row.Source)).ToList();
        }, ct);

        var byName = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            byName.TryAdd(row.Id.ToString(), row.Kept);
            if (LegacyIdCase.Stored(row.Key) is { } key)
                byName.TryAdd(key, row.Kept);
        }

        return ids.Distinct(StringComparer.Ordinal).Where(id => byName.ContainsKey(LegacyIdCase.Stored(id)!))
            .ToDictionary(id => id, id => byName[LegacyIdCase.Stored(id)!], StringComparer.Ordinal);

        Task<List<HeldRow>> FromAsync<T>(IQueryable<T> live, Expression<Func<T, HeldRow>> read, CancellationToken token)
            where T : class, IOriginalIdentified, IWriteBackFingerprinted =>
            Asked(live.Where(r => (r.OriginalId != null && forms.Contains(r.OriginalId)) || rowIds.Contains(r.Id))).Select(read).ToListAsync(token);

        IQueryable<T> Asked<T>(IQueryable<T> named) where T : class, IWriteBackFingerprinted =>
            orHeldBefore ? named.AsNoTracking() : named.AsNoTracking().WhereSendAccepted();
    }

    /// <param name="Id">The row's uuid.</param>
    /// <param name="Key">Its legacy id.</param>
    /// <param name="Source">Its source.</param>
    /// <param name="Kept">What it keeps of its sends (<see cref="WriteBackFingerprint.Stored"/>).</param>
    private sealed record HeldRow(Guid Id, string? Key, string? Source, string? Kept);

    /// <inheritdoc />
    public async Task<IEnumerable<WriteBackSendable>> GetLegacyIdsWriteBackMaySendAsync(
        IReadOnlyCollection<string> legacyIds, string skippedSource, CancellationToken ct = default)
    {
        if (legacyIds.Count == 0)
            return [];

        await using var db = await contexts.CreateAsync(ct);
        var ids = LegacyIdCase.LookupForms(legacyIds);
        List<LegacyWireIdLookups.WriteBackCandidate> fingerprinted =
        [
            .. await Named(db.HeartRates, ids).Select(r => Candidate(r.OriginalId!, r.Id, r.DataSource, r.WriteBackSentFingerprint)).ToListAsync(ct),
            .. await Named(db.StepCounts, ids).Select(r => Candidate(r.OriginalId!, r.Id, r.DataSource, r.WriteBackSentFingerprint)).ToListAsync(ct),
            .. await Named(Sessions(db), ids).Select(r => Candidate(r.OriginalId!, r.Id, r.DataSource, r.WriteBackSentFingerprint)).ToListAsync(ct),
        ];
        return
        [
            .. await StateSpanLegacyKeys.WriteBackMaySendAsync(
                StateSpanRepository.Activities(db.StateSpans.IncludingDeleted().AsNoTracking()), legacyIds, skippedSource, ct),
            .. LegacyWireIdLookups.WriteBackMaySend(fingerprinted, skippedSource)
                .Select(r => new WriteBackSendable(r.LegacyId, r.Source, r.SentFingerprint)),
        ];
    }

    /// <summary>The live rows among <paramref name="ids"/> of a table no live write marks (<see cref="IWriteBackTracked"/>).</summary>
    private static IQueryable<T> Named<T>(IQueryable<T> rows, IReadOnlyList<string> ids)
        where T : class, IOriginalIdentified, IWriteBackFingerprinted =>
        rows.AsNoTracking().Where(r => ids.Contains(r.OriginalId!));

    /// <summary>
    /// A row of a table no live write marks, as never written live: one that keeps nothing was never sent,
    /// whoever wrote it.
    /// </summary>
    private static LegacyWireIdLookups.WriteBackCandidate Candidate(string originalId, Guid id, string? source, string? fingerprint) =>
        new(originalId, id, source, DeletedAt: null, WrittenLive: false, fingerprint);

    private static SourcedKey<SleepSessionEntity> SessionKey { get; } = new(s => s.OriginalId, s => s.DataSource, s => s.StartTime);

    private static IQueryable<SleepSessionEntity> Sessions(NocturneDbContext db) =>
        db.SleepSessions.Where(s => s.Source == ActivityStateSpanMapper.StoredSleepSessionSource);

    /// <inheritdoc />
    public async Task<IEnumerable<UnkeyedOwnId>> FindUnkeyedOwnIdsAsync(
        IReadOnlyCollection<string> ids, string skippedSource, CancellationToken ct = default)
    {
        var names = Uuids(ids);
        if (names.Count == 0)
            return [];

        await using var db = await contexts.CreateAsync(ct);
        return (await Unkeyed(db, names.Keys).AsNoTracking()
                .Select(s => new { s.Id, s.Source, s.DeletedAt, s.WrittenLive, s.WriteBackSentFingerprint })
                .ToListAsync(ct))
            .Select(s => new UnkeyedOwnId(
                names[s.Id],
                LegacyWireIdLookups.MaySend(s.WriteBackSentFingerprint, s.WrittenLive, s.Source, skippedSource),
                s.Source, s.WriteBackSentFingerprint, s.DeletedAt is null))
            .Concat(await UnkeyedSeriesAsync(db.HeartRates, names, ct))
            .Concat(await UnkeyedSeriesAsync(db.StepCounts, names, ct))
            .ToList();
    }

    /// <summary>
    /// The rows of a health series that hold no id of their own, which go upstream under their uuid. A deleted one
    /// is among them, so a copy still held upstream does not bring it back.
    /// </summary>
    private static async Task<IEnumerable<UnkeyedOwnId>> UnkeyedSeriesAsync<T>(
        IQueryable<T> rows, Dictionary<Guid, string> names, CancellationToken ct)
        where T : class, IOriginalIdentified, IWriteBackFingerprinted, ISyncDedupable, ISoftDeletable =>
        (await rows.IncludingDeleted().AsNoTracking().Where(r => r.OriginalId == null && names.Keys.Contains(r.Id))
            .Select(r => new { r.Id, r.DataSource, r.WriteBackSentFingerprint, r.DeletedAt })
            .ToListAsync(ct))
        .Select(r => new UnkeyedOwnId(
            names[r.Id], r.WriteBackSentFingerprint is not null, r.DataSource, r.WriteBackSentFingerprint, r.DeletedAt is null));

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<string>> AdoptOwnIdsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        var names = Uuids(ids);
        if (names.Count == 0)
            return [];

        await using var db = await contexts.CreateAsync(ct);
        var spans = await Unkeyed(db, names.Keys).ToListAsync(ct);
        foreach (var span in spans)
            span.LegacyId = names[span.Id];
        await db.SaveChangesAsync(ct);
        return
        [
            .. spans.Select(s => s.LegacyId!),
            .. (await UnkeyedSeriesAsync(db.HeartRates, names, ct)).Select(r => r.WireId),
            .. (await UnkeyedSeriesAsync(db.StepCounts, names, ct)).Select(r => r.WireId),
        ];
    }

    private static Dictionary<Guid, string> Uuids(IEnumerable<string> ids)
    {
        var names = new Dictionary<Guid, string>();
        foreach (var id in ids)
            if (Guid.TryParse(id, out var uuid))
                names.TryAdd(uuid, id);
        return names;
    }

    private static IQueryable<StateSpanEntity> Unkeyed(NocturneDbContext db, IReadOnlyCollection<Guid> ids) =>
        StateSpanRepository.Activities(db.StateSpans.IncludingDeleted()).Where(s => s.LegacyId == null && ids.Contains(s.Id));

    /// <inheritdoc />
    public async Task<IReadOnlyList<RowOfDelete>> GetRowsOfDeleteAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var forms = LegacyIdCase.LookupForms(ids);
        var rowIds = WriteBackSendAcceptedQuery.RowIds(ids);
        return
        [
            .. await db.RowsOfDeleteAsync(
                Spans(db), s => (s.LegacyId != null && forms.Contains(s.LegacyId)) || rowIds.Contains(s.Id),
                s => new KeyValuePair<Guid, string?>(s.Id, s.LegacyId), ct),
            .. await FromAsync(db.HeartRates), .. await FromAsync(db.StepCounts), .. await FromAsync(Sessions(db)),
        ];

        Task<IEnumerable<RowOfDelete>> FromAsync<T>(IQueryable<T> live) where T : class, IOriginalIdentified, IWriteBackFingerprinted =>
            db.RowsOfDeleteAsync(
                live, r => (r.OriginalId != null && forms.Contains(r.OriginalId)) || rowIds.Contains(r.Id),
                r => new KeyValuePair<Guid, string?>(r.Id, r.OriginalId), ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SentDocument>> GetSentDocumentsOfDeletedAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        List<SentDocument> documents =
        [
            .. await db.SentDocumentsOfDeletedAsync(
                Spans(db), rowIds,
                s => new KeptSend(s.Id, s.LegacyId, s.Source, s.WriteBackSentFingerprint!)
                    { DeletedByPerson = EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty) },
                ct),
            .. await FromAsync(db.HeartRates), .. await FromAsync(db.StepCounts),
            .. await db.SentDocumentsOfDeletedAsync(
                Sessions(db), rowIds,
                s => new KeptSend(s.Id, s.OriginalId, s.DataSource, s.WriteBackSentFingerprint!)
                    { DeletedByPerson = EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty) },
                ct),
        ];
        return [.. documents.Distinct()];

        Task<IEnumerable<SentDocument>> FromAsync<T>(IQueryable<T> rows)
            where T : class, IOriginalIdentified, IWriteBackFingerprinted, ISyncDedupable, ISoftDeletable =>
            db.SentDocumentsOfDeletedAsync(
                rows, rowIds,
                r => new KeptSend(r.Id, r.OriginalId, r.DataSource, r.WriteBackSentFingerprint!)
                { DeletedByPerson = EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty) },
                ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SentDocument>> GetDocumentsOfOvertakenAsync(string key, CancellationToken ct = default)
    {
        var forms = LegacyIdCase.LookupForms(key);
        var rowIds = WriteBackSendAcceptedQuery.RowIds([key]);
        await using var db = await contexts.CreateAsync(ct);
        return await this.DocumentsOfOvertakenAsync(db, key,
        [
            StateSpanRepository.Activities(db.StateSpans.IncludingDeleted())
                .Where(s => (s.LegacyId != null && forms.Contains(s.LegacyId)) || rowIds.Contains(s.Id))
                .Select(s => new NamedRow(s.Id, s.Source, s.DeletedAt)),
            Named(db.HeartRates).Select(h => new NamedRow(h.Id, h.DataSource, h.DeletedAt)),
            Named(db.StepCounts).Select(s => new NamedRow(s.Id, s.DataSource, s.DeletedAt)),
            Named(Sessions(db)).Select(s => new NamedRow(s.Id, s.DataSource, s.DeletedAt)),
        ], ct);

        IQueryable<T> Named<T>(IQueryable<T> rows) where T : class, IOriginalIdentified, ISoftDeletable =>
            rows.IncludingDeleted().Where(r => (r.OriginalId != null && forms.Contains(r.OriginalId)) || rowIds.Contains(r.Id));
    }

    /// <inheritdoc />
    public Task<bool> RecordRemovalAsync(string key, Func<Task<bool>> remove, CancellationToken ct = default)
    {
        var forms = LegacyIdCase.LookupForms(key);
        var rowIds = WriteBackSendAcceptedQuery.RowIds([key]);
        return WriteBackSentStamp.RemovingAsync(contexts, remove, async (db, token) =>
        [
            await WriteBackSentStamp.RemovalAsync(
                Spans(db).Where(s => (s.LegacyId != null && forms.Contains(s.LegacyId)) || rowIds.Contains(s.Id)), time, token),
            await ReadAsync(db.HeartRates, token), await ReadAsync(db.StepCounts, token), await ReadAsync(Sessions(db), token),
        ], ct);

        Task<Func<CancellationToken, Task>> ReadAsync<T>(IQueryable<T> rows, CancellationToken token)
            where T : class, IOriginalIdentified, IWriteBackFingerprinted, ISoftDeletable =>
            WriteBackSentStamp.RemovalAsync(
                rows.Where(r => (r.OriginalId != null && forms.Contains(r.OriginalId)) || rowIds.Contains(r.Id)), time, token);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Every table an activity is stored in keeps what was sent, since an edit by id reaches each: a span, a
    /// sleep session by its uuid (<c>ActivityService.UpdateActivityAsync</c>), and a heart rate, step count or
    /// sleep session by its original id, which a v1 PUT or a re-send of the activity upserts.
    /// </remarks>
    public Task RecordSentAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => StampAsync(records, WriteBackSentStamp.Accepted, ct, deletedToo: true);

    /// <inheritdoc />
    public Task RecordAppliedAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => StampAsync(records, WriteBackSentStamp.Applied, ct);

    /// <inheritdoc />
    public Task RecordSendingAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => StampAsync(records, WriteBackSentStamp.Sending, ct);

    private Task StampAsync(
        IReadOnlyList<WriteBackSentRecord> records,
        Func<string?, WriteBackSentRecord, DateTimeOffset, string?> next,
        CancellationToken ct,
        bool deletedToo = false)
        => WriteBackSentStamp.RunAsync(
            contexts, time, records, next, async (db, stamp, token) =>
            {
                await WriteAsync(deleted: null);
                if (deletedToo && stamp.Unwritten() is { Any: true } deleted)
                    await WriteAsync(deleted);

                async Task WriteAsync(WriteBackSentStamp.RowNames? deleted)
                {
                    await stamp.WriteAsync(Spans(db), token, deleted);
                    await stamp.WriteByOriginalIdAsync(db.HeartRates, token, deleted);
                    await stamp.WriteByOriginalIdAsync(db.StepCounts, token, deleted);
                    await stamp.WriteByOriginalIdAsync(Sessions(db), token, deleted);
                }
            }, ct);

    private static IQueryable<StateSpanEntity> Spans(NocturneDbContext db) => StateSpanRepository.Activities(db.StateSpans);
}
