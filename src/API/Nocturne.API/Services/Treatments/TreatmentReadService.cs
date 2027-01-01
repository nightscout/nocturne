using Nocturne.API.Helpers;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Logging;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// V4-only <see cref="ITreatmentStore"/> that reads all treatments from V4 repositories
/// via the projection service and routes writes through the decomposer.
/// </summary>
internal class TreatmentReadService : ITreatmentStore
{
    private readonly IV4ToLegacyProjectionService _projection;
    private readonly ITreatmentDecomposer _decomposer;
    private readonly LegacyTreatmentStore _store;
    private readonly ICarbIntakeRepository _carbIntakes;
    private readonly IWriteBackSentRecords _sentRecords;
    private readonly ILogger<TreatmentReadService> _logger;

    public TreatmentReadService(
        IV4ToLegacyProjectionService projection,
        ITreatmentDecomposer decomposer,
        LegacyTreatmentRepositories repositories,
        IStateSpanService stateSpans,
        IWriteBackSentRecords sentRecords,
        ILogger<TreatmentReadService> logger)
    {
        _projection = projection;
        _decomposer = decomposer;
        _carbIntakes = repositories.CarbIntakes;
        _sentRecords = sentRecords;
        _store = new LegacyTreatmentStore(
            repositories,
            projection,
            decomposer,
            stateSpans,
            logger);
        _logger = logger;
    }

    /// <summary>
    /// Upper bound on rows fetched into memory when a find query carries field filters, which can
    /// only be applied after projection and therefore defeat limit pushdown.
    /// </summary>
    internal int MaxFilterFetch { get; set; } = 100_000;

    /// <summary>
    /// The deepest page start of a read by time. The merged tables cannot skip in the database, so a page
    /// costs every treatment before it. A client reads further back with a find on <c>created_at</c>, whose
    /// cost does not grow.
    /// </summary>
    internal const int MaxSkip = 100_000;

    /// <inheritdoc />
    public async Task<IReadOnlyList<Treatment>> QueryAsync(TreatmentQuery query, CancellationToken ct = default)
    {
        var parsed = FindQuery.Parse(query.Find, FindQuery.TreatmentBareRegexFields).WithIdentifierAsId();
        var find = query.IncludesDeletedWhenNamed ? parsed : parsed.OnlyValid();

        var descending = !query.ReverseResults;

        if (ModifiedSearch.CursorFor(find, query.SortField, descending) is { } after)
            return await QueryModifiedAfterAsync(query, after, descending, ct);

        if (FindById.NamedIds(find, FindById.MaxScanningLookups) is { } ids)
            return OrderByTime(await FindById.ResolveAsync(find, ids, GetByIdAsync, t => t.RecordId?.ToString() ?? t.Id, ct), descending)
                .Skip(query.Skip)
                .Take(query.Count)
                .ToList();

        return find.HasFieldFilters
            ? await QueryFilteredAsync(find, query.Count, query.Skip, descending, ct)
            : await QueryByTimeRangeAsync(find, query.Count, query.Skip, descending, ct);
    }

    /// <summary>
    /// Serves a search bounded by <c>srvModified</c> from the modified-since pages, which are
    /// index-served and oldest stamp first, so a client resuming from a stamp reads only what changed.
    /// </summary>
    private async Task<IReadOnlyList<Treatment>> QueryModifiedAfterAsync(
        TreatmentQuery query, long after, bool descending, CancellationToken ct)
    {
        var live = await ModifiedSearch.CollectAsync(
            async (cursor, limit, token) =>
            {
                var page = (await _projection.GetProjectedTreatmentsModifiedSinceAsync(cursor, limit, token)).ToList();
                return new ModifiedSearch.Page<Treatment>(
                    page, page.Count == 0 ? null : page.Max(t => t.SrvModified ?? t.Mills), page.Count == 0);
            },
            treatment => treatment.IsValid == false,
            treatment => treatment.Id,
            after,
            ModifiedSearch.ArrivesInOrder(query.SortField, descending) ? (long)query.Count + query.Skip : null,
            ModifiedSearch.MaxRead,
            ct);

        Func<Treatment, long> key = query.SortField == ReadSortField.SrvModified
            ? treatment => treatment.SrvModified ?? treatment.Mills
            : treatment => treatment.Mills;

        return (descending ? live.OrderByDescending(key) : live.OrderBy(key))
            .Skip(query.Skip)
            .Take(query.Count)
            .ToList();
    }

    private async Task<IReadOnlyList<Treatment>> QueryByTimeRangeAsync(
        FindQuery find, int count, int skip, bool descending, CancellationToken ct)
    {
        if (skip > MaxSkip)
            throw new InputRefusedException(
                $"At most {MaxSkip} treatments can be skipped. Use a find on created_at to read older ones.");

        var limit = (int)Math.Min((long)count + skip, int.MaxValue);
        var projected = await FetchWindowAsync(find, limit, descending, ct);

        return OrderByTime(projected, descending)
            .Skip(skip)
            .Take(count)
            .ToList();
    }

    private Task<IEnumerable<Treatment>> FetchWindowAsync(
        FindQuery find, int limit, bool descending, CancellationToken ct) =>
        find.TryGetTimeWindow(out var from, out var to)
            ? _projection.GetProjectedTreatmentsAsync(
                new LegacyTreatmentRange(from, to, limit, descending, find.ReadsDeleted), ct)
            : Task.FromResult<IEnumerable<Treatment>>([]);

    private static IEnumerable<Treatment> OrderByTime(IEnumerable<Treatment> treatments, bool descending) =>
        descending ? treatments.OrderByDescending(t => t.Mills) : treatments.OrderBy(t => t.Mills);

    /// <summary>
    /// Serves a find query with field filters (eventType, enteredBy, $exists, …) by matching the
    /// projected legacy shape. Paging cannot be pushed down past an in-memory filter, so the fetch
    /// window grows geometrically until the page fills or the window is exhausted.
    /// </summary>
    private async Task<IReadOnlyList<Treatment>> QueryFilteredAsync(
        FindQuery find, int count, int skip, bool descending, CancellationToken ct)
    {
        var (matching, truncated) = await FindFilteredFetch.MatchWindowAsync<Treatment>(
            async limit => (await FetchWindowAsync(find, limit, descending, ct)).ToList(),
            find.Matches, (long)count + skip, MaxFilterFetch, ct);

        if (truncated)
            _logger.LogWarning(
                "Find-filtered treatment query hit the {MaxFetch}-row window; matches beyond it are not returned",
                MaxFilterFetch);

        if (find.HasAbandonedRegex)
            _logger.LogWarning("A find $regex ran out of its time budget; treatment matches may be incomplete");

        return OrderByTime(matching, descending)
            .Skip(skip)
            .Take(count)
            .ToList();
    }

    /// <inheritdoc />
    public Task<Treatment?> GetLatestOfTypeAsync(
        string eventType, long fromMills, long toMills, CancellationToken ct = default) =>
        _projection.GetLatestProjectedTreatmentAsync(eventType, fromMills, toMills, ct);

    /// <inheritdoc />
    public async Task<Treatment?> GetByIdAsync(string id, CancellationToken ct = default) =>
        await _store.ResolveAsync(id, ct) is { } resolved ? await resolved.ReadAsync(ct) : null;

    /// <inheritdoc />
    public async Task<Treatment?> GetToEditAsync(string id, CancellationToken ct = default) =>
        await _store.ResolveAsync(id, ct) is { } resolved ? await resolved.ReadNamedAsync(ct) : null;

    /// <inheritdoc />
    public async Task<Treatment?> GetHeldFoodLogAsync(string id, CancellationToken ct = default) =>
        (await _carbIntakes.GetReplacedFoodLogsAsync([id], ct)).GetValueOrDefault(id)?.Held is { } held
            ? LegacyTreatmentTables.AssembleWritten([held]).Single()
            : null;

    /// <inheritdoc />
    public Task<SplitUpload?> GetSplitUploadAsync(string legacyId, CancellationToken ct = default) => _store.GetSplitUploadAsync(legacyId, ct);

    /// <inheritdoc />
    public Task<Treatment> WithBesideAsync(Treatment dose, string legacyId, CancellationToken ct = default) =>
        _store.WithBesideAsync(dose, legacyId, ct);

    /// <inheritdoc />
    public Task<Treatment?> GetWholeToEditAsync(string id, CancellationToken ct = default) => _store.GetWholeAsync(id, ct);

    /// <inheritdoc />
    public Task<Treatment?> GetUploadBesideDoseAsync(Treatment dose, string eventType, CancellationToken ct = default) =>
        _store.GetUploadBesideDoseAsync(dose, eventType, ct);

    /// <inheritdoc />
    public async Task<StoredUpload?> GetUploadAsync(string id, CancellationToken ct = default) =>
        await _store.ResolveAsync(id, ct) is { } resolved ? await resolved.ReadUploadAsync(ct) : null;

    /// <inheritdoc />
    public Task<IReadOnlyList<Treatment>> GetUploadsAtAsync(IReadOnlyCollection<long> instants, CancellationToken ct = default) =>
        _projection.GetUploadsAtAsync(instants, ct);

    /// <inheritdoc />
    public Task<bool> NamesAProfileSwitchAsync(IReadOnlyCollection<string> ids, bool create, CancellationToken ct = default) =>
        _store.NamesAProfileSwitchAsync(ids, create, ct);

    /// <inheritdoc />
    public Task<string> GetCurrentIdAsync(string id, CancellationToken ct = default) => _store.GetCurrentIdAsync(id, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredTombstone>> GetTombstonesAsync(string id, CancellationToken ct = default) =>
        _store.GetTombstonesAsync(id, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<Treatment>> GetDosesByRangeAsync(long fromMills, long toMills, CancellationToken ct = default) =>
        _projection.GetDosesByRangeAsync(fromMills, toMills, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Treatment>> GetByRangeAsync(
        long fromMills, long toMills, CancellationToken ct = default)
    {
        // Project across all V4 treatment repositories; bounds are inclusive on both ends.
        // The projection service already orders newest-first internally, but we re-sort here
        // to make the contract explicit at the read boundary.
        var projected = await _projection.GetProjectedTreatmentsAsync(
            LegacyTreatmentRange.FromMills(fromMills, toMills, int.MaxValue, descending: true),
            ct);

        return projected.OrderByDescending(t => t.Mills).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Treatment>> GetAtAsync(IReadOnlyCollection<long> instants, CancellationToken ct = default) =>
        [.. await _projection.GetProjectedTreatmentsAtAsync(instants, ct)];

    /// <inheritdoc />
    public async Task<IReadOnlyList<Treatment>> GetModifiedSinceAsync(
        long lastModifiedMills, int limit, CancellationToken ct = default)
    {
        var projected = await _projection.GetProjectedTreatmentsModifiedSinceAsync(
            lastModifiedMills, limit, ct);

        return projected.ToList();
    }

    /// <inheritdoc />
    /// <remarks>
    /// The batch is decomposed in one call (<see cref="ITreatmentDecomposer.DecomposeBatchAsync"/>); a
    /// treatment refused for its data is answered as refused and the rest are written. A re-sent
    /// treatment that stores nothing, refused or stopped by a failure, takes back the key
    /// <see cref="LegacyTreatmentStore.KeyToServedAsync{T}"/> gave its row.
    /// </remarks>
    public async Task<BulkWrite<Treatment>> CreateAsync(
        IReadOnlyList<Treatment> treatments,
        WriteOrigin origin,
        CancellationToken ct = default,
        ICollection<StoredTreatment>? stored = null,
        TreatmentWriteMode mode = TreatmentWriteMode.Upload)
    {
        var decomposition = new TreatmentDecomposition();
        List<string?> sentIds = [.. treatments.Select(t => t.Id)];
        IReadOnlyDictionary<int, Treatment> servedBefore = new Dictionary<int, Treatment>();
        try
        {
            IReadOnlySet<int>? storedAt = null;
            await _store.KeyToServedAsync(
                treatments,
                async () =>
                {
                    if (stored is not null)
                        servedBefore = await ServedBeforeInvalidAsync(treatments, ct);
                    return mode == TreatmentWriteMode.Edit
                        ? await _decomposer.EditBatchAsync(treatments, origin, decomposition, ct)
                        : await _decomposer.DecomposeBatchAsync(treatments, origin, ct, decomposition);
                },
                i => (storedAt ??= decomposition.Stored()).Contains(i) || decomposition.Invalidated.Contains(i),
                ct);
        }
        catch (Exception ex) when (Stops(ex, ct))
        {
            throw Stopped(ex, decomposition);
        }
        catch (Exception ex) when (stored is not null)
        {
            RecordInvalidated();
            try
            {
                await ReportCommittedAsync(treatments, decomposition, stored);
            }
            catch (Exception reportFailure) when (!StoreFailure.Is(reportFailure))
            {
                throw new AggregateException(
                    "A failed batch of treatments could not report what it committed.", ex, reportFailure);
            }

            throw;
        }

        var results = new List<Treatment>(treatments.Count);
        var rejected = Rejections(treatments, decomposition);
        var inPart = StoredInPart(treatments, decomposition, i => !decomposition.Rejected.ContainsKey(i));
        var accepted = Enumerable.Range(0, treatments.Count).Where(i => !decomposition.Rejected.ContainsKey(i)).ToList();
        var held = HeldBefore(accepted, treatments, decomposition);
        IReadOnlyList<StoredTreatment> created;
        try
        {
            created = await _store.ToCreatedAsync([.. accepted.Select(i => (treatments[i], decomposition.Of(i)))], ct);
        }
        catch (Exception ex) when (Stops(ex, ct))
        {
            var failedAt = accepted.First(i => LegacyTreatmentStore.NeedsRead(decomposition.Of(i)));
            _logger.LogSkippedDeleted(nameof(Treatment), decomposition.SkippedDeleted);
            accepted = [.. accepted.TakeWhile(i => i < failedAt)];
            created = await _store.ToCreatedAsync([.. accepted.Select(i => (treatments[i], decomposition.Of(i)))], ct);
            Record();
            RecordInvalidated();
            List<Treatment> unread = [treatments[failedAt]];
            if (Wrote(decomposition.Of(failedAt)))
                Report(stored, new StoredTreatment.Unnamed(treatments[failedAt]), decomposition.Of(failedAt), held.Contains(failedAt));
            var storedLater = decomposition.Stored();
            for (var j = failedAt + 1; j < treatments.Count; j++)
            {
                var later = decomposition.Of(j);
                if (storedLater.Contains(j))
                    unread.Add(treatments[j]);
                if (Wrote(later))
                    Report(stored, new StoredTreatment.Unnamed(treatments[j]), later, held.Contains(j));
            }
            throw new TreatmentBatchFailedException(
                new BulkWrite<Treatment>([.. results, .. unread], decomposition.SkippedDeleted) { Rejected = rejected, StoredInPart = inPart, SpansKept = SpansKept(decomposition) },
                failedAt, treatments.Count, failedOneStored: true, ex);
        }

        Record();
        RecordInvalidated();

        _logger.LogSkippedDeleted(nameof(Treatment), decomposition.SkippedDeleted);
        return new BulkWrite<Treatment>(results, decomposition.SkippedDeleted) { Rejected = rejected, StoredInPart = inPart, SpansKept = SpansKept(decomposition) };

        void Record()
        {
            for (var k = 0; k < accepted.Count; k++)
            {
                var index = accepted[k];
                var wrote = created[k];
                // A treatment whose span was kept is answered under the id it was sent with, not that of the record
                // stored beside the span, which only its announcement names.
                if (decomposition.SpansKept.ContainsKey(index) && sentIds[index] is { Length: > 0 } sentId)
                {
                    wrote = wrote with { Created = wrote.Created.ShallowCopy() };
                    created[k].Created.Id = sentId;
                }

                results.Add(created[k].Created);
                var records = decomposition.Of(index);
                if (Wrote(records))
                    Report(stored, wrote, records, held.Contains(index));
            }
        }

        IReadOnlyList<KeptSpan<Treatment>> SpansKept(TreatmentDecomposition committed) =>
        [
            .. committed.SpansKept.Where(kept => !committed.Rejected.ContainsKey(kept.Key)).OrderBy(kept => kept.Key)
                .Select(kept => new KeptSpan<Treatment>(
                    kept.Key - committed.Rejected.Keys.Count(refused => refused < kept.Key), treatments[kept.Key], kept.Value)),
        ];

        // A live treatment an upload deleted, as reads served it before: its delete commits before the
        // batch's other writes, so it is announced whatever ends the batch.
        void RecordInvalidated()
        {
            foreach (var index in decomposition.Invalidated.Order())
            {
                var deleted = servedBefore.GetValueOrDefault(index) ?? treatments[index];
                deleted.IsValid = false;
                stored?.Add(new StoredTreatment.Deleted(deleted, treatments[index].Id));
            }

            foreach (var (index, replaced) in decomposition.HeldFoodLogs.OrderBy(h => h.Key))
            {
                treatments[index].IsValid = false;
                if (replaced is { } row)
                {
                    stored?.Add(new StoredTreatment.Deleted(new Treatment
                    {
                        Id = row.ToString(),
                        EventType = TreatmentTypes.CarbCorrection,
                        Mills = treatments[index].Mills,
                        IsValid = false,
                    }, Key: null));
                }
            }
        }

        TreatmentBatchFailedException Stopped(Exception ex, TreatmentDecomposition committed)
        {
            RecordInvalidated();
            var written = new List<Treatment>();
            int? failedIndex = null;
            var storedAt = committed.Stored();
            for (var i = 0; i < treatments.Count; i++)
            {
                if (storedAt.Contains(i))
                {
                    var of = committed.Of(i);
                    written.Add(treatments[i]);
                    if (Wrote(of))
                        Report(stored, new StoredTreatment.Unnamed(treatments[i]), of, HeldBefore(treatments[i], of));
                }
                else if (failedIndex is null && !committed.StoresNothing(i) && !committed.SpansKept.ContainsKey(i))
                {
                    failedIndex = i;
                }
            }

            var skippedDeleted = committed.SkippedDeleted;
            _logger.LogSkippedDeleted(nameof(Treatment), skippedDeleted);
            return new TreatmentBatchFailedException(
                new BulkWrite<Treatment>(written, skippedDeleted)
                {
                    Rejected = Rejections(treatments, committed),
                    StoredInPart = StoredInPart(treatments, committed, storedAt.Contains),
                    SpansKept = SpansKept(committed),
                },
                failedIndex, treatments.Count, failedOneStored: false, ex);
        }
    }

    /// <summary>
    /// Reports each treatment that wrote a record before a failure the batch does not expect, as the
    /// create would have answered it, or under the id it was sent with when that read fails too.
    /// </summary>
    private async Task ReportCommittedAsync(
        IReadOnlyList<Treatment> treatments, TreatmentDecomposition decomposition, ICollection<StoredTreatment> stored)
    {
        var indices = Enumerable.Range(0, Math.Min(treatments.Count, decomposition.Groups.Count))
            .Where(i => Wrote(decomposition.Of(i)))
            .ToList();
        var wrote = indices.Select(i => (treatments[i], decomposition.Of(i))).ToList();
        var held = HeldBefore(indices, treatments, decomposition);
        try
        {
            var created = await _store.ToCreatedAsync(wrote, CancellationToken.None);
            for (var k = 0; k < created.Count; k++)
                Report(stored, created[k], decomposition.Of(indices[k]), held.Contains(indices[k]));
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(
                ex, "Stored treatments {Ids} could not be read back", wrote.Select(w => w.Item1.Id));
            foreach (var i in indices)
                Report(stored, new StoredTreatment.Unnamed(treatments[i]), decomposition.Of(i), held.Contains(i));
        }
    }

    /// <summary>
    /// The treatments the batch's uploads with <c>isValid: false</c> name, by batch index: one that names a live
    /// treatment deletes it, and its delete is announced as that treatment.
    /// </summary>
    private async Task<IReadOnlyDictionary<int, Treatment>> ServedBeforeInvalidAsync(
        IReadOnlyList<Treatment> treatments, CancellationToken ct)
    {
        var served = new Dictionary<int, Treatment>();
        for (var i = 0; i < treatments.Count; i++)
        {
            if (treatments[i] is { IsValid: false } treatment
                && (treatment.Id ?? treatment.SyncIdentifier) is { Length: > 0 } id
                && await _store.ResolveAsync(id, ct) is { } resolved
                && await resolved.ReadInvalidatedAsync(ct) is { } found)
                served[i] = found;
        }

        return served;
    }

    /// <summary>Adds to <paramref name="stored"/> what <paramref name="records"/> are served as: <paramref name="created"/>, and the treatment beside it.</summary>
    private static void Report(
        ICollection<StoredTreatment>? stored, StoredTreatment created, DecompositionResult records, bool heldBefore)
    {
        if (stored is null)
            return;

        var beside = LegacyTreatmentStore.BesideOf(records);
        stored.Add(Sourced(created, records, heldBefore) with { HasBeside = beside is not null });
        if (beside is not null)
            stored.Add(Sourced(LegacyTreatmentStore.ToBeside(beside), beside, HeldBefore(created.Created, beside)) with { IsBeside = true });
    }

    /// <param name="stored">A treatment of the batch.</param>
    /// <param name="records">What the treatment left stored (<see cref="TreatmentDecomposition.Of"/>).</param>
    /// <param name="heldBefore"><see cref="HeldBefore(Treatment, DecompositionResult)"/>.</param>
    private static StoredTreatment Sourced(StoredTreatment stored, DecompositionResult records, bool heldBefore) =>
        stored with
        {
            Updated = heldBefore,
            Source = LegacyTreatmentStore.SourceOf(records),
            NamedBy = LegacyTreatmentStore.NamingRowOf(records),
            LegacyId = LegacyTreatmentStore.LegacyIdOf(records),
            Records = [.. records.StoredRecords.OfType<IV4Record>()],
            InsertedRows = RowsOf(records.CreatedRecords),
            UpdatedRows = RowsOf(records.UpdatedRecords),
        };

    private static IReadOnlyList<Guid> RowsOf(IEnumerable<object> records) =>
        [.. records.Select(r => r switch { IV4Record record => record.Id, StateSpan span => span.RecordId, _ => null }).OfType<Guid>()];

    /// <summary>
    /// A failure that ends the batch, rather than one treatment's refusal: a failure of the store, or the
    /// caller's own cancellation. Anything else is a defect and reaches the caller.
    /// </summary>
    private static bool Stops(Exception ex, CancellationToken ct) =>
        StoreFailure.Is(ex) || (ex is OperationCanceledException && ct.IsCancellationRequested);

    /// <inheritdoc />
    public Task<TreatmentReadBack> ReadBackAsync(
        IReadOnlyList<StoredTreatment> stored, CancellationToken ct = default) =>
        _store.ReadBackAsync(stored, ct);

    /// <inheritdoc />
    public async Task<UpstreamDocument> GetUpstreamDocumentAsync(Treatment written, CancellationToken ct = default)
    {
        Guid[] rows = V4TreatmentChanges.IsOfAConnector(written.DataSource)
            ? [.. new[] { written.RecordId, written.CarbsRecordId }.OfType<Guid>()]
            : [];
        return rows.Length > 0 && (await _sentRecords.GetCopiesBehindConnectorsAsync(rows, ct)).Any(copy => copy.IsSent && rows.Contains(copy.Shown))
            ? new UpstreamDocument(written) { IsOfAHiddenCopy = true }
            : await _store.GetUpstreamDocumentAsync(written, ct);
    }

    /// <inheritdoc />
    public Task<ServedCopies> ReadServedCopiesAsync(CopyWrite write, CancellationToken ct = default) =>
        _projection.GetServedCopiesAsync(write, ct);

    /// <inheritdoc />
    public Task<ServedByRows> ReadServedRowsAsync(IReadOnlyCollection<Guid> rows, CancellationToken ct = default) =>
        _projection.GetServedRowsAsync(rows, ct);

    /// <inheritdoc />
    public Task<IReadOnlySet<Guid>> ReadWithheldFromLoopsAsync(IReadOnlyCollection<Guid> rows, CancellationToken ct = default) =>
        _projection.GetWithheldFromLoopsAsync(rows, ct);

    /// <inheritdoc />
    public Task<ServedReshape> ReadReshapedAsync(
        LinkedCopies write, IReadOnlySet<Guid> besideStored, CancellationToken ct = default) =>
        _projection.GetReshapedAsync(write, besideStored, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<DeletedDocument>> GetDeletedDocumentsAsync(
        IReadOnlyCollection<Guid> rows, bool asOneDocument, CancellationToken ct = default) =>
        [.. (await _sentRecords.GetDeletedDocumentsAsync(rows, asOneDocument, ct)).Where(d => !d.HeldLive)];

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<SentDocument>>> GetStayedDocumentsAsync(
        IReadOnlyCollection<Guid> rows, CancellationToken ct = default) =>
        _sentRecords.GetStayedDocumentsAsync(rows, ct);

    /// <summary>
    /// Whether a record was stored for <paramref name="treatment"/> before this write: one of its records, or the span
    /// it is stored as (an override, a temporary target), which carries the treatment's id as its original id. Another
    /// span the decomposition updated, such as the suspension a pump resume closes, belongs to another treatment.
    /// </summary>
    /// <remarks>
    /// A dose sent again with notes for the first time inserts a <see cref="Note"/> and leaves its other rows as they
    /// were, so an unchanged row counts as an updated one does. Read before
    /// <see cref="LegacyTreatmentStore.ToCreatedAsync"/> rewrites the treatment's id.
    /// </remarks>
    private static bool HeldBefore(Treatment treatment, DecompositionResult result)
    {
        var inserted = RowsOf(result.CreatedRecords);
        return result.UpdatedRecords.Concat(result.UnchangedRecords).Any(r =>
            (r is IV4Record record && !inserted.Contains(record.Id))
            || (r is StateSpan { OriginalId: { Length: > 0 } originalId } span && originalId == treatment.Id
                && !(span.RecordId is { } row && inserted.Contains(row))));
    }

    private static HashSet<int> HeldBefore(
        IEnumerable<int> indices, IReadOnlyList<Treatment> treatments, TreatmentDecomposition decomposition) =>
        [.. indices.Where(i => HeldBefore(treatments[i], decomposition.Of(i)))];

    /// <summary>
    /// A treatment stored only as rows that already held what it carries is served in the response
    /// but not announced.
    /// </summary>
    private static bool Wrote(DecompositionResult result) =>
        result.CreatedRecords.Count > 0 || result.UpdatedRecords.Count > 0;

    private List<BulkWriteRejection<Treatment>> StoredInPart(
        IReadOnlyList<Treatment> treatments, TreatmentDecomposition decomposition, Func<int, bool> isStored) =>
        [.. decomposition.WithoutDose.Where(isStored).Select(i => TreatmentRefusal.StoredInPart(_logger, i, treatments[i]))];

    private List<BulkWriteRejection<Treatment>> Rejections(
        IReadOnlyList<Treatment> treatments, TreatmentDecomposition decomposition) =>
        [.. decomposition.Rejected.OrderBy(r => r.Key).Select(r => TreatmentRefusal.Reject(_logger, r.Key, treatments[r.Key], r.Value))];

    /// <inheritdoc />
    public async Task<Treatment?> UpdateAsync(
        string id, Treatment treatment, TreatmentWriteMode mode, CancellationToken ct = default,
        ICollection<StateSpanCategory>? kept = null) =>
        await _store.ResolveAsync(id, ct) is { } resolved ? await resolved.UpdateAsync(treatment, mode, kept, ct) : null;

    /// <inheritdoc />
    public async Task<TreatmentDeletion?> DeleteAsync(string id, CancellationToken ct = default) =>
        await _store.ResolveAsync(id, ct) is { } resolved ? await resolved.DeleteAsync(ct) : null;

    /// <inheritdoc />
    public async Task<TreatmentDeletion?> TakeBackAsync(string id, CancellationToken ct = default) =>
        await _store.ResolveAsync(id, ct) is { } resolved ? await resolved.TakeBackAsync(ct) : null;

    /// <inheritdoc />
    public async Task<Treatment?> EditAsync(
        string id, Func<Treatment, CancellationToken, Task<TreatmentEdit>> write,
        TreatmentWriteMode mode = TreatmentWriteMode.Edit, CancellationToken ct = default) =>
        mode == TreatmentWriteMode.Patch ? await _store.PatchAsync(id, write, ct)
            : await _store.ResolveAsync(id, ct) is { } resolved ? await resolved.EditAsync(write, mode, ct) : null;

    /// <inheritdoc />
    public async Task<long> CountAsync(string? find = null, CancellationToken ct = default)
    {
        var findQuery = FindQuery.Parse(find, FindQuery.TreatmentBareRegexFields).WithIdentifierAsId();

        if (FindById.NamedIds(findQuery, FindById.MaxScanningLookups) is { } ids)
            return (await FindById.ResolveAsync(findQuery, ids, GetByIdAsync, t => t.RecordId?.ToString() ?? t.Id, ct)).Count;

        if (!findQuery.TryGetTimeWindow(out var from, out var to))
            return 0;

        if (!findQuery.HasFieldFilters)
            return await _projection.CountProjectedTreatmentsAsync(from, to, ct);

        var count = await _projection.CountMatchingTreatmentsAsync(from, to, findQuery.ReadsDeleted, findQuery.Matches, ct);
        if (findQuery.HasAbandonedRegex)
            _logger.LogWarning("A find $regex ran out of its time budget; the treatment count may be too low");

        return count;
    }
}
