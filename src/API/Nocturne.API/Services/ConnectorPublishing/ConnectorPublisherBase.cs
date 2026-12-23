using Nocturne.API.Services.Audit;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
/// The write shape every connector publisher shares: materialise the batch, skip an empty one,
/// purify its free text, bulk-create it under system audit attribution, and report a store failure as
/// <c>false</c>. Any other exception is a defect and reaches the connector's run.
/// </summary>
internal abstract class ConnectorPublisherBase
{
    private readonly IAuditContext _auditContext;
    private readonly PublishSkipTally _skips;
    private readonly IDocumentProcessingService _processing;

    protected ConnectorPublisherBase(
        IAuditContext auditContext, PublishSkipTally skips, ITenantAccessor tenantAccessor,
        IDocumentProcessingService processing, ILogger logger)
    {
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
    /// is never attributed to whichever user's request happened to trigger the sync.
    /// </summary>
    protected IDisposable PushSystemAudit() => SystemAuditScope.Push(_auditContext);

    /// <summary>
    /// Records what a write this base does not itself perform left out because the user had deleted
    /// it, as <see cref="PublishAsync"/> does for its own.
    /// </summary>
    protected void RecordSkippedDeleted(int count) => _skips.AddSkippedDeleted(count);

    protected void RecordRefused(int count) => _skips.AddRefused(count);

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
    /// <paramref name="records"/> are purified (<see cref="Purify{TRecord}"/>) before <paramref name="beforeWrite"/> runs.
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
    {
        var recordType = typeof(TRecord).Name;
        var recordList = records.ToList();
        try
        {
            if (recordList.Count == 0) return true;

            Purify(recordList);

            using (SystemAuditScope.Push(_auditContext))
            {
                if (beforeWrite is not null)
                    await beforeWrite(recordList);

                var written = await repository.BulkCreateAsync(recordList, origin, ct);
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
    /// Moves each live row of <paramref name="source"/> that a record of <paramref name="records"/> names
    /// by legacy id by <paramref name="redate"/> (<see cref="StoredRedate"/>), under the same system
    /// attribution as <see cref="PublishAsync"/>. <paramref name="beforeWrite"/> runs on the moved rows
    /// before any is written. They are written newest first, <see cref="StoredRedate.WriteChunk"/> to a
    /// transaction, so a run that stops leaves the older rows for the next one.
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
        Func<List<TRecord>, CancellationToken, Task>? beforeWrite = null)
        where TRecord : class, IV4Record
    {
        var wanted = StoredRedate.ByLegacyId(records);
        var moved = new List<TRecord>();
        try
        {
            using (SystemAuditScope.Push(_auditContext))
            {
                moved.AddRange((await StoredRedate.ReadAsync(repository, wanted.Keys, source, ct))
                    .Where(pair => redate(pair.Value, wanted[pair.Key]))
                    .Select(pair => pair.Value)
                    .OrderByDescending(row => row.Timestamp));
                if (moved.Count == 0)
                    return true;

                if (beforeWrite is not null)
                    await beforeWrite(moved, ct);
                foreach (var rows in moved.Chunk(StoredRedate.WriteChunk))
                {
                    var live = (await StoredRedate.ReadAsync(repository, rows.Select(row => row.LegacyId!), source, ct))
                        .Values.Select(row => row.Id).ToHashSet();
                    await repository.BulkUpsertAsync(rows.Where(row => live.Contains(row.Id)), WriteOrigin.Backfill, ct);
                }
            }

            Logger.LogInformation(
                "Moved {Count} stored {RecordType} records of {Source} to the times the source now reads",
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
    /// Publishes the records of <paramref name="records"/> that none of <paramref name="heldBy"/>
    /// holds, under their id or under the <see cref="ProcessableDocumentBase.UpstreamIdentifier"/>
    /// a written-back copy returns with. Records without an id are dropped: nothing could tell them
    /// apart from what is stored.
    /// </summary>
    /// <param name="records">The candidate records, held or not.</param>
    /// <param name="publish">Writes the unheld records and returns whether the write succeeded.</param>
    /// <param name="source">The connector source named in the failure log.</param>
    /// <param name="heldBy">One lookup per table the record type decomposes into, such as <see cref="HeldAsync"/>.</param>
    /// <returns>How many were written, or null when a lookup or the write failed.</returns>
    protected Task<int?> PublishUnheldAsync<TRecord>(
        IEnumerable<TRecord> records,
        Func<List<TRecord>, Task<bool>> publish,
        string source,
        params Func<IReadOnlyCollection<string>, Task<IReadOnlySet<string>>>[] heldBy)
        where TRecord : ProcessableDocumentBase
        => PublishUnheldAsync(
            records,
            async unheld => await publish(unheld) ? unheld.Count : (int?)null,
            source, heldBy);

    /// <summary>
    /// As the other overload, for a <paramref name="publish"/> that reports how many records it
    /// wrote, or null when the write failed.
    /// </summary>
    protected async Task<int?> PublishUnheldAsync<TRecord>(
        IEnumerable<TRecord> records,
        Func<List<TRecord>, Task<int?>> publish,
        string source,
        params Func<IReadOnlyCollection<string>, Task<IReadOnlySet<string>>>[] heldBy)
        where TRecord : ProcessableDocumentBase
    {
        List<TRecord> unheld;
        try
        {
            var identified = records.Where(r => r.Id is { Length: > 0 }).ToList();
            var ids = identified.SelectMany(KeysOf).ToHashSet(StringComparer.Ordinal);
            var held = new HashSet<string>(StringComparer.Ordinal);
            foreach (var lookup in heldBy)
            {
                if (identified.Any(r => !KeysOf(r).Any(held.Contains)))
                    held.UnionWith(await lookup(ids));
            }

            unheld = identified.Where(r => !KeysOf(r).Any(held.Contains)).ToList();
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogError(ex, "Failed to compare recent {RecordType} records with what is stored for {Source}",
                typeof(TRecord).Name, source);
            return null;
        }

        if (unheld.Count == 0)
            return 0;

        return await publish(unheld);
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
    /// The ids among <paramref name="ids"/> <paramref name="repository"/> holds as legacy ids, or as
    /// the 24-hex prefix a held uuid-shaped legacy id is written back under
    /// (<see cref="ILegacyKeyedRepository{TRecord}.ResolveUuidLegacyIdsAsync"/>).
    /// </summary>
    protected static async Task<IReadOnlySet<string>> HeldAsync<TRecord>(
        ILegacyKeyedRepository<TRecord> repository, IReadOnlyCollection<string> ids, CancellationToken ct)
        where TRecord : class, IV4Record
    {
        var resolved = (await repository.ResolveUuidLegacyIdsAsync(ids, ct)).ToList();
        var held = new HashSet<string>(
            (await repository.GetHeldLegacyIdsAsync(
                ids.Concat(resolved.Select(r => r.LegacyId)).ToHashSet(StringComparer.Ordinal), ct)).Held,
            StringComparer.Ordinal);
        foreach (var uuid in resolved)
        {
            if (held.Contains(uuid.LegacyId))
                held.Add(uuid.WireId);
        }

        return held;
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
