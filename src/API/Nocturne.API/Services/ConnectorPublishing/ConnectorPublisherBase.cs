using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Uploads;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Logging;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
/// The write shape every connector publisher shares: materialise the batch, skip an empty one,
/// purify its free text, bulk-create it under system audit attribution, and report a store failure as
/// <c>false</c>. A record that can never be stored is refused alone (<see cref="RefuseAsync{TRecord}"/>). Any other
/// exception is a defect and reaches the connector's run.
/// </summary>
internal abstract class ConnectorPublisherBase
{
    private readonly IAuditContext _auditContext;
    private readonly PublishSkipTally _skips;
    private readonly IDocumentProcessingService _processing;
    private readonly IRejectedUploadRecorder? _rejected;
    private readonly TreatmentTelling? _telling;
    private readonly ITreatmentService? _treatments;

    protected ConnectorPublisherBase(
        IAuditContext auditContext, PublishSkipTally skips, ITenantAccessor tenantAccessor,
        IDocumentProcessingService processing, ILogger logger, IRejectedUploadRecorder? rejected = null,
        TreatmentTelling? telling = null, ITreatmentService? treatments = null)
    {
        _rejected = rejected;
        _telling = telling;
        _treatments = treatments;
        _processing = processing ?? throw new ArgumentNullException(nameof(processing));
        _auditContext = auditContext ?? throw new ArgumentNullException(nameof(auditContext));
        _skips = skips ?? throw new ArgumentNullException(nameof(skips));
        TenantAccessor = tenantAccessor ?? throw new ArgumentNullException(nameof(tenantAccessor));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected ILogger Logger { get; }

    /// <summary>
    /// Purifies every string of each of <paramref name="records"/> in place, as Nightscout 15.0.9's storage
    /// adapters purify what any writer stores. A connector's own bookkeeping that reads the upstream record
    /// (its fingerprint) takes it before this.
    /// </summary>
    protected void Purify<TRecord>(IEnumerable<TRecord> records) => _processing.PurifyDocuments(records.Cast<object>());

    protected ITenantAccessor TenantAccessor { get; }

    /// <summary>
    /// System attribution for a write this base does not itself perform — an upsert loop rather
    /// than a bulk create. Same scope <see cref="PublishAsync"/> writes under, so a connector write
    /// is never attributed to whichever user's request happened to trigger the sync, and v1 and v3 clients are told of it
    /// as of a sync (<see cref="TreatmentTelling.OfASync"/>).
    /// </summary>
    protected IDisposable PushSystemAudit() => new SyncWrite(SystemAuditScope.Push(_auditContext), _telling?.OfASync());

    /// <summary>As <see cref="PushSystemAudit"/>, for a write whose service attributes it itself.</summary>
    protected IDisposable? TellAsASync() => _telling?.OfASync();

    private sealed class SyncWrite(IDisposable audit, IDisposable? telling) : IDisposable
    {
        public void Dispose()
        {
            telling?.Dispose();
            audit.Dispose();
        }
    }

    /// <summary>
    /// Runs <paramref name="delete"/> over <paramref name="legacyIds"/> in parts that name each row they delete. A delete of
    /// more rows than <see cref="BulkDeleteLimits.NamedRows"/> names none, so the documents
    /// upstream holds of them would stay, and a copy that takes the place of a deleted one would not be announced.
    /// </summary>
    protected static async Task<int> InPartsAsync(IReadOnlyCollection<string> legacyIds, Func<IReadOnlySet<string>, Task<int>> delete)
    {
        var deleted = 0;
        foreach (var part in legacyIds.Distinct(StringComparer.Ordinal).Chunk(BulkDeleteLimits.NamedRows))
            deleted += await delete(part.ToHashSet(StringComparer.Ordinal));
        return deleted;
    }

    /// <summary>
    /// Records what a write this base does not itself perform left out because the user had deleted
    /// it, as <see cref="PublishAsync"/> does for its own.
    /// </summary>
    protected void RecordSkippedDeleted(int count) => _skips.AddSkippedDeleted(count);

    protected void RecordRefused(int count) => _skips.AddRefused(count);

    /// <summary>
    /// Counts <paramref name="refused"/> in the sync and keeps the cause of each in the rejected uploads, where the
    /// sync's own message sends the owner.
    /// </summary>
    protected async Task RefuseAsync<TRecord>(
        IReadOnlyList<BulkWriteRejection<TRecord>> refused, Func<BulkWriteRejection<TRecord>, RefusedUpload> causeOf)
    {
        RecordRefused(refused.Count);
        await UnstorableText.RecordAsync(refused, causeOf, _rejected);
    }

    /// <summary>
    /// The records of <paramref name="records"/> that <paramref name="reasonFor"/> gives no reason to refuse. The others
    /// are refused (<see cref="RefuseAsync{TRecord}"/>).
    /// </summary>
    protected async Task<List<TRecord>> WithoutRefusedAsync<TRecord>(
        IReadOnlyList<TRecord> records, Func<TRecord, string?> reasonFor, Func<BulkWriteRejection<TRecord>, RefusedUpload> causeOf)
    {
        var (storable, refused) = UnstorableText.Split(records, reasonFor);
        await RefuseAsync(refused, causeOf);
        return storable;
    }

    /// <summary>
    /// <see cref="StoreRefusal.WriteEachRefusedAloneAsync{T, TResult}"/> over <paramref name="records"/>, with each record
    /// the store refuses refused (<see cref="RefuseAsync{TRecord}"/>).
    /// </summary>
    protected async Task<IReadOnlyList<TResult>> WriteRefusingAsync<TRecord, TResult>(
        IReadOnlyList<TRecord> records, string source, Func<IReadOnlyList<TRecord>, Task<TResult>> write)
    {
        var refused = new List<BulkWriteRejection<TRecord>>();
        try
        {
            return await StoreRefusal.WriteEachRefusedAloneAsync(records, write, (record, refusal) =>
            {
                var reason = StoreRefusal.ReasonFor(refusal)!;
                Logger.LogRefused(typeof(TRecord).Name, reason, source, refusal);
                refused.Add(new BulkWriteRejection<TRecord>(refused.Count, record, reason));
            });
        }
        finally
        {
            await RefuseAsync(refused, r => UnstorableText.Of(r, source));
        }
    }

    /// <summary><see cref="WriteRefusingAsync{TRecord, TResult}"/> for a write that takes one record.</summary>
    protected Task WriteRefusingAsync<TRecord>(TRecord record, string source, Func<Task> write) =>
        WriteRefusingAsync<TRecord, bool>([record], source, async _ =>
        {
            await write();
            return true;
        });

    /// <summary>
    /// A failed publish reaches the connector only as <c>false</c>, so this is the one place the cause,
    /// and the tenant whose records did not land, are recorded.
    /// </summary>
    protected void LogPublishFailure<TRecord>(Exception ex, IReadOnlyCollection<TRecord> records, string source) =>
        Logger.LogError(
            ex,
            "Failed to publish {Count} {RecordType} records for {Source} in tenant {TenantId}",
            records.Count,
            typeof(TRecord).Name,
            source,
            TenantAccessor.IsResolved ? TenantAccessor.TenantId : null);

    /// <summary>
    /// <paramref name="records"/> are purified (<see cref="Purify{TRecord}"/>), and those with an identity that cannot be
    /// stored refused, before <paramref name="beforeWrite"/> runs: what it deletes stays deleted when the write fails.
    /// <paramref name="beforeWrite"/> runs inside the system audit scope: a preparation step that
    /// writes (an auto-created insulin, a reconcile of the source's window) is attributed to the sync,
    /// and a user-attributed delete would permanently block re-import. <paramref name="afterWrite"/> runs in the same scope
    /// on what the write returned, the rows it found unchanged among them; a store failure in it fails the publish, so
    /// the connector sends the batch again.
    /// </summary>
    protected async Task<bool> PublishAsync<TRecord>(
        IEnumerable<TRecord> records,
        IBulkCreateRepository<TRecord> repository,
        string source,
        WriteOrigin origin,
        CancellationToken ct,
        Func<List<TRecord>, Task>? beforeWrite = null,
        Func<BulkWrite<TRecord>, Task>? afterWrite = null)
        where TRecord : class, IV4Record
    {
        var recordType = typeof(TRecord).Name;
        var recordList = records.ToList();
        try
        {
            if (recordList.Count == 0) return true;

            Purify(recordList);
            recordList = await WithoutUnstorableAsync(recordList, source);
            if (recordList.Count == 0) return true;

            using (PushSystemAudit())
            {
                if (beforeWrite is not null)
                    await beforeWrite(recordList);

                var written = Together(await WriteRefusingAsync(
                    recordList, source, batch => SendingChangedAsync(() => repository.BulkCreateAsync(batch, origin, ct))));
                _skips.AddSkippedDeleted(written.SkippedDeleted);
                if (afterWrite is not null)
                    await afterWrite(written);
            }

            Logger.LogDebug(
                "Published {Count} {RecordType} records for {Source}", recordList.Count, recordType, source);
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, recordList, source);
            return false;
        }
    }

    /// <summary>
    /// The records of <paramref name="records"/> whose identities fit their columns
    /// (<see cref="UnstorableText.ReasonFor(IV4Record)"/>). The others are refused (<see cref="RefuseAsync{TRecord}"/>).
    /// </summary>
    protected Task<List<TRecord>> WithoutUnstorableAsync<TRecord>(IReadOnlyList<TRecord> records, string source)
        where TRecord : IV4Record =>
        WithoutRefusedAsync(records, r => UnstorableText.ReasonFor(r), r => UnstorableText.Of(r, source));

    /// <summary>
    /// Runs <paramref name="write"/> and sends upstream the treatments it changed in place
    /// (<see cref="ITreatmentService.SendChangedByConnectorAsync"/>), also when it failed after its commit: the next publish
    /// of them finds nothing changed.
    /// </summary>
    protected Task<BulkWrite<TRecord>> SendingChangedAsync<TRecord>(Func<Task<BulkWrite<TRecord>>> write)
        where TRecord : class, IV4Record =>
        CommittedWrite.HandingOnAsync(write, written =>
            _treatments is null || written.Updated.Count == 0
                ? Task.CompletedTask
                : _treatments.SendChangedByConnectorAsync(written.Updated));

    /// <inheritdoc cref="ITreatmentService.WritingByConnectorAsync"/>
    /// <remarks>An override that a device status reports ends one that a treatment started, so a status is written in it too.</remarks>
    protected Task<T> WritingAsync<T>(Func<Task<T>> change) =>
        _treatments is null ? change() : _treatments.WritingByConnectorAsync(change);

    /// <inheritdoc cref="ITreatmentService.SendActivitiesDeletedByConnectorAsync"/>
    protected Task SendActivitiesDeletedAsync(IReadOnlyCollection<RowOfDelete> deleted) =>
        _treatments?.SendActivitiesDeletedByConnectorAsync(deleted) ?? Task.CompletedTask;

    /// <inheritdoc cref="ITreatmentService.DeletingByConnectorAsync"/>
    protected async Task<T> DeletingAsync<T>(Func<Task<T>> delete)
    {
        using (PushSystemAudit())
            return _treatments is null ? await delete() : await _treatments.DeletingByConnectorAsync(delete);
    }

    private static BulkWrite<TRecord> Together<TRecord>(IReadOnlyList<BulkWrite<TRecord>> writes) =>
        writes is [var whole]
            ? whole
            : new BulkWrite<TRecord>([.. writes.SelectMany(w => w)], writes.Sum(w => w.SkippedDeleted))
            {
                Updated = [.. writes.SelectMany(w => w.Updated)],
                Unchanged = [.. writes.SelectMany(w => w.Unchanged)],
                HeldByAnother = [.. writes.SelectMany(w => w.HeldByAnother)],
            };

    /// <summary>
    /// Moves each live row of <paramref name="source"/> that a record of <paramref name="records"/> names
    /// by legacy id by <paramref name="redate"/> (<see cref="StoredRedate"/>), under the same system
    /// attribution as <see cref="PublishAsync"/>. <paramref name="beforeWrite"/> runs on the moved rows
    /// before any is written. They are written newest first, <see cref="StoredRedate.WriteChunk"/> to a
    /// transaction, so a run that stops leaves the older rows for the next one.
    /// With <paramref name="keyed"/> a record also names the row that holds its sync key: a row whose amount the source
    /// changed has a new one beside its first legacy id (<see cref="ISyncKeyedRepository{T}.ReplaceChangedAsync"/>).
    /// </summary>
    /// <remarks>
    /// A batch upsert inserts a row it does not find live, and the id of a system-deleted row then fails the
    /// whole batch. So each batch leaves out the rows deleted since they were read, and those stay deleted.
    /// </remarks>
    protected async Task<bool> RedateAsync<TRecord>(
        IEnumerable<TRecord> records,
        ILegacyKeyedRepository<TRecord> repository,
        string source,
        Func<TRecord, TRecord, bool> redate,
        CancellationToken ct,
        Func<List<TRecord>, CancellationToken, Task>? beforeWrite = null,
        WriteOrigin origin = WriteOrigin.Backfill,
        ISyncKeyedRepository<TRecord>? keyed = null)
        where TRecord : class, IV4Record
    {
        var moved = new List<TRecord>();
        try
        {
            using (PushSystemAudit())
            {
                moved.AddRange((await StoredRedate.ReadNamedAsync(repository, keyed, records, source, ct))
                    .Where(named => redate(named.Row, named.Record))
                    .Select(named => named.Row)
                    .OrderByDescending(row => row.Timestamp));
                if (moved.Count == 0)
                    return true;

                if (beforeWrite is not null)
                    await beforeWrite(moved, ct);
                foreach (var rows in moved.Chunk(StoredRedate.WriteChunk))
                {
                    var live = (await StoredRedate.ReadNamedAsync(repository, keyed, rows, source, ct))
                        .Select(named => named.Row.Id).ToHashSet();
                    await SendingChangedAsync(() => repository.BulkUpsertAsync(rows.Where(row => live.Contains(row.Id)), origin, ct));
                }
            }

            Logger.LogInformation(
                "Gave {Count} stored {RecordType} records of {Source} what the source now reads for them",
                moved.Count, typeof(TRecord).Name, source);
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, moved, source);
            return false;
        }
    }

    /// <summary>
    /// The fingerprint each of <paramref name="records"/> is written under, keyed as
    /// <see cref="Infrastructure.Data.Services.UpstreamFingerprintScope"/> reads it: by the record's
    /// own data source, else <paramref name="source"/>, and its id.
    /// </summary>
    protected static Dictionary<(string? Source, string LegacyId), string?> FingerprintsOf<TRecord>(
        IEnumerable<TRecord> records, string source, Func<TRecord, string?> sourceOf, Func<TRecord, string> fingerprint)
        where TRecord : ProcessableDocumentBase
    {
        var fingerprints = new Dictionary<(string? Source, string LegacyId), string?>();
        foreach (var record in records)
        {
            if (record.Id is { Length: > 0 } id)
                fingerprints[(sourceOf(record) ?? source, id)] = fingerprint(record);
        }

        return fingerprints;
    }

    /// <summary>
    /// The records of <paramref name="records"/> to write: one nothing holds when
    /// <paramref name="selectUnheld"/> says so, and one <paramref name="source"/> holds when
    /// <paramref name="alwaysWrite"/> says so or <see cref="RepublishByFingerprint"/> does. A record the user
    /// deleted, or one only another source holds, is left out. Rows that carry no fingerprint are stamped.
    /// What <paramref name="copies"/> says comes first: an upstream edit of a record write-back sent is written
    /// whoever holds it, and an echo never is.
    /// </summary>
    /// <param name="keys">The key store of the tables the record type is stored in.</param>
    /// <param name="source">The connector source whose rows carry the fingerprints.</param>
    /// <param name="records">The candidate records, each with an id.</param>
    /// <param name="copies">What each record is to the stored one it names; one it lacks is <see cref="PulledCopy.Unsent"/>.</param>
    /// <param name="extraKeys">Keys to look up beside each record's id and upstream identifier.</param>
    /// <param name="fingerprint">The fingerprint of a record as the source now sends it.</param>
    /// <param name="selectUnheld">Given a record whose id nothing holds, and every key held, whether to write it.</param>
    /// <param name="alwaysWrite">Records written whatever their fingerprint, when held.</param>
    /// <param name="ct">Cancels the operation.</param>
    protected static async Task<List<TRecord>> SelectByFingerprintAsync<TRecord>(
        IFingerprintedLegacyKeys keys,
        string source,
        IReadOnlyList<TRecord> records,
        IReadOnlyDictionary<TRecord, PulledCopy> copies,
        IEnumerable<string> extraKeys,
        Func<TRecord, string> fingerprint,
        Func<TRecord, IReadOnlySet<string>, bool> selectUnheld,
        Func<TRecord, bool>? alwaysWrite,
        CancellationToken ct)
        where TRecord : ProcessableDocumentBase
    {
        var lookup = records.SelectMany(KeysOf).Concat(extraKeys).ToHashSet(StringComparer.Ordinal);
        var (held, deletedByUser) = await keys.GetHeldLegacyIdsAsync(lookup, ct);
        var stamped = await keys.GetFingerprintsFromSourceAsync(
            source, [.. records.Select(r => r.Id!).Where(held.Contains)], ct);

        var selected = new List<TRecord>();
        var republish = new RepublishByFingerprint();
        foreach (var record in records)
        {
            var id = record.Id!;
            var copy = copies.GetValueOrDefault(record);
            if (!held.Contains(id))
            {
                if (copy == PulledCopy.UpstreamEdit || (copy == PulledCopy.Unsent && selectUnheld(record, held)))
                    selected.Add(record);
                continue;
            }

            if (deletedByUser.Contains(id))
                continue;

            if (copy == PulledCopy.UpstreamEdit)
            {
                selected.Add(record);
                continue;
            }

            if (copy == PulledCopy.Echo || !stamped.TryGetValue(id, out var prior))
                continue;

            if (alwaysWrite?.Invoke(record) == true)
                selected.Add(record);
            else if (republish.ShouldWrite(id, prior, fingerprint(record)))
                selected.Add(record);
        }

        await republish.StampAsync(baselines => keys.StampUnfingerprintedAsync(source, baselines, ct));
        return selected;
    }

    private static IEnumerable<string> KeysOf(ProcessableDocumentBase record)
    {
        yield return record.Id!;
        if (record.UpstreamIdentifier is { Length: > 0 } identifier)
            yield return identifier;
    }

    /// <summary>
    /// The resume watermark for a connector sync whose legacy collection spans several stored record
    /// types: the latest timestamp any of them holds for THIS source. Source-scoping is required for
    /// multi-connector catch-up — a tenant-global latest mis-classifies a newly enabled connector's
    /// first sync as incremental and skips its backfill.
    /// </summary>
    protected static async Task<DateTime?> LatestTimestampAsync(params Func<Task<DateTime?>>[] perType)
    {
        DateTime? latest = null;
        foreach (var read in perType)
        {
            if (await read() is { } candidate && (latest is null || candidate > latest))
                latest = candidate;
        }

        return latest;
    }
}
