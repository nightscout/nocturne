using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Uploads;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Entries;

/// <summary>
/// Domain service implementation for <see cref="Entry"/> operations using Store/Cache ports.
/// Delegates reads through <see cref="IEntryCache"/> with fallback to <see cref="IEntryStore"/>,
/// and writes through <see cref="IEntryDecomposer"/> to V4 tables, whose repositories raise the events.
/// </summary>
/// <seealso cref="IEntryService"/>
/// <seealso cref="IEntryStore"/>
/// <seealso cref="IEntryDecomposer"/>
/// <seealso cref="IEntryCache"/>
internal class EntryService : IEntryService
{
    private static readonly HashSet<string> ValidEntryTypes = new(
        LegacyEntryTypes.All,
        StringComparer.OrdinalIgnoreCase
    );

    private readonly IEntryStore _store;
    private readonly IEntryDecomposer _decomposer;
    private readonly IEntryCache _cache;
    private readonly IDocumentProcessingService _processing;
    private readonly TimeProvider _time;
    private readonly ILogger<EntryService> _logger;
    private readonly IUpstreamDeletion<Entry>? _upstreamDeletion;
    private readonly IRejectedUploadRecorder? _rejected;

    /// <summary>
    /// Initializes a new instance of <see cref="EntryService"/>.
    /// </summary>
    /// <param name="store">The entry store for query operations.</param>
    /// <param name="decomposer">The entry decomposer for writing to V4 tables.</param>
    /// <param name="cache">The entry cache for read-through caching.</param>
    /// <param name="processing">Sanitizes the text fields a patch names.</param>
    /// <param name="time">The server time a reading's date is checked against (<see cref="FutureDatedReadings"/>).</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="upstreamDeletion">None where no write-back connector is installed.</param>
    /// <param name="rejected">Keeps the entries that were refused; none in tests that do not look.</param>
    public EntryService(
        IEntryStore store,
        IEntryDecomposer decomposer,
        IEntryCache cache,
        IDocumentProcessingService processing,
        TimeProvider time,
        ILogger<EntryService> logger,
        IUpstreamDeletion<Entry>? upstreamDeletion = null,
        IRejectedUploadRecorder? rejected = null)
    {
        _store = store;
        _decomposer = decomposer;
        _cache = cache;
        _processing = processing;
        _time = time;
        _logger = logger;
        _upstreamDeletion = upstreamDeletion;
        _rejected = rejected;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Entry>> GetEntriesAsync(
        string? find = null,
        int? count = null,
        int? skip = null,
        CancellationToken cancellationToken = default)
    {
        var query = new EntryQuery
        {
            Find = find,
            Count = count ?? 10,
            Skip = skip ?? 0
        };

        var cached = await _cache.GetOrComputeAsync(
            query,
            () => _store.QueryAsync(query, cancellationToken),
            cancellationToken);

        return cached ?? await _store.QueryAsync(query, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Entry?> GetEntryByIdAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        return await _store.GetByIdAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Entry?> CheckForDuplicateEntryAsync(
        string? device,
        string type,
        long mills,
        CancellationToken cancellationToken = default)
    {
        return await _store.CheckDuplicateAsync(device, type, mills, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<EntryUploadResult> UpsertUploadAsync(
        IReadOnlyList<Entry> processed,
        string? uploader,
        CancellationToken cancellationToken = default)
    {
        var refused = FutureDated(processed, uploader);
        _processing.PurifyDocuments(processed);
        var unstorable = new List<BulkWriteRejection<Entry>>();

        var probes = processed
            .Select(entry => new EntryDuplicateProbe(entry.Device, entry.Type, entry.Mills))
            .ToArray();

        var duplicates = await _store.CheckDuplicatesAsync(probes, cancellationToken);

        if (duplicates.Count != processed.Count)
        {
            throw new InvalidOperationException(
                $"Duplicate check returned {duplicates.Count} results for {processed.Count} entries");
        }

        var toWrite = new List<Entry>();
        var response = new List<Entry>(processed.Count);
        var stored = 0;

        for (var i = 0; i < processed.Count; i++)
        {
            var entry = processed[i];
            // NIGHTSCOUT-COMPAT: Nightscout stores an entry at any date. A refused one is echoed but
            // not written, because a response shorter than the upload is retried forever.
            if (refused.Contains(i))
            {
                response.Add(entry);
                continue;
            }

            // NIGHTSCOUT-COMPAT: Nightscout upserts an entry onto the one stored at its time and type,
            // so an isValid:false upload under another id would hide that reading. Here it names a
            // reading only by its id (InvalidUploads in Services/V4).
            var match = entry.IsValid == false ? null : duplicates[i];

            if (match is null)
            {
                if (ReasonNotToWrite(entry) is { } reason)
                    unstorable.Add(new BulkWriteRejection<Entry>(i, entry, entry.Refusal = reason));
                else
                    toWrite.Add(entry);
                response.Add(entry);
                continue;
            }

            stored++;

            if (match.LegacyId is null)
            {
                response.Add(match.Entry);
                continue;
            }

            var merged = MergeOntoStored(match.Entry, entry);
            merged.Id = match.LegacyId;
            if (ReasonNotToWrite(merged) is { } mergedReason)
                unstorable.Add(new BulkWriteRejection<Entry>(i, merged, merged.Refusal = mergedReason));
            else
                toWrite.Add(merged);
            response.Add(merged);
        }

        LogReuploadLoop(processed.Count, stored, uploader);
        await UnstorableText.RecordAsync(unstorable, UnstorableText.Of, _rejected);

        var written = await WriteEntriesAsync(toWrite, WriteOrigin.Live, cancellationToken);

        _logger.LogDebug("Wrote {Count} entries", written.Count);

        return new EntryUploadResult(response);
    }

    /// <summary>
    /// Overlays the fields <paramref name="resent"/> carries onto <paramref name="stored"/> in place.
    /// A nullable field left null, and an <c>mgdl</c> of 0, is one the re-send did not carry.
    /// Computed and non-nullable members are always carried.
    /// </summary>
    private static Entry MergeOntoStored(Entry stored, Entry resent)
    {
        var carried = JsonSerializer.SerializeToNode(resent, CarriedFields)!.AsObject();
        if (resent.Mgdl == 0)
            carried.Remove("mgdl");

        JsonMergePatch.ApplyInPlace(stored, JsonSerializer.SerializeToElement(carried), CarryValue);
        return stored;
    }

    private static readonly JsonSerializerOptions CarriedFields =
        new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>
    /// Records one line when a large upload is almost entirely already stored, which is what a
    /// client re-sending its backlog every cycle looks like from the server. Names the uploader
    /// (User-Agent) and the counts only, no entry values.
    /// </summary>
    private void LogReuploadLoop(int submitted, int duplicates, string? uploader)
    {
        if (submitted < ReuploadLoopMinimumBatch)
            return;
        if (duplicates < submitted * ReuploadLoopDuplicateRatio)
            return;

        _logger.LogInformation(
            "Entries upload of {Submitted} entries was already stored ({Duplicates} duplicates); "
                + "client {UserAgent} is re-sending stored readings",
            submitted,
            duplicates,
            LogText.Sanitize(uploader)
        );
    }

    /// <summary>Smallest upload that can be reported as a re-upload loop.</summary>
    private const int ReuploadLoopMinimumBatch = 100;

    /// <summary>Share of an upload that must already be stored to report a re-upload loop.</summary>
    private const double ReuploadLoopDuplicateRatio = 0.95;

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<Entry, PulledCopy>> ReadPulledCopiesAsync(
        IReadOnlyList<Entry> entries, CancellationToken cancellationToken = default) =>
        _decomposer.ReadPulledCopiesAsync(entries, cancellationToken);

    /// <inheritdoc />
    public async Task<Entry?> GetCurrentEntryAsync(CancellationToken cancellationToken = default)
    {
        return await _cache.GetOrComputeCurrentAsync(
            () => _store.GetCurrentAsync(DeviceClockSkew.LatestCredible(_time.GetUtcNow().UtcDateTime), cancellationToken),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<ModifiedSincePage<Entry>> GetEntriesModifiedSinceAsync(
        long cursorMills,
        int limit,
        CancellationToken cancellationToken = default) =>
        _store.GetModifiedSinceAsync(cursorMills, limit, cancellationToken);

    /// <inheritdoc />
    public async Task<IEnumerable<Entry>> QueryEntriesAsync(
        EntryQuery query, CancellationToken cancellationToken = default) =>
        await _store.QueryAsync(query, cancellationToken);

    /// <inheritdoc />
    public Task<long> CountEntriesAsync(
        string? find = null,
        string? type = null,
        CancellationToken cancellationToken = default) =>
        _store.CountAsync(find, type, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Validates entry types, then decomposes the batch to V4 tables via
    /// <see cref="IEntryDecomposer.DecomposeBatchAsync"/>. The repository chokepoint fires the
    /// real-time <c>entries</c> broadcast per-type-batch, so this service no longer emits events directly.
    /// Entries with unrecognised types are silently filtered out. An entry <see cref="FutureDatedReadings"/>
    /// or <see cref="UnstorableText"/> refuses, or one the writer's history clamp does, is not written and is returned
    /// in <see cref="BulkWrite{TRecord}.Rejected"/>.
    /// </remarks>
    public async Task<BulkWrite<Entry>> CreateEntriesAsync(
        IEnumerable<Entry> entries,
        WriteOrigin origin = WriteOrigin.Live,
        CancellationToken cancellationToken = default)
    {
        var entryList = entries.ToList();
        var refused = FutureDated(entryList, uploader: null)
            .ToDictionary(i => i, _ => FutureDatedReadings.Message);
        _processing.PurifyDocuments(entryList);
        foreach (var unstorable in await RefuseUnstorableAsync(entryList))
            refused.TryAdd(unstorable.Index, unstorable.Reason);
        var accepted = refused.Count == 0
            ? entryList
            : [.. entryList.Where((_, i) => !refused.ContainsKey(i))];

        var written = await WriteEntriesAsync(accepted, origin, cancellationToken);
        if (refused.Count == 0 && written.Rejected.Count == 0)
            return written;

        IReadOnlyList<BulkWriteRejection<Entry>> before =
            [.. refused.OrderBy(r => r.Key).Select(r => new BulkWriteRejection<Entry>(r.Key, entryList[r.Key], r.Value))];
        return new BulkWrite<Entry>(written, written.SkippedDeleted)
        {
            Invalidated = written.Invalidated,
            Rejected = before.WithLater(written.Rejected),
        };
    }

    /// <summary>The entries <see cref="UnstorableText"/> refuses, whose cause it keeps in the rejected uploads.</summary>
    private async Task<IReadOnlyList<BulkWriteRejection<Entry>>> RefuseUnstorableAsync(IReadOnlyList<Entry> entries)
    {
        var (_, refused) = UnstorableText.Split(entries, ReasonNotToWrite);
        await UnstorableText.RecordAsync(refused, UnstorableText.Of, _rejected);
        return refused;
    }

    /// <summary><see cref="UnstorableText.ReasonFor(Entry)"/> for an entry that is written: one of an unknown type is ignored.</summary>
    private static string? ReasonNotToWrite(Entry entry) =>
        entry.Type is { } type && ValidEntryTypes.Contains(type) ? UnstorableText.ReasonFor(entry) : null;

    /// <summary>
    /// The positions of the entries of <paramref name="entries"/> that <see cref="FutureDatedReadings"/>
    /// refuses, with one warning line for the batch that names the uploader (User-Agent), the count
    /// and the latest date.
    /// </summary>
    private HashSet<int> FutureDated(IReadOnlyList<Entry> entries, string? uploader)
    {
        var now = _time.GetUtcNow();
        var refused = Enumerable.Range(0, entries.Count)
            .Where(i => FutureDatedReadings.IsRefused(entries[i].Mills, now))
            .ToHashSet();
        if (refused.Count == 0)
            return refused;

        _logger.LogWarning(
            "Refused {Refused} of {Submitted} entries dated more than {Margin} after the server time, the latest at {Latest:o}; client {UserAgent}",
            refused.Count,
            entries.Count,
            FutureDatedReadings.Margin,
            DateTimeOffset.FromUnixTimeMilliseconds(refused.Max(i => entries[i].Mills)),
            LogText.Sanitize(uploader));
        return refused;
    }

    private async Task<BulkWrite<Entry>> WriteEntriesAsync(
        IReadOnlyList<Entry> entries, WriteOrigin origin, CancellationToken cancellationToken)
    {
        var validEntries = entries
            .Where(e => !string.IsNullOrEmpty(e.Type) && ValidEntryTypes.Contains(e.Type))
            .ToList();

        if (validEntries.Count == 0)
            return [];

        var result = await _decomposer.DecomposeBatchAsync(validEntries, origin, cancellationToken);

        return new BulkWrite<Entry>([.. validEntries.Where(e => !result.Rejected.ContainsKey(e))], result.SkippedDeleted)
        {
            Invalidated = [.. validEntries.Where(result.Invalidated.Contains)],
            Rejected =
            [
                .. entries.Select((entry, index) => (Entry: entry, Index: index))
                    .Where(e => result.Rejected.ContainsKey(e.Entry))
                    .Select(e => new BulkWriteRejection<Entry>(e.Index, e.Entry, result.Rejected[e.Entry])),
            ],
        };
    }

    /// <inheritdoc />
    public async Task<DecompositionResult> ImportEntriesAsync(
        IReadOnlyList<Entry> entries,
        CancellationToken cancellationToken = default)
    {
        var refused = FutureDated(entries, uploader: null);
        if (refused.Count > 0)
            entries = [.. entries.Where((_, i) => !refused.Contains(i))];
        _processing.PurifyDocuments(entries);
        var unstorable = await RefuseUnstorableAsync(entries);
        if (unstorable.Count > 0)
            entries = [.. entries.Except(unstorable.Select(r => r.Record), ReferenceEqualityComparer.Instance).Cast<Entry>()];

        var result = await _decomposer.DecomposeBatchAsync(entries, WriteOrigin.Backfill, cancellationToken);
        result.SkippedUnsupported += refused.Count;
        result.RefusedAlone += unstorable.Count;
        return result;
    }

    /// <inheritdoc />
    public Task ImportSeededEntriesAsync(
        IReadOnlyList<Entry> entries,
        CancellationToken cancellationToken = default)
    {
        _processing.PurifyDocuments(entries);

        return _decomposer.ImportSeededAsync(entries, cancellationToken);
    }

    /// <inheritdoc />
    /// <returns>The updated <see cref="Entry"/>, or <see langword="null"/> if no entry with the given <paramref name="id"/> exists.</returns>
    /// <remarks>
    /// Verifies the entry exists via the store, then writes the edit onto the stored reading
    /// <paramref name="id"/> names, as reads resolve it, through <see cref="IEntryDecomposer.DecomposeAsync"/>.
    /// The repository chokepoint fires the real-time <c>entries</c> update.
    /// </remarks>
    public async Task<Entry?> UpdateEntryAsync(
        string id,
        Entry entry,
        CancellationToken cancellationToken = default)
    {
        if (await _store.GetForEditAsync(id, cancellationToken) is not { } existing) return null;

        entry.Id = EditedId(id, existing.PrimaryId, existing.Entry.Type, entry.Type);
        await UnstorableText.RefuseEditAsync(entry, UnstorableText.ReasonFor, UnstorableText.Of, _rejected);
        await _decomposer.DecomposeAsync(entry, WriteOrigin.Live, cancellationToken);

        entry.Id = id;
        return entry;
    }

    /// <inheritdoc />
    /// <returns>The patched <see cref="Entry"/>, or <see langword="null"/> if no entry with the given <paramref name="id"/> exists.</returns>
    /// <remarks>
    /// JSON merge-patch: overlays <paramref name="patchData"/> onto the existing entry, then writes it
    /// through <see cref="IEntryDecomposer.DecomposeAsync"/>, as <see cref="UpdateEntryAsync"/> does. AAPS's NSClientV3 PATCHes rather than PUTs entry updates.
    /// </remarks>
    public async Task<Entry?> PatchEntryAsync(
        string id,
        JsonElement patchData,
        CancellationToken cancellationToken = default)
    {
        if (await _store.GetForEditAsync(id, cancellationToken) is not { Entry: var existing, PrimaryId: var primaryId })
            return null;

        var storedType = existing.Type;
        ApplyJsonPatch(existing, patchData, _processing);
        existing.Id = EditedId(id, primaryId, storedType, existing.Type);
        await UnstorableText.RefuseEditAsync(existing, UnstorableText.ReasonFor, UnstorableText.Of, _rejected);

        await _decomposer.DecomposeAsync(existing, WriteOrigin.Live, cancellationToken);

        existing.Id = id;
        return existing;
    }

    /// <summary>
    /// The id the decomposer resolves an edit's stored reading by: the one the request named, unless it
    /// names a duplicate group's identity, whose edit is written onto the group's primary. An edit that
    /// changes the type moves the named reading alone, and leaves the group's other copies where they are.
    /// </summary>
    private static string EditedId(string id, Guid? primaryId, string storedType, string editedType) =>
        primaryId is { } primary && string.Equals(storedType, editedType, StringComparison.OrdinalIgnoreCase)
            ? primary.ToString()
            : id;

    private static void ApplyJsonPatch(Entry entry, JsonElement patchData, IDocumentProcessingService processing)
    {
        // The id the request named resolves the stored reading, so it must survive the merge, even when
        // the patch names _id.
        var originalId = entry.Id;
        var originalType = entry.Type;

        JsonMergePatch.ApplyClientPatch(entry, patchData);
        processing.SanitizeNamed(entry, JsonMergePatch.NamesOf(patchData));

        entry.Id = originalId;
        if (EntryTypePatch.KeepsStoredType(patchData))
            entry.Type = originalType;
        CarryValue(entry, patchData);
        EntryTypePatch.SettleCalibration(entry, originalType, patchData.TryGetProperty("isCalibration", out _));
    }

    /// <summary>
    /// Carries a value the patch names as <c>mgdl</c>, or as the field its type holds, to the other of the two: they are
    /// one stored value.
    /// </summary>
    private static void CarryValue(Entry patched, JsonElement patchData)
    {
        var isMeter = string.Equals(patched.Type, "mbg", StringComparison.OrdinalIgnoreCase);
        bool Patches(string field) => patchData.TryGetProperty(field, out _);

        if (!Patches("mgdl"))
        {
            // A sensor reading that the patch makes a meter reading has its value in sgv.
            if ((Patches("sgv") || Patches("mbg")) && (isMeter ? patched.Mbg ?? patched.Sgv : patched.Sgv) is { } own)
                patched.Mgdl = own;
        }
        else if (patched.Mgdl != 0)
        {
            if (isMeter && !Patches("mbg"))
                patched.Mbg = patched.Mgdl;
            else if (!isMeter && !Patches("sgv"))
                patched.Sgv = patched.Mgdl;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Resolves <paramref name="id"/> to the stored record <see cref="GetEntryByIdAsync"/> returns, then
    /// deletes that record via <see cref="IEntryDecomposer.DeleteStoredAsync"/>, which routes through the
    /// repository chokepoint that fires the deletion broadcast.
    /// </remarks>
    public async Task<bool> DeleteEntryAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        if (await _store.GetStoredByIdAsync(id, cancellationToken) is not { } stored)
            return false;

        return await _upstreamDeletion.AroundAsync(
            stored.LegacyId ?? stored.Id.ToString(),
            () => _decomposer.DeleteStoredAsync(stored, WriteOrigin.Live, cancellationToken),
            deleted => deleted > 0,
            cancellationToken) > 0;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredTombstone>> GetEntryTombstonesAsync(
        string id, CancellationToken cancellationToken = default)
        => _store.GetTombstonesAsync(id, cancellationToken);

    /// <inheritdoc />
    /// <returns>The number of entries deleted.</returns>
    public async Task<long> DeleteEntriesAsync(
        string? find = null,
        CancellationToken cancellationToken = default)
    {
        return await _decomposer.BulkDeleteAsync(find, WriteOrigin.Live, cancellationToken);
    }
}
