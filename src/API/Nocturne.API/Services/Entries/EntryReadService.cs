using Nocturne.API.Helpers;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
namespace Nocturne.API.Services.Entries;

/// <summary>
/// Read-only <see cref="IEntryStore"/> that queries V4 repositories exclusively and projects
/// results into legacy <see cref="Entry"/> shape via <see cref="EntryProjection"/>.
/// Sgv reads serve the canonical glucose stream (<see cref="GlucoseStreams"/>): legacy clients get
/// one coherent series even when multiple CGMs report concurrently.
/// </summary>
internal class EntryReadService : IEntryStore
{
    private readonly ISensorGlucoseRepository _sgRepo;
    private readonly IMeterGlucoseRepository _mgRepo;
    private readonly ICalibrationRepository _calRepo;
    private readonly DemoReadScope _demoData;
    private readonly ILogger<EntryReadService> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="EntryReadService"/>.
    /// </summary>
    public EntryReadService(
        ISensorGlucoseRepository sgRepo,
        IMeterGlucoseRepository mgRepo,
        ICalibrationRepository calRepo,
        DemoReadScope demoData,
        ILogger<EntryReadService> logger)
    {
        _sgRepo = sgRepo;
        _mgRepo = mgRepo;
        _calRepo = calRepo;
        _demoData = demoData;
        _logger = logger;
    }

    /// <summary>
    /// Upper bound on rows fetched into memory when a find query carries field filters, which can
    /// only be applied after projection and therefore defeat limit pushdown.
    /// </summary>
    private const int MaxFilterFetch = 100_000;

    /// <summary>The records of one type a page of a field-filtered count reads.</summary>
    internal int CountPageSize { get; set; } = FindFilteredFetch.CountPageSize;

    /// <summary>
    /// Widest time span one batch duplicate query may cover, whatever the batch asks for.
    /// </summary>
    private static readonly TimeSpan MaxProbeChunkSpan = TimeSpan.FromDays(7);

    /// <summary>
    /// Gap between neighbouring entries at which a chunk ends. Measured against the neighbour
    /// rather than the chunk's start: a budget that grows with the entry count is walked open by
    /// entries spaced just under it, each paying for the next.
    /// </summary>
    private static readonly TimeSpan MaxProbeChunkGap = TimeSpan.FromHours(1);

    /// <summary>Entries per chunk, bounding the work one query's results are matched against.</summary>
    private const int MaxProbeChunkEntries = 500;

    /// <summary>
    /// Rows one chunk may pull into memory. The span and gap limits bound the chunk's *window*, but
    /// how many stored readings fall inside it is the tenant's ingest density, which no limit on
    /// the batch can constrain — so above this the chunk falls back to the per-entry probe, which
    /// reads one row per entry. This is the only bound here that holds whatever the density is.
    /// </summary>
    private const int MaxProbeChunkRows = 20_000;

    /// <inheritdoc />
    public async Task<IReadOnlyList<Entry>> QueryAsync(EntryQuery query, CancellationToken ct = default)
    {
        var descending = !query.ReverseResults;
        var sort = query.SortField;
        var (source, excludeDemo) = ResolveDemoFilter();
        var parsed = FindQuery.Parse(query.Find).WithStoredDevice().WithIdentifierAsId();
        var find = query.IncludesDeletedWhenNamed ? parsed : parsed.OnlyValid();

        if (ModifiedSearch.CursorFor(find, sort, descending) is { } after)
            return await QueryModifiedAfterAsync(query, after, descending, ct);

        if (ResolveTimeRange(query, find) is not var (from, to))
            return [];

        // A find[type]=x equality routes like an explicit type so the fetch stays single-repo
        var type = !string.IsNullOrEmpty(query.Type) ? query.Type : find.GetEqualityValue("type");

        if (FindById.NamedIds(find, FindById.MaxScanningLookups) is { } ids)
        {
            var named = (await FindById.ResolveAsync(find, ids, GetByIdAsync, KeyOf, ct))
                .Where(e => string.IsNullOrEmpty(type) || e.Type == type);
            return Order(named, descending, sort).Skip(query.Skip).Take(query.Count).ToList();
        }

        if (find.HasFieldFiltersExcept("type"))
            return await QueryFilteredAsync(find, type, from, to, source, excludeDemo, query.Count, query.Skip, descending, sort, ct);

        return await QueryByTypeAsync(type, from, to, source, excludeDemo, query.Count, query.Skip, descending, sort, includeDeleted: false, ct);
    }

    /// <summary>
    /// Serves a search bounded by <c>srvModified</c> from the modified-since pages, which are
    /// index-served and oldest stamp first, so a client resuming from a stamp reads only what changed.
    /// </summary>
    private async Task<IReadOnlyList<Entry>> QueryModifiedAfterAsync(
        EntryQuery query, long after, bool descending, CancellationToken ct)
    {
        var live = await ModifiedSearch.CollectAsync(
            async (cursor, limit, token) =>
            {
                var page = await GetModifiedSinceAsync(cursor, limit, token);
                return new ModifiedSearch.Page<Entry>(page.Records, page.CursorMills, page.CursorMills is null);
            },
            entry => entry.IsValid == false,
            KeyOf,
            after,
            ModifiedSearch.ArrivesInOrder(query.SortField, descending) ? (long)query.Count + query.Skip : null,
            ModifiedSearch.MaxRead,
            ct);

        var matching = string.IsNullOrEmpty(query.Type) ? live : live.Where(e => e.Type == query.Type).ToList();

        Func<Entry, long> key = query.SortField == ReadSortField.SrvModified
            ? entry => entry.SrvModified ?? entry.Mills
            : entry => entry.Mills;

        return (descending ? matching.OrderByDescending(key) : matching.OrderBy(key))
            .Skip(query.Skip)
            .Take(query.Count)
            .ToList();
    }

    /// <summary>
    /// The entries of one window, of <paramref name="type"/> or of every type. With
    /// <paramref name="includeDeleted"/> it reads the rows stored deleted as well, each served with
    /// <c>isValid: false</c> (<see cref="FindQuery.ReadsDeleted"/>).
    /// </summary>
    private async Task<IReadOnlyList<Entry>> QueryByTypeAsync(
        string? type, DateTime? from, DateTime? to, string? source, bool excludeDemo,
        int count, int skip, bool descending, ReadSortField sort, bool includeDeleted, CancellationToken ct)
    {
        return type switch
        {
            "sgv" => await QuerySgvAsync(from, to, source, excludeDemo, count, skip, descending, sort, includeDeleted, ct),
            "mbg" => await QueryMbgAsync(from, to, source, excludeDemo, count, skip, descending, includeDeleted, ct),
            "cal" => await QueryCalAsync(from, to, source, excludeDemo, count, skip, descending, includeDeleted, ct),
            null or "" => await QueryAllTypesAsync(from, to, source, excludeDemo, count, skip, descending, sort, includeDeleted, ct),
            _ => [],
        };
    }

    /// <summary>
    /// Serves a find query with field filters (type $ne, sgv/device/direction conditions, …) by
    /// matching the projected legacy shape. Paging cannot be pushed down past an in-memory
    /// filter, so it reads through <see cref="FindFilteredFetch"/>.
    /// </summary>
    private async Task<IReadOnlyList<Entry>> QueryFilteredAsync(
        FindQuery find, string? type, DateTime? from, DateTime? to, string? source, bool excludeDemo,
        int count, int skip, bool descending, ReadSortField sort, CancellationToken ct)
    {
        var (matching, truncated) = await FindFilteredFetch.MatchWindowAsync(
            limit => QueryByTypeAsync(type, from, to, source, excludeDemo, limit, 0, descending, sort, find.ReadsDeleted, ct),
            find.Matches, (long)count + skip, MaxFilterFetch, ct);

        if (truncated)
            _logger.LogWarning(
                "Find-filtered entry query hit the {MaxFetch}-row window; matches beyond it are not returned",
                MaxFilterFetch);

        if (find.HasAbandonedRegex)
            _logger.LogWarning("A find $regex ran out of its time budget; entry matches may be incomplete");

        return matching.Skip(skip).Take(count).ToList();
    }

    /// <inheritdoc />
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout serves the newest entry by date, so one dated hours ahead is
    /// current there until its date passes; a reading dated after <paramref name="notAfter"/> is not.
    /// </remarks>
    public async Task<Entry?> GetCurrentAsync(DateTime notAfter, CancellationToken ct = default)
    {
        var (source, excludeDemo) = ResolveDemoFilter();
        var results = await _sgRepo.GetForEntriesAsync(
            from: null, to: notAfter, device: null, source: source,
            limit: 1, offset: 0, descending: true, ct: ct, streams: Canonical(excludeDemo));

        var sg = results.FirstOrDefault();
        return sg is null ? null : EntryProjection.FromSensorGlucose(sg);
    }

    /// <inheritdoc />
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: an untrusted sgv (<see cref="SensorGlucoseQualityRules.IsTrusted"/>) is not
    /// served, as the list reads leave it out; <see cref="GetTombstonesAsync"/> names it, so v3 answers
    /// 410 as for a deleted entry.
    /// </remarks>
    public async Task<Entry?> GetByIdAsync(string id, CancellationToken ct = default)
        => await ProjectAsync(await GetStoredByIdAsync(id, ct), ct);

    /// <inheritdoc />
    public async Task<EditedEntry?> GetForEditAsync(string id, CancellationToken ct = default)
    {
        var (named, primary) = await ReachedByIdAsync(id, ct);
        return named is not null && await ProjectAsync(primary ?? named, ct) is { } entry
            ? new EditedEntry(entry, named, primary)
            : null;
    }

    /// <inheritdoc />
    public async Task<EditedEntry?> GetUploadAsync(string id, CancellationToken ct = default) =>
        await GetNamedByIdAsync(id, ct) is { } named
            && (named is SensorGlucose reading ? EntryProjection.FromSensorGlucose(reading) : ProjectStored(named)) is { } entry
            ? new EditedEntry(entry, named, Primary: null)
            : null;

    private async Task<Entry?> ProjectAsync(IV4Record? stored, CancellationToken ct) =>
        stored is SensorGlucose sg && sg.IsTrusted() && await _sgRepo.GetServedForEntriesAsync(sg, ct) is { } served
            ? EntryProjection.FromSensorGlucose(served)
            : ProjectStored(stored);

    private static Entry? ProjectStored(IV4Record? stored) => stored switch
    {
        SensorGlucose sg when sg.IsTrusted() => EntryProjection.FromSensorGlucose(sg),
        MeterGlucose mg => EntryProjection.FromMeterGlucose(mg),
        Calibration cal => EntryProjection.FromCalibration(cal),
        _ => null,
    };

    /// <inheritdoc />
    public async Task<IV4Record?> GetStoredByIdAsync(string id, CancellationToken ct = default)
    {
        var (named, primary) = await ReachedByIdAsync(id, ct);
        return primary ?? named;
    }

    /// <summary>
    /// The stored record <paramref name="id"/> names, and the primary of the duplicate group served under the named
    /// reading's identity when that is another record.
    /// </summary>
    private async Task<(IV4Record? Named, SensorGlucose? Primary)> ReachedByIdAsync(string id, CancellationToken ct)
    {
        var named = await GetNamedByIdAsync(id, ct) ?? await GetByLegacyIdHashAsync(id, ct);
        return named is SensorGlucose sg && await _sgRepo.GetServedPrimaryIdAsync(sg.Id, ct) is { } primaryId
            ? (named, await _sgRepo.GetByIdAsync(primaryId, ct))
            : (named, null);
    }

    /// <summary>
    /// The stored record <paramref name="id"/> names, before a duplicate group's identity reaches its primary. The ObjectId
    /// a text id is served as names none here (<see cref="GetByLegacyIdHashAsync"/>).
    /// </summary>
    private async Task<IV4Record?> GetNamedByIdAsync(string id, CancellationToken ct)
    {
        // A uuid-shaped id may also be a client-supplied legacy id, or the dashless uuid an older v1
        // POST assigned and served, since stored as the ObjectId it coerces to.
        if (Guid.TryParse(id, out var guid))
            return await GetByGuidAsync(guid, ct)
                ?? await GetByLegacyIdAsync(id, ct)
                ?? await GetByLegacyIdAsync(MongoObjectId.Coerce(id)!, ct);

        // A non-UUID id is either a legacy/AAPS-supplied ObjectId (stored as LegacyId) or a 24-hex
        // ObjectId we served for a record's own uuid or its uuid legacy id; resolve those by prefix.
        var byLegacy = await GetByLegacyIdAsync(id, ct);
        if (byLegacy != null)
            return byLegacy;

        if (MongoObjectId.TryGetGuidPrefixRange(id, out var low, out var high))
            return await GetByGuidRangeAsync(low, high, ct) ?? await GetByLegacyIdUuidPrefixAsync(id, ct);

        return null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A uuid-shaped id is also looked up in the ObjectId form an older v1 POST served it as, as
    /// <see cref="GetStoredByIdAsync"/> looks it up. A live untrusted sgv is named as one the system
    /// deleted, since the legacy reads serve it as deleted (<see cref="GetByIdAsync"/>). A delete never
    /// reaches that name: it deletes the live reading first, and the tombstone writes act only on rows
    /// already deleted. A tombstone of another type than a live reading the id reaches is the row an
    /// edit moved that reading from, so it is not named.
    /// </remarks>
    public async Task<IReadOnlyList<StoredTombstone>> GetTombstonesAsync(string id, CancellationToken ct = default)
    {
        string[] ids = Guid.TryParse(id, out _) ? [id, MongoObjectId.Coerce(id)!] : [id];
        var found = new List<StoredTombstone>();
        foreach (var key in ids)
        {
            found.AddRange(await _sgRepo.GetTombstonesAsync(key, ct));
            found.AddRange(await _mgRepo.GetTombstonesAsync(key, ct));
            found.AddRange(await _calRepo.GetTombstonesAsync(key, ct));
        }

        var live = await GetStoredByIdAsync(id, ct);
        if (live is SensorGlucose withheld && !withheld.IsTrusted())
            found.Add(new StoredTombstone(SensorGlucoseEntity.TableName, withheld.Id, withheld.CorrelationId, DeletedByUser: false));

        return [.. found.Where(t => live is null || t.Table == TableOf(live)).DistinctBy(t => (t.Table, t.Id))];
    }

    private static string TableOf(IV4Record record) => record switch
    {
        SensorGlucose => SensorGlucoseEntity.TableName,
        MeterGlucose => MeterGlucoseEntity.TableName,
        _ => CalibrationEntity.TableName,
    };

    /// <inheritdoc />
    public async Task<Entry?> CheckDuplicateAsync(string? device, string type, long mills,
        CancellationToken ct = default)
        => (await FindDuplicateAsync(device, type, mills, ct))?.Entry;

    private async Task<StoredEntryMatch?> FindDuplicateAsync(string? device, string type, long mills,
        CancellationToken ct)
    {
        var (from, to) = MillisecondOf(mills);

        return type.ToLowerInvariant() switch
        {
            "sgv" => await CheckSgvDuplicateAsync(device, from, to, ct),
            "mbg" => await CheckMbgDuplicateAsync(device, from, to, ct),
            "cal" => await CheckCalDuplicateAsync(device, from, to, ct),
            _ => null,
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredEntryMatch?>> CheckDuplicatesAsync(
        IReadOnlyList<EntryDuplicateProbe> probes, CancellationToken ct = default)
    {
        var results = new StoredEntryMatch?[probes.Count];
        var sgvProbes = new List<(EntryDuplicateProbe probe, int index)>();

        for (var i = 0; i < probes.Count; i++)
        {
            var probe = probes[i];
            if (string.Equals(probe.Type, "sgv", StringComparison.OrdinalIgnoreCase))
            {
                sgvProbes.Add((probe, i));
                continue;
            }

            // Only sgv arrives in the thousands-per-cycle uploads this batching exists for, so mbg
            // and cal keep the per-entry probe. Unknown types return null without a query.
            results[i] = await FindDuplicateAsync(probe.Device, probe.Type, probe.Mills, ct);
        }

        foreach (var chunk in ChunkByTimeSpan(sgvProbes))
            await ClassifySgvChunkAsync(chunk, results, ct);

        return results;
    }

    /// <summary>
    /// Splits the sgv probes into time-contiguous chunks, each of which becomes a single query. A
    /// chunk continues while each entry is within <see cref="MaxProbeChunkGap"/> of its neighbour,
    /// the chunk's whole span is within <see cref="MaxProbeChunkSpan"/>, and it holds fewer than
    /// <see cref="MaxProbeChunkEntries"/> entries. An ordinary CGM backlog is one or two chunks;
    /// the worst case is one chunk per probe, which is the per-entry probing this replaces.
    /// </summary>
    private static List<List<(EntryDuplicateProbe probe, int index)>> ChunkByTimeSpan(
        List<(EntryDuplicateProbe probe, int index)> items)
    {
        var chunks = new List<List<(EntryDuplicateProbe probe, int index)>>();
        var current = new List<(EntryDuplicateProbe probe, int index)>();
        var chunkStart = 0L;
        var previousMills = 0L;

        foreach (var item in items.OrderBy(x => x.probe.Mills))
        {
            if (current.Count > 0
                && !FitsInChunk(item.probe.Mills - previousMills, item.probe.Mills - chunkStart, current.Count))
            {
                chunks.Add(current);
                current = [];
            }

            if (current.Count == 0)
                chunkStart = item.probe.Mills;

            previousMills = item.probe.Mills;
            current.Add(item);
        }

        if (current.Count > 0)
            chunks.Add(current);

        return chunks;
    }

    /// <summary>
    /// Whether an entry <paramref name="gapMs"/> past its neighbour, and <paramref name="spanMs"/>
    /// past the chunk's first entry, still belongs to that chunk. The gap is measured against the
    /// neighbour, not the chunk start: a budget that grows with the entry count can be walked open
    /// by entries spaced just under it.
    /// </summary>
    private static bool FitsInChunk(long gapMs, long spanMs, int chunkCount)
    {
        if (chunkCount >= MaxProbeChunkEntries)
            return false;
        if (TimeSpan.FromMilliseconds(gapMs) >= MaxProbeChunkGap)
            return false;

        return TimeSpan.FromMilliseconds(spanMs) <= MaxProbeChunkSpan;
    }

    /// <inheritdoc />
    public async Task<long> CountAsync(string? find = null, string? type = null, CancellationToken ct = default)
    {
        var findQuery = FindQuery.Parse(find).WithStoredDevice().WithIdentifierAsId();
        if (ResolveTimeRange(new EntryQuery { Find = find }, findQuery) is not var (from, to))
            return 0;
        var effectiveType = !string.IsNullOrEmpty(type) ? type : findQuery.GetEqualityValue("type");

        if (FindById.NamedIds(findQuery, FindById.MaxScanningLookups) is { } ids)
            return (await FindById.ResolveAsync(findQuery, ids, GetByIdAsync, KeyOf, ct))
                .Count(e => string.IsNullOrEmpty(effectiveType) || e.Type == effectiveType);

        if (findQuery.HasFieldFiltersExcept("type"))
        {
            var count = await CountMatchingAsync(findQuery, effectiveType, from, to, ct);
            if (findQuery.HasAbandonedRegex)
                _logger.LogWarning("A find $regex ran out of its time budget; the entry count may be too low");
            return count;
        }

        return effectiveType switch
        {
            "sgv" => await CountSgvAsync(from, to, ct),
            "mbg" => await CountShownAsync(_mgRepo, from, to, ct),
            "cal" => await CountShownAsync(_calRepo, from, to, ct),
            null or "" => await CountSgvAsync(from, to, ct)
                + await CountShownAsync(_mgRepo, from, to, ct)
                + await CountShownAsync(_calRepo, from, to, ct),
            _ => 0,
        };
    }

    /// <summary>
    /// Counts by the projected entry, the only shape field filters can be tested on. Each type is paged apart,
    /// because the page of a merge is cut anew for every bound.
    /// </summary>
    private async Task<long> CountMatchingAsync(
        FindQuery find, string? type, DateTime? from, DateTime? to, CancellationToken ct)
    {
        var (source, excludeDemo) = ResolveDemoFilter();
        var every = string.IsNullOrEmpty(type);
        var count = 0L;

        if (every || type == "sgv")
            count += await CountPagesAsync((bound, limit) => ReadCanonicalSgvAsync(
                from, bound, source, excludeDemo, limit, 0, descending: true, ReadSortField.Time, find.ReadsDeleted, ct));
        if (every || type == "mbg")
            count += await CountPagesAsync((bound, limit) => ReadMbgAsync(
                from, bound, source, limit, 0, descending: true, find.ReadsDeleted, ct));
        if (every || type == "cal")
            count += await CountPagesAsync((bound, limit) => ReadCalAsync(
                from, bound, source, limit, 0, descending: true, find.ReadsDeleted, ct));

        return count;

        Task<long> CountPagesAsync<T>(Func<DateTime?, int, Task<IReadOnlyList<HistoryRecord<T>>>> fetchNewest)
            where T : IV4Record =>
            FindFilteredFetch.CountAsync(
                fetchNewest,
                row => row.Record.Timestamp.ToMills(),
                row => !(excludeDemo && DataSources.IsEphemeral(row.Record.DataSource)) && find.Matches(ToEntry(row)),
                to,
                CountPageSize);
    }

    /// <summary>How many sgvs a list of the window serves (<see cref="ReadCanonicalSgvAsync"/>).</summary>
    private async Task<long> CountSgvAsync(DateTime? from, DateTime? to, CancellationToken ct)
    {
        var (source, excludeDemo) = ResolveDemoFilter();
        return await _sgRepo.CountForEntriesAsync(from, to, source, Canonical(excludeDemo), ct);
    }

    /// <summary>How many records of <paramref name="records"/> a list of the window serves (<see cref="ResolveDemoFilter"/>).</summary>
    private async Task<long> CountShownAsync<T>(IV4Repository<T> records, DateTime? from, DateTime? to, CancellationToken ct)
        where T : class, IV4Record
    {
        var (source, excludeDemo) = ResolveDemoFilter();
        long count = await records.CountAsync(from, to, device: null, source, ct);
        if (excludeDemo)
        {
            foreach (var hidden in DataSources.EphemeralSources)
                count -= await records.CountAsync(from, to, device: null, hidden, ct);
        }

        return count;
    }

    /// <summary>
    /// Width, in canonical buckets, of the widest gap between two deleted readings whose buckets still
    /// share one window read in <see cref="CanonicalSuccessorsAsync"/>.
    /// </summary>
    private const int MaxWindowBucketGap = 12;

    /// <inheritdoc />
    /// <remarks>
    /// Each glucose type pages through its own <see cref="HistoryPage"/>, and the merge cuts on raw
    /// stamps before anything is withheld, for the reason given at
    /// <see cref="Treatments.V4ToLegacyProjectionService.GetProjectedTreatmentsModifiedSinceAsync"/>. The cut
    /// then decides the cursor, not the delivered rows. A full page that withholds every row is
    /// followed by the next rather than returned: AAPS keeps its cursor on an empty page, so it
    /// would request the same withheld rows forever.
    /// </remarks>
    public async Task<ModifiedSincePage<Entry>> GetModifiedSinceAsync(
        long cursorMills, int limit, CancellationToken ct = default)
    {
        var (source, excludeDemo) = ResolveDemoFilter();
        using var horizon = HistoryHorizon.Share();
        long? pageCursor = null;
        var cursor = cursorMills;

        while (true)
        {
            // Sequential to avoid DbContext thread-safety issues with scoped lifetime
            var fetched = new List<HistoryRecord<IV4Record>>();
            fetched.AddRange(Widen(await _sgRepo.GetCanonicalModifiedSinceAsync(cursor, limit, ct)));
            fetched.AddRange(Widen(await _mgRepo.GetModifiedSinceAsync(cursor, limit, ct)));
            fetched.AddRange(Widen(await _calRepo.GetModifiedSinceAsync(cursor, limit, ct)));

            var page = CutHistoryPage(fetched, limit);
            if (page.Count == 0)
                return new ModifiedSincePage<Entry>([], pageCursor);

            pageCursor = page[^1].Record.ModifiedAt.ToMills();

            var delivered = await VisibleHistoryEntriesAsync(page, source, excludeDemo, ct);
            if (delivered.Count > 0 || page.Count < limit)
                return new ModifiedSincePage<Entry>(delivered, pageCursor);

            cursor = pageCursor.Value;
        }
    }

    /// <summary>
    /// The oldest <paramref name="limit"/> rows across the glucose types, extended to the end of the
    /// last row's millisecond. Every type's own page ends on a millisecond boundary at or after the
    /// cut, so the rows already fetched complete it.
    /// </summary>
    private static List<HistoryRecord<IV4Record>> CutHistoryPage(
        IReadOnlyList<HistoryRecord<IV4Record>> fetched, int limit)
    {
        var ordered = fetched
            .OrderBy(r => r.Record.ModifiedAt)
            .ThenBy(r => HistoryTypeOrder(r.Record))
            .ThenBy(r => r.Record.Id)
            .ToList();

        if (ordered.Count <= limit)
            return ordered;

        var lastMills = ordered[limit - 1].Record.ModifiedAt.ToMills();
        return ordered
            .TakeWhile((r, i) => i < limit || r.Record.ModifiedAt.ToMills() == lastMills)
            .ToList();
    }

    private static IEnumerable<HistoryRecord<IV4Record>> Widen<T>(IEnumerable<HistoryRecord<T>> rows)
        where T : IV4Record =>
        rows.Select(r => new HistoryRecord<IV4Record>(r.Record, r.Deleted) { Moved = r.Moved });

    private static int HistoryTypeOrder(IV4Record record) => record switch
    {
        SensorGlucose => 0,
        MeterGlucose => 1,
        _ => 2,
    };

    /// <summary>
    /// Projects the page rows a regular entries read would return, in page order: demo filtering as
    /// <see cref="ResolveDemoFilter"/> sets it. The sgv page holds only the canonical stream's live
    /// readings (<see cref="ISensorGlucoseRepository.GetCanonicalModifiedSinceAsync"/>), and every
    /// deleted or untrusted one, delivered with <c>isValid: false</c>: the reading it was may have been delivered
    /// while it won, and a client that never saw it ignores the delete. A deleted row an edit moved its
    /// reading from is seldom delivered (<see cref="LeavesAnotherReading"/>). Each bucket a
    /// deleted reading leaves also sends its canonical reading again (<see cref="CanonicalSuccessorsAsync"/>).
    /// </summary>
    private async Task<List<Entry>> VisibleHistoryEntriesAsync(
        IReadOnlyList<HistoryRecord<IV4Record>> page, string? source, bool excludeDemo, CancellationToken ct)
    {
        var visible = page
            .Where(r => source is not null
                ? r.Record.DataSource == source
                : !excludeDemo || !DataSources.IsEphemeral(r.Record.DataSource))
            .ToList();

        var deleted = visible.Where(r => r.Deleted).Select(r => r.Record).OfType<SensorGlucose>().ToList();
        var successors = await CanonicalSuccessorsAsync(deleted, source, excludeDemo, ct);
        var entries = visible.Where(r => !r.Moved || LeavesAnotherReading(r.Record, successors)).Select(ToEntry).ToList();

        var inPage = page.Select(r => r.Record.Id).ToHashSet();
        foreach (var (reading, stamp) in successors)
        {
            if (!inPage.Add(reading.Id))
                continue;
            var entry = EntryProjection.FromSensorGlucose(reading);
            entry.SrvModified = stamp;
            entries.Add(entry);
        }

        return entries.OrderBy(e => e.SrvModified).ToList();
    }

    /// <summary>
    /// Whether the row an edit moved its reading from (<see cref="HistoryRecord{T}.Moved"/>) is delivered as deleted. A
    /// move is no delete: the client that read one would drop the reading, live under the same id in its new type's
    /// table. But when the time slot a sgv left sends another source's reading under its own id, the client would hold
    /// both as sgvs, so it is told to drop the first; the moved reading is stamped no earlier than that delete
    /// (<see cref="IMovableRecordRepository{T}.MoveHereAsync"/>), so it is read after it.
    /// </summary>
    private static bool LeavesAnotherReading(
        IV4Record moved, IReadOnlyList<(SensorGlucose Reading, long Stamp)> successors) =>
        moved is SensorGlucose sgv
        && successors.Any(s => BucketOf(s.Reading) == BucketOf(sgv) && ServedIdOf(s.Reading) != ServedIdOf(sgv));

    private static long BucketOf(SensorGlucose reading) => reading.Timestamp.Ticks / CanonicalGlucoseStream.BucketSize.Ticks;

    private static string ServedIdOf(IV4Record record) =>
        MongoObjectId.Coerce(EntryProjection.ServedId(record.Id, record.LegacyId))!;

    /// <summary>
    /// The live canonical reading of every bucket one of the <paramref name="deleted"/> readings
    /// reported into, stamped with the newest delete in that bucket. When the deleted reading won its
    /// bucket, another stream's reading wins it now, and its own row never moved, so the client would
    /// otherwise be left with a gap. Stamped at or below the page's newest row, a re-sent reading
    /// leaves the cursor where the page put it.
    /// </summary>
    private async Task<List<(SensorGlucose Reading, long Stamp)>> CanonicalSuccessorsAsync(
        IReadOnlyList<SensorGlucose> deleted, string? source, bool excludeDemo, CancellationToken ct)
    {
        if (deleted.Count == 0)
            return [];

        var stamps = deleted
            .GroupBy(BucketOf)
            .ToDictionary(g => g.Key, g => g.Max(r => r.ModifiedAt.ToMills()));

        var successors = new List<(SensorGlucose, long)>();
        foreach (var (from, to) in CanonicalBucketRuns(deleted))
        {
            var stored = await _sgRepo.GetForEntriesAsync(
                from, to, device: null, source, MaxFilterFetch, 0, false, null, null, ct, streams: Canonical(excludeDemo));
            successors.AddRange(stored
                .Where(r => stamps.ContainsKey(BucketOf(r)))
                .Select(r => (r, stamps[BucketOf(r)])));
        }

        return successors;
    }

    /// <summary>
    /// The canonical buckets holding <paramref name="readings"/>, as time ranges, joining buckets
    /// no more than <see cref="MaxWindowBucketGap"/> apart so a contiguous page costs one read.
    /// </summary>
    private static List<(DateTime From, DateTime To)> CanonicalBucketRuns(IReadOnlyList<SensorGlucose> readings)
    {
        var size = CanonicalGlucoseStream.BucketSize.Ticks;
        var buckets = readings.Select(BucketOf).Distinct().Order().ToList();

        DateTime At(long bucket) => new(bucket * size, DateTimeKind.Utc);

        var runs = new List<(DateTime, DateTime)>();
        var start = buckets[0];
        var end = start;
        foreach (var bucket in buckets.Skip(1))
        {
            if (bucket - end > MaxWindowBucketGap)
            {
                runs.Add((At(start), At(end + 1)));
                start = bucket;
            }

            end = bucket;
        }

        runs.Add((At(start), At(end + 1)));
        return runs;
    }

    #region Private — Query helpers

    private async Task<IReadOnlyList<Entry>> QuerySgvAsync(
        DateTime? from, DateTime? to, string? source, bool excludeDemo,
        int count, int skip, bool descending, ReadSortField sort, bool includeDeleted, CancellationToken ct)
    {
        var readings = await ReadCanonicalSgvAsync(from, to, source, excludeDemo, count, skip, descending, sort, includeDeleted, ct);
        return readings.Select(ToEntry).ToList();
    }

    private async Task<IReadOnlyList<HistoryRecord<SensorGlucose>>> ReadCanonicalSgvAsync(
        DateTime? from, DateTime? to, string? source, bool excludeDemo,
        int count, int skip, bool descending, ReadSortField sort, bool includeDeleted, CancellationToken ct)
    {
        if (includeDeleted)
            return await _sgRepo.GetForEntriesIncludingDeletedAsync(
                from, to, source, count, skip, descending, orderByValue: sort == ReadSortField.Sgv, Canonical(excludeDemo), ct);

        return Live(sort == ReadSortField.Sgv
            ? await _sgRepo.GetForEntriesByValueAsync(from, to, source, count, skip, descending, ct, Canonical(excludeDemo))
            : await _sgRepo.GetForEntriesAsync(
                from, to, device: null, source, count, skip, descending, null, null, ct, streams: Canonical(excludeDemo)));
    }

    private async Task<IReadOnlyList<Entry>> QueryMbgAsync(
        DateTime? from, DateTime? to, string? source, bool excludeDemo,
        int count, int skip, bool descending, bool includeDeleted, CancellationToken ct)
    {
        var results = await ReadMbgAsync(from, to, source, count, skip, descending, includeDeleted, ct);
        return ExcludeDemoIfNeeded(results, excludeDemo).Select(ToEntry).ToList();
    }

    private async Task<IReadOnlyList<Entry>> QueryCalAsync(
        DateTime? from, DateTime? to, string? source, bool excludeDemo,
        int count, int skip, bool descending, bool includeDeleted, CancellationToken ct)
    {
        var results = await ReadCalAsync(from, to, source, count, skip, descending, includeDeleted, ct);
        return ExcludeDemoIfNeeded(results, excludeDemo).Select(ToEntry).ToList();
    }

    private async Task<IReadOnlyList<HistoryRecord<MeterGlucose>>> ReadMbgAsync(
        DateTime? from, DateTime? to, string? source, int count, int skip, bool descending, bool includeDeleted,
        CancellationToken ct) =>
        includeDeleted
            ? [.. (await _mgRepo.GetIncludingDeletedAsync(from, to, source, PageEnd(count, skip), descending, ct)).Skip(skip)]
            : Live(await _mgRepo.GetAsync(from, to, device: null, source, count, skip, descending, ct));

    private async Task<IReadOnlyList<HistoryRecord<Calibration>>> ReadCalAsync(
        DateTime? from, DateTime? to, string? source, int count, int skip, bool descending, bool includeDeleted,
        CancellationToken ct) =>
        includeDeleted
            ? [.. (await _calRepo.GetIncludingDeletedAsync(from, to, source, PageEnd(count, skip), descending, ct)).Skip(skip)]
            : Live(await _calRepo.GetAsync(from, to, device: null, source, count, skip, descending, ct));

    private static int PageEnd(int count, int skip) => (int)Math.Min((long)count + skip, int.MaxValue);

    private static List<HistoryRecord<T>> Live<T>(IEnumerable<T> records) =>
        [.. records.Select(record => new HistoryRecord<T>(record, Deleted: false))];

    private static Entry ToEntry<T>(HistoryRecord<T> row)
        where T : IV4Record
    {
        var entry = row.Record switch
        {
            SensorGlucose sg => EntryProjection.FromSensorGlucose(sg),
            MeterGlucose mg => EntryProjection.FromMeterGlucose(mg),
            _ => EntryProjection.FromCalibration((Calibration)(object)row.Record),
        };
        if (row.Deleted)
            entry.IsValid = false;
        return entry;
    }

    private async Task<IReadOnlyList<Entry>> QueryAllTypesAsync(
        DateTime? from, DateTime? to, string? source, bool excludeDemo,
        int count, int skip, bool descending, ReadSortField sort, bool includeDeleted, CancellationToken ct)
    {
        // Multi-type merge requires over-fetching because we interleave across repos before paginating
        var fetchCount = (int)Math.Min((long)count + skip, 100_000);

        // Sequential to avoid DbContext thread-safety issues with scoped lifetime
        var sgResults = await ReadCanonicalSgvAsync(from, to, source, excludeDemo, fetchCount, 0, descending, sort, includeDeleted, ct);
        var mgResults = await ReadMbgAsync(from, to, source, fetchCount, 0, descending, includeDeleted, ct);
        var calResults = await ReadCalAsync(from, to, source, fetchCount, 0, descending, includeDeleted, ct);

        var entries = sgResults.Select(ToEntry)
            .Concat(ExcludeDemoIfNeeded(mgResults, excludeDemo).Select(ToEntry))
            .Concat(ExcludeDemoIfNeeded(calResults, excludeDemo).Select(ToEntry));

        return Order(entries, descending, sort).Skip(skip).Take(count).ToList();
    }

    /// <summary>
    /// Meter and calibration entries carry no sgv; they order below every reading, as a missing field does.
    /// </summary>
    private static IOrderedEnumerable<Entry> Order(IEnumerable<Entry> entries, bool descending, ReadSortField sort) =>
        (sort, descending) switch
        {
            (ReadSortField.Sgv, true) => entries.OrderByDescending(e => e.Sgv ?? double.MinValue).ThenByDescending(e => e.Mills),
            (ReadSortField.Sgv, false) => entries.OrderBy(e => e.Sgv ?? double.MinValue).ThenBy(e => e.Mills),
            (_, true) => entries.OrderByDescending(e => e.Mills),
            (_, false) => entries.OrderBy(e => e.Mills),
        };

    private static string? KeyOf(Entry entry) => entry.Id is { } id ? $"{entry.Type}:{id}" : null;

    #endregion

    #region Private — GetById helpers

    private async Task<IV4Record?> GetByGuidAsync(Guid id, CancellationToken ct)
        => await _sgRepo.GetByIdAsync(id, ct) as IV4Record
            ?? await _mgRepo.GetByIdAsync(id, ct) as IV4Record
            ?? await _calRepo.GetByIdAsync(id, ct);

    private async Task<IV4Record?> GetByLegacyIdAsync(string legacyId, CancellationToken ct)
        => await _sgRepo.GetByLegacyIdAsync(legacyId, ct) as IV4Record
            ?? await _mgRepo.GetByLegacyIdAsync(legacyId, ct) as IV4Record
            ?? await _calRepo.GetByLegacyIdAsync(legacyId, ct);

    private async Task<IV4Record?> GetByGuidRangeAsync(Guid low, Guid high, CancellationToken ct)
        => await _sgRepo.GetByGuidRangeAsync(low, high, ct) as IV4Record
            ?? await _mgRepo.GetByGuidRangeAsync(low, high, ct) as IV4Record
            ?? await _calRepo.GetByGuidRangeAsync(low, high, ct);

    private async Task<IV4Record?> GetByLegacyIdUuidPrefixAsync(string objectId, CancellationToken ct)
        => await _sgRepo.GetByLegacyIdUuidPrefixAsync(objectId, ct) as IV4Record
            ?? await _mgRepo.GetByLegacyIdUuidPrefixAsync(objectId, ct) as IV4Record
            ?? await _calRepo.GetByLegacyIdUuidPrefixAsync(objectId, ct);

    private async Task<IV4Record?> GetByLegacyIdHashAsync(string objectId, CancellationToken ct)
        => MongoObjectId.IsObjectId(objectId)
            ? await _sgRepo.GetByLegacyIdHashAsync(objectId, ct) as IV4Record
                ?? await _mgRepo.GetByLegacyIdHashAsync(objectId, ct) as IV4Record
                ?? await _calRepo.GetByLegacyIdHashAsync(objectId, ct)
            : null;

    #endregion

    #region Private — Duplicate check helpers

    private async Task<StoredEntryMatch?> CheckSgvDuplicateAsync(
        string? device, DateTime from, DateTime to, CancellationToken ct)
    {
        // Probe raw storage rather than the visibility-filtered GetAsync: copies linked as
        // non-primary cross-connector duplicates are hidden from reads, but they still mean the
        // reading is already stored — a filtered check re-inserts them on every upload.
        var match = await _sgRepo.FindStoredDuplicateAsync(device, from, to, ct);
        return match is null ? null : MatchOf(match);
    }

    private async Task<StoredEntryMatch?> CheckMbgDuplicateAsync(
        string? device, DateTime from, DateTime to, CancellationToken ct)
    {
        var match = await _mgRepo.FindStoredDuplicateAsync(device, from, to, ct);
        return match is null ? null : new StoredEntryMatch(EntryProjection.FromMeterGlucose(match), match.LegacyId);
    }

    private async Task<StoredEntryMatch?> CheckCalDuplicateAsync(
        string? device, DateTime from, DateTime to, CancellationToken ct)
    {
        var match = await _calRepo.FindStoredDuplicateAsync(device, from, to, ct);
        return match is null ? null : new StoredEntryMatch(EntryProjection.FromCalibration(match), match.LegacyId);
    }

    /// <summary>
    /// Loads one chunk's stored readings in a single query and classifies every probe in it.
    /// <paramref name="chunk"/> is ordered by timestamp, so its ends give the query's range.
    /// </summary>
    private async Task ClassifySgvChunkAsync(
        List<(EntryDuplicateProbe probe, int index)> chunk,
        StoredEntryMatch?[] results,
        CancellationToken ct)
    {
        var (from, _) = MillisecondOf(chunk[0].probe.Mills);
        var (_, to) = MillisecondOf(chunk[^1].probe.Mills);

        // One row over the cap is enough to know the range held more than this may hold.
        var candidates = await _sgRepo.FindStoredDuplicateCandidatesAsync(
            ResolveProbeDevices(chunk), from, to, MaxProbeChunkRows + 1, ct);

        if (candidates.Count > MaxProbeChunkRows)
        {
            _logger.LogDebug(
                "Duplicate candidates for {Count} sgv entries exceed {Cap} rows; probing per entry",
                chunk.Count, MaxProbeChunkRows);

            foreach (var (probe, index) in chunk)
            {
                ct.ThrowIfCancellationRequested();
                results[index] = await FindDuplicateAsync(probe.Device, probe.Type, probe.Mills, ct);
            }

            return;
        }

        foreach (var (probe, index) in chunk)
        {
            ct.ThrowIfCancellationRequested();
            var match = MatchAtMillisecond(candidates, probe);
            results[index] = match is null ? null : MatchOf(match);
        }
    }

    private static StoredEntryMatch MatchOf(SensorGlucose stored) =>
        new(EntryProjection.FromSensorGlucose(stored), stored.LegacyId);

    /// <summary>
    /// The single-entry probe's match rule, applied in memory: the newest candidate at the probe's
    /// millisecond whose device matches. <paramref name="candidates"/> arrive newest-first in the
    /// order that probe resolved ties by, so the first match is the row it returned.
    /// </summary>
    private static SensorGlucose? MatchAtMillisecond(
        IReadOnlyList<SensorGlucose> candidates, EntryDuplicateProbe probe)
    {
        var (from, to) = MillisecondOf(probe.Mills);
        var device = ColumnText.DeviceOrApp(probe.Device);

        for (var i = NewestBefore(candidates, to); i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (candidate.Timestamp < from)
                break;
            // The search is a starting point, not the bound: a wrong index here would report a
            // reading at another time as a duplicate and drop a real one.
            if (candidate.Timestamp >= to)
                continue;
            if (device is not null
                && !string.Equals(candidate.Device, device, StringComparison.Ordinal))
                continue;
            return candidate;
        }

        return null;
    }

    /// <summary>
    /// Index of the newest candidate before <paramref name="to"/>. A chunk's candidate list covers
    /// every probe, so scanning it from the front for each probe is quadratic in the batch; the
    /// list is sorted newest-first, so the probe's slice is a binary search away. The caller
    /// re-checks the bound, so this is an optimisation and not a correctness dependency.
    /// </summary>
    private static int NewestBefore(IReadOnlyList<SensorGlucose> candidates, DateTime to)
    {
        var low = 0;
        var high = candidates.Count;

        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (candidates[mid].Timestamp >= to)
                low = mid + 1;
            else
                high = mid;
        }

        return low;
    }

    /// <summary>
    /// The device filter for a chunk's fetch: <c>null</c> (every device) when any probe has no
    /// device, because such a probe matches a stored reading from any device.
    /// </summary>
    private static IReadOnlyCollection<string>? ResolveProbeDevices(
        List<(EntryDuplicateProbe probe, int index)> items)
    {
        var devices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (probe, _) in items)
        {
            if (probe.Device is null)
                return null;
            devices.Add(probe.Device);
        }
        return devices;
    }

    /// <summary>
    /// The half-open range <c>[mills, mills + 1 ms)</c>, whose ends a chunk of probes takes from its first
    /// and last probe. An entry the write refuses for its time is probed too, as V3 looks for a duplicate first.
    /// </summary>
    private static (DateTime From, DateTime To) MillisecondOf(long mills) =>
        (RepresentableInstant.Clamp(mills).ToUtcDateTime(), RepresentableInstant.Clamp(RepresentableInstant.Clamp(mills) + 1).ToUtcDateTime());

    #endregion

    #region Private — Filter resolution

    /// <summary>
    /// Resolves the demo source filter (<see cref="DemoReadScope"/>). Where demo data shows, returns the demo source
    /// to positively filter for demo data. Elsewhere, returns <c>null</c> (no source filter)
    /// and sets <c>excludeDemo</c> to <c>true</c> so callers post-filter demo records out.
    /// </summary>
    /// <remarks>
    /// The V4 repositories only support exact-match source filtering, not negation,
    /// so we post-filter demo records out instead.
    /// </remarks>
    private (string? Source, bool ExcludeDemo) ResolveDemoFilter()
    {
        if (_demoData.ShowsDemoData)
            return (DataSources.DemoService, false);

        // No source filter, but exclude demo rows after fetch
        return (null, true);
    }

    /// <summary>
    /// The canonical stream, without ephemeral sources when <paramref name="excludeDemo"/> is
    /// <c>true</c>: the sgv twin of <see cref="ExcludeDemoIfNeeded{T}"/>, applied in the query so
    /// paging pushes down.
    /// </summary>
    private static GlucoseStreams Canonical(bool excludeDemo) =>
        excludeDemo ? GlucoseStreams.CanonicalExcludingEphemeral : GlucoseStreams.Canonical;

    /// <summary>
    /// Filters out ephemeral (demo/test) records when <paramref name="exclude"/> is <c>true</c>.
    /// Returns the sequence unchanged when filtering is not needed.
    /// </summary>
    private static IEnumerable<HistoryRecord<T>> ExcludeDemoIfNeeded<T>(IEnumerable<HistoryRecord<T>> results, bool exclude)
        where T : IV4Record
    {
        return exclude
            ? results.Where(r => !DataSources.IsEphemeral(r.Record.DataSource))
            : results;
    }

    /// <summary>The window the query reads, or null when no instant falls in the find's bounds.</summary>
    private static (DateTime? From, DateTime? To)? ResolveTimeRange(EntryQuery query, FindQuery find)
    {
        if (!find.TryGetTimeWindow(out var from, out var to))
            return null;

        // DateString takes priority over Find-based time range. Both cannot be combined because
        // the V4 repos accept a single from/to window; DateString wins when both are present.
        if (UploaderTimestamp.TryParse(query.DateString, out var parsedDate))
        {
            from = parsedDate.UtcDateTime;
            to = from.Value.AddDays(1);
        }

        // Explicit FromMills/ToMills win outright — typed callers (alert replay) use these
        // instead of round-tripping through Find or DateString.
        if (query.FromMills.HasValue)
            from = query.FromMills.Value.ToUtcDateTime();
        if (query.ToMills.HasValue)
            to = query.ToMills.Value.ToUtcDateTime();

        return (from, to);
    }

    #endregion
}
