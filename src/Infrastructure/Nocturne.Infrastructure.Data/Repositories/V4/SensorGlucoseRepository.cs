using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for managing sensor glucose (CGM) records in the database. A deduplication
/// participant on top of the sync-key upsert and keyed delete of
/// <see cref="SyncUpsertRepositoryBase{TModel,TEntity}"/>, so it keeps only the <c>GetAsync</c>
/// overload that adds a keyset cursor, a patient device and glucose streams to the base read, the legacy entries projection, the tenant
/// last-reading watermark and the source/time-range deletes.
/// </summary>
public class SensorGlucoseRepository : SyncUpsertRepositoryBase<SensorGlucose, SensorGlucoseEntity>, ISensorGlucoseRepository
{
    private readonly IGlucoseReadingBroadcaster? _readingBroadcaster;
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of the <see cref="SensorGlucoseRepository"/> class.
    /// </summary>
    public SensorGlucoseRepository(
        INocturneDbContextFactory contextFactory,
        IDuplicateLinker linker,
        IAuditContext auditContext,
        ILogger<SensorGlucoseRepository> logger,
        TimeProvider time,
        IRecordChangePublisher? changes = null,
        IDataEventSink<Entry>? entrySink = null,
        IGlucoseReadingBroadcaster? readingBroadcaster = null
    )
        : base(contextFactory, auditContext, logger, changes, entrySink, linker)
    {
        _time = time;
        _readingBroadcaster = readingBroadcaster;
    }

    /// <summary>
    /// Relays the created readings newer than the tenant's last reading and no later than
    /// <see cref="DeviceClockSkew.LatestCredible"/>, so a restore, a gap-fill, a late upload of older
    /// history or a reading stamped hours ahead never reaches a client as the current reading.
    /// </summary>
    /// <remarks>
    /// Runs inside the write, before <see cref="AdvanceTenantLastReadingAsync"/> moves the tenant's
    /// <c>LastReadingAt</c> past this batch, so the column still holds the newest reading before it.
    /// </remarks>
    protected override async Task OnLiveVisibleCreatedAsync(
        IReadOnlyList<SensorGlucose> visibleCreated, CancellationToken ct)
    {
        if (_readingBroadcaster is null)
            return;

        DateTime? lastReadingAt;
        try
        {
            await using var ctx = await ContextFactory.CreateAsync(ct);
            lastReadingAt = await ctx.Tenants
                .Where(t => t.Id == ctx.TenantId)
                .Select(t => t.LastReadingAt)
                .FirstOrDefaultAsync(ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            Logger.LogError(ex, "Could not read the tenant's last reading; glucose_reading not relayed");
            return;
        }

        var current = Credible(visibleCreated, _time.GetUtcNow().UtcDateTime)
            .Where(r => lastReadingAt is not { } last || r.Timestamp > last)
            .ToList();
        if (current.Count > 0)
            await _readingBroadcaster.BroadcastAsync(current, ct);
    }

    /// <summary>The readings dated no later than <see cref="DeviceClockSkew.LatestCredible"/>.</summary>
    private static IEnumerable<SensorGlucose> Credible(IEnumerable<SensorGlucose> readings, DateTime now)
    {
        var latestCredibleMills = DeviceClockSkew.LatestCredible(now).ToMills();
        return readings.Where(r => r.Mills <= latestCredibleMills);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<SensorGlucose>> GetForEntriesAsync(
        DateTime? from, DateTime? to, string? device, string? source,
        int limit = 100, int offset = 0, bool descending = true,
        DateTime? afterTimestamp = null, Guid? afterId = null,
        CancellationToken ct = default, Guid? patientDeviceId = null,
        GlucoseStreams streams = GlucoseStreams.All)
    {
        var asked = new HistoryReadWindow.TimePage(from, to, limit, offset, descending);
        return device is null && afterTimestamp is null && afterId is null && patientDeviceId is null
            && await HistoryReadWindow.PageAsync(
                this, $"entries:{streams}:{source}", asked, r => r.Row.Record.Timestamp, ReadAsync) is { } held
                ? Readings(Served(
                    [.. held.Select(r => r.Row)],
                    held.Where(r => r.Group is not null).DistinctBy(r => r.Row.Record.Id).ToDictionary(r => r.Row.Record.Id, r => r.Group!)))
                : Readings(await ReadForEntriesAsync(from, to, device, source, limit, offset, descending,
                    afterTimestamp, afterId, patientDeviceId, streams, orderByValue: false, includeDeleted: false, ct));

        async Task<List<EntryRow>> ReadAsync(HistoryReadWindow.TimePage page)
        {
            await using var ctx = await ContextFactory.CreateAsync(ct);
            var rows = await ReadRowsForEntriesAsync(ctx, page.From, page.To, device: null, source, page.Limit, page.Offset,
                page.Descending, afterTimestamp: null, afterId: null, patientDeviceId: null, streams, orderByValue: false,
                includeDeleted: false, ct);
            var groups = await DuplicateGroupServing.LiveGroupsAsync<SensorGlucoseEntity>(ctx, [.. rows.Select(r => r.Record.Id)], ct);
            return [.. rows.Select(r => new EntryRow(r, groups.GetValueOrDefault(r.Record.Id)))];
        }
    }

    /// <summary>
    /// A reading as stored, with its duplicate group. A group is served once a page, at the first of its records there,
    /// so what a page serves is worked out from its own rows.
    /// </summary>
    private sealed record EntryRow(HistoryRecord<SensorGlucose> Row, DuplicateGroupServing.LiveGroup<SensorGlucoseEntity>? Group);

    /// <inheritdoc />
    public async Task<IEnumerable<SensorGlucose>> GetForEntriesByValueAsync(
        DateTime? from, DateTime? to, string? source, int limit, int offset, bool descending,
        CancellationToken ct = default, GlucoseStreams streams = GlucoseStreams.All) =>
        Readings(await ReadForEntriesAsync(from, to, device: null, source, limit, offset, descending,
            afterTimestamp: null, afterId: null, patientDeviceId: null, streams, orderByValue: true, includeDeleted: false, ct));

    /// <inheritdoc />
    public Task<IReadOnlyList<HistoryRecord<SensorGlucose>>> GetForEntriesIncludingDeletedAsync(
        DateTime? from, DateTime? to, string? source, int limit, int offset, bool descending, bool orderByValue,
        GlucoseStreams streams, CancellationToken ct = default) =>
        ReadForEntriesAsync(from, to, device: null, source, limit, offset, descending,
            afterTimestamp: null, afterId: null, patientDeviceId: null, streams, orderByValue, includeDeleted: true, ct);

    private static IEnumerable<SensorGlucose> Readings(IReadOnlyList<HistoryRecord<SensorGlucose>> rows) =>
        rows.Select(r => r.Record).ToList();

    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout serves every sgv it stores. A reader of these entries cannot see
    /// <see cref="SensorGlucose.Quality"/>, so an untrusted reading
    /// (<see cref="SensorGlucoseQualityRules.IsTrusted"/>) is left out of a live read before the limit,
    /// and a read that includes deleted rows serves it as deleted, as
    /// <see cref="GetCanonicalModifiedSinceAsync"/> delivers it.
    /// </remarks>
    private async Task<IReadOnlyList<HistoryRecord<SensorGlucose>>> ReadForEntriesAsync(
        DateTime? from, DateTime? to, string? device, string? source,
        int limit, int offset, bool descending,
        DateTime? afterTimestamp, Guid? afterId, Guid? patientDeviceId,
        GlucoseStreams streams, bool orderByValue, bool includeDeleted, CancellationToken ct)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ServeForEntriesAsync(
            ctx,
            await ReadRowsForEntriesAsync(ctx, from, to, device, source, limit, offset, descending,
                afterTimestamp, afterId, patientDeviceId, streams, orderByValue, includeDeleted, ct),
            ct);
    }

    private static async Task<List<HistoryRecord<SensorGlucose>>> ReadRowsForEntriesAsync(
        NocturneDbContext ctx, DateTime? from, DateTime? to, string? device, string? source,
        int limit, int offset, bool descending,
        DateTime? afterTimestamp, Guid? afterId, Guid? patientDeviceId,
        GlucoseStreams streams, bool orderByValue, bool includeDeleted, CancellationToken ct)
    {
        var rows = await BuildReadQuery(ctx, from, to, device, source, limit, offset,
                descending, afterTimestamp, afterId, patientDeviceId, streams, orderByValue, includeDeleted,
                narrow: includeDeleted ? null : query => query.Trusted())
            .Select(e => new
            {
                Record = new SensorGlucose
                {
                    Id = e.Id,
                    LegacyId = e.LegacyId,
                    Timestamp = e.Timestamp,
                    CreatedAt = e.SysCreatedAt,
                    ModifiedAt = e.SysUpdatedAt,
                    Device = e.Device,
                    App = e.App,
                    DataSource = e.DataSource,
                    UtcOffset = e.UtcOffset,
                    PatientDeviceId = e.PatientDeviceId,
                    Mgdl = e.Mgdl,
                    Direction = SensorGlucoseMapper.ParseDirection(e.Direction),
                    TrendRate = e.TrendRate,
                    Noise = e.Noise,
                    Filtered = e.Filtered,
                    Unfiltered = e.Unfiltered,
                    Delta = e.Delta,
                    Rssi = e.Rssi,
                    Quality = SensorGlucoseWireFields.ParseQuality(e.Quality),
                    SensorStatus = e.SensorStatus,
                    OutsideSensorRange = SensorGlucoseWireFields.ParseRangeSide(e.OutsideSensorRange),
                },
                e.AdditionalPropertiesJson,
                Deleted = e.DeletedAt != null || e.Quality == SensorGlucoseQualityRules.InvalidStored,
            })
            .ToListAsync(ct);
        return rows
            .Select(r =>
            {
                r.Record.AdditionalProperties = V4RecordHeaderMapper.ReadAdditionalProperties(r.AdditionalPropertiesJson);
                return new HistoryRecord<SensorGlucose>(r.Record, r.Deleted);
            })
            .ToList();
    }

    /// <summary>
    /// <paramref name="rows"/> as the legacy entries serve them, each duplicate group once
    /// (<see cref="DuplicateGroupServing"/>), the group's identity carried as the served record's legacy id.
    /// </summary>
    private async Task<IReadOnlyList<HistoryRecord<SensorGlucose>>> ServeForEntriesAsync(
        NocturneDbContext ctx, IReadOnlyList<HistoryRecord<SensorGlucose>> rows, CancellationToken ct) =>
        Served(rows, await DuplicateGroupServing.LiveGroupsAsync<SensorGlucoseEntity>(ctx, [.. rows.Select(r => r.Record.Id).Distinct()], ct));

    private static IReadOnlyList<HistoryRecord<SensorGlucose>> Served(
        IReadOnlyList<HistoryRecord<SensorGlucose>> rows,
        IReadOnlyDictionary<Guid, DuplicateGroupServing.LiveGroup<SensorGlucoseEntity>> groups)
    {
        var served = DuplicateGroupServing.Serve<SensorGlucoseEntity, SensorGlucose>(
            [.. rows.Select(r => r.Record)], groups, SensorGlucoseMapper.ToDomainModel);
        return
        [
            .. rows.Zip(served, (row, record) => (row, record))
                .Where(r => r.record is not null)
                .Select(r => r.row with { Record = ServedUnderIdentity(r.record!) }),
        ];
    }

    private static SensorGlucose ServedUnderIdentity(ServedRecord<SensorGlucose> served)
    {
        if (served.ServedAsAnother)
            served.Record.LegacyId = EntryProjection.ServedId(served.Id, served.LegacyId);
        return served.Record;
    }

    /// <inheritdoc />
    public async Task<SensorGlucose?> GetServedForEntriesAsync(SensorGlucose reading, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var served = await DuplicateGroupServing.ServeAsync<SensorGlucoseEntity, SensorGlucose>(ctx, [reading], ToDomain, ct, fresh: true);
        return served[0] is { } record && (record.ServedAsAnother || !ReferenceEquals(record.Record, reading))
            ? ServedUnderIdentity(record)
            : null;
    }

    /// <inheritdoc />
    public async Task<Guid?> GetServedPrimaryIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await DuplicateGroupServing.ServedPrimaryIdAsync<SensorGlucoseEntity>(ctx, id, ct);
    }

    /// <inheritdoc />
    protected override Entry? ProjectToLegacyEntry(SensorGlucose model) => EntryProjection.FromSensorGlucose(model);

    /// <summary>
    /// Canonical-stream gate for the single-stream surfaces: a live write reaches v1/v3 realtime
    /// clients and the Home Assistant relay only as a canonical read shows it, so neither a duplicate
    /// copy, another stream's losing reading nor an untrusted one
    /// (<see cref="SensorGlucoseQualityRules.IsTrusted"/>) interleaves into their feed, and a duplicate
    /// group's primary goes out as the group, under the id its clients hold (<see cref="DuplicateGroupServing"/>).
    /// Runs after the write's dedup, so it reads the flags both left. Failures fail open: a broadcast is
    /// better than a silent drop.
    /// </summary>
    /// <remarks>
    /// This read and the one in <see cref="OnLiveVisibleCreatedAsync"/> run after the write has
    /// committed, from <c>RaiseBroadcastAsync</c>. A failure of either, a defect included, is logged at
    /// error and isolated, as a broadcast is (<c>ISignalRBroadcastService</c>): it must not fail the
    /// committed write or skip <see cref="AdvanceTenantLastReadingAsync"/>. Only the caller's
    /// cancellation propagates.
    /// </remarks>
    protected override async Task<IReadOnlyList<SensorGlucose>> FilterLegacyProjectionAsync(
        IReadOnlyList<SensorGlucose> models, CancellationToken ct)
    {
        try
        {
            await using var ctx = await ContextFactory.CreateAsync(ct);
            var ids = models.Select(m => m.Id).ToArray();
            var shown = (await ctx.SensorGlucose.AsNoTracking()
                    .ExcludeDuplicates()
                    .Trusted()
                    .Where(e => ids.Contains(e.Id))
                    .Where(Canonical)
                    .Select(e => e.Id)
                    .ToListAsync(ct))
                .ToHashSet();
            var served = await DuplicateGroupServing.ServeAsync<SensorGlucoseEntity, SensorGlucose>(
                ctx, [.. models.Where(m => shown.Contains(m.Id))], ToDomain, ct, fresh: true);
            return [.. served.OfType<ServedRecord<SensorGlucose>>().Select(ServedUnderIdentity)];
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            Logger.LogError(ex, "Canonical stream gate failed; broadcasting unfiltered");
            return models;
        }
    }

    /// <summary>
    /// Saves the write and recomputes the buckets it left and reached, in one transaction. A commit that
    /// reported failure is judged by its transaction, as for the bulk write
    /// (<see cref="V4RepositoryBase{TModel,TEntity}.BulkWriteAsync"/>), so a committed attempt keeps the
    /// ids it promoted. A single save has no compare-and-set, so no result stands without the check; like the
    /// bulk write's updates, it is last writer wins.
    /// </summary>
    protected override Task<int> SaveWriteAsync(
        NocturneDbContext ctx, SensorGlucoseEntity written, DateTime? vacatedAt, StreamFlips flips, CancellationToken ct) =>
        ctx.ExecuteInTransactionJudgedByCommitAsync(async token =>
        {
            // Stryker disable once Statement : a retry after a rolled-back attempt promotes the same ids again and AnnouncePromotedAsync drops repeats; a lost commit acknowledgement is judged committed on PostgreSQL and not retried
            flips.Clear();
            await GlucoseStreamFlags.LockAsync(ctx, token);
            var saved = await ctx.SaveChangesAsync(token);
            var flipped = await GlucoseStreamFlags.RecomputeAsync(
                ctx, vacatedAt is { } before ? [written.Timestamp, before] : [written.Timestamp], stamp: true, token);
            flips.Take(flipped);
            return saved;
        },
        // Stryker disable once Boolean : true differs from false only when the commit did not land, which only LostCommitAcknowledgementPostgresTests (BeforeCommit), outside the mutation run, exercises for a single write
        standsWithoutCheck: _ => false,
        ct: ct);

    /// <inheritdoc />
    protected override Task BeginBulkWriteAsync(NocturneDbContext ctx, CancellationToken ct) =>
        GlucoseStreamFlags.LockAsync(ctx, ct);

    /// <inheritdoc />
    protected override async Task OnBulkSavedAsync(
        NocturneDbContext ctx, IReadOnlyList<SensorGlucoseEntity> written, IReadOnlyList<DateTime> vacatedAt,
        StreamFlips flips, CancellationToken ct)
    {
        var flipped = await GlucoseStreamFlags.RecomputeAsync(
            ctx, [.. written.Select(e => e.Timestamp), .. vacatedAt], stamp: true, ct);
        flips.Take(flipped);
    }

    /// <inheritdoc />
    protected override SensorGlucoseEntity ToEntity(SensorGlucose model) => SensorGlucoseMapper.ToEntity(model);

    /// <inheritdoc />
    protected override SensorGlucose ToDomain(SensorGlucoseEntity entity) => SensorGlucoseMapper.ToDomainModel(entity);

    /// <inheritdoc />
    protected override void ApplyUpdate(SensorGlucoseEntity target, SensorGlucose source) => SensorGlucoseMapper.UpdateEntity(target, source);

    /// <summary>
    /// Gets sensor glucose records based on filter criteria.
    /// Hides the non-primary copies of duplicate groups.
    /// </summary>
    /// <param name="from">Optional start timestamp filter.</param>
    /// <param name="to">Optional end timestamp filter.</param>
    /// <param name="device">Optional device filter.</param>
    /// <param name="source">Optional data source filter.</param>
    /// <param name="limit">The maximum number of records to return.</param>
    /// <param name="offset">The number of records to skip.</param>
    /// <param name="descending">Whether to sort by timestamp in descending order.</param>
    /// <param name="afterTimestamp">Keyset cursor timestamp. When paired with <paramref name="afterId"/>, replaces offset-based pagination.</param>
    /// <param name="afterId">Keyset cursor record ID (tiebreaker). When paired with <paramref name="afterTimestamp"/>, replaces offset-based pagination.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="patientDeviceId">Matched against the registered patient-device link and combined
    /// with <paramref name="device"/> when both are set. Last so positional callers ending at
    /// <paramref name="ct"/> are unaffected.</param>
    /// <param name="streams">Which of the tenant's concurrent CGM streams to return.</param>
    /// <returns>A collection of sensor glucose records.</returns>
    public async Task<IEnumerable<SensorGlucose>> GetAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        int limit = 100,
        int offset = 0,
        bool descending = true,
        DateTime? afterTimestamp = null,
        Guid? afterId = null,
        CancellationToken ct = default,
        Guid? patientDeviceId = null,
        GlucoseStreams streams = GlucoseStreams.All
    )
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await BuildReadQuery(ctx, from, to, device, source, limit, offset,
            descending, afterTimestamp, afterId, patientDeviceId, streams).ToListAsync(ct);
        return entities.Select(SensorGlucoseMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<SensorGlucose>> GetTrustedAsync(
        DateTime? from, DateTime? to, int limit, int offset, bool descending, CancellationToken ct = default,
        string? source = null, GlucoseStreams streams = GlucoseStreams.Canonical)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await BuildReadQuery(ctx, from, to, device: null, source, limit, offset,
                descending, afterTimestamp: null, afterId: null, patientDeviceId: null, streams,
                narrow: query => query.Trusted())
            .ToListAsync(ct);
        return entities.Select(SensorGlucoseMapper.ToDomainModel);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Walks <c>ix_sensor_glucose_tenant_visible_timestamp_id</c> back from <paramref name="to"/> and stops
    /// at the first usable reading, so it passes over only the readings with no value since then.
    /// </remarks>
    public async Task<SensorGlucose?> GetLatestUsableAsync(
        DateTime from, DateTime to, string? source, GlucoseStreams streams, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await BuildReadQuery(ctx, from, to, device: null, source, limit: 1, offset: 0,
                descending: true, afterTimestamp: null, afterId: null, patientDeviceId: null, streams,
                narrow: query => query.WithUsableValue())
            .FirstOrDefaultAsync(ct);
        return entity is null ? null : SensorGlucoseMapper.ToDomainModel(entity);
    }

    /// <inheritdoc />
    public async Task<SensorGlucose?> GetLatestUsableOfDeviceAsync(
        Guid patientDeviceId, DateTime from, DateTime to, string? source, CancellationToken ct = default) =>
        (await ReadUsableOfDeviceAsync(patientDeviceId, from, to, source, limit: 1, ct)).FirstOrDefault();

    /// <inheritdoc />
    public async Task<IReadOnlyList<SensorGlucose>> GetUsableOfDeviceAsync(
        Guid patientDeviceId, DateTime from, DateTime to, string? source, CancellationToken ct = default) =>
        await ReadUsableOfDeviceAsync(patientDeviceId, from, to, source, int.MaxValue, ct);

    private async Task<List<SensorGlucose>> ReadUsableOfDeviceAsync(
        Guid patientDeviceId, DateTime from, DateTime to, string? source, int limit, CancellationToken ct)
    {
        var asked = new HistoryReadWindow.TimePage(from, to, limit, 0, Descending: true);
        var entities = await HistoryReadWindow.PageAsync(
                this, $"usable:{patientDeviceId}:{source}", asked, e => e.Timestamp, ReadAsync)
            ?? await ReadAsync(asked);
        return entities.ConvertAll(SensorGlucoseMapper.ToDomainModel);

        async Task<List<SensorGlucoseEntity>> ReadAsync(HistoryReadWindow.TimePage page)
        {
            await using var ctx = await ContextFactory.CreateAsync(ct);
            var query = ctx.SensorGlucose.AsNoTracking()
                .WithUsableValue()
                .Where(e => e.PatientDeviceId == patientDeviceId)
                .InWindow(page.From, page.To);
            query = source is null ? WithoutEphemeral(query) : query.Where(e => e.DataSource == source);
            // A copy comes after the reading it copies, newest first.
            var ordered = page.Descending
                ? query.OrderByDescending(e => e.Timestamp).ThenBy(e => e.IsDuplicate).ThenByDescending(e => e.Id)
                : query.OrderBy(e => e.Timestamp).ThenByDescending(e => e.IsDuplicate).ThenBy(e => e.Id);
            return await ordered.Take(page.Limit).ToListAsync(ct);
        }
    }

    /// <inheritdoc />
    public async Task<int> CountTrustedAsync(DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await OfCanonicalStream(ctx, from, to, query => query.Trusted()).CountAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DateTime>> GetUsableTimesAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await OfCanonicalStream(ctx, from, to, query => query.WithUsableValue()).Select(e => e.Timestamp).ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<DateTime?> GetFirstUsableTimeAsync(CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await OfCanonicalStream(ctx, from: null, to: null, query => query.WithUsableValue())
            .OrderBy(e => e.Timestamp)
            .Select(e => (DateTime?)e.Timestamp)
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DateTime>> GetHeldTimesAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.SensorGlucose.IncludingDeleted().AsNoTracking()
            .WhereBlocksRecreation()
            .InWindow(from, to)
            .Where(e => e.DataSource == source)
            .Select(e => e.Timestamp)
            .ToListAsync(ct);
    }

    private IQueryable<SensorGlucoseEntity> OfCanonicalStream(
        NocturneDbContext ctx, DateTime? from, DateTime? to, Func<IQueryable<SensorGlucoseEntity>, IQueryable<SensorGlucoseEntity>> narrow) =>
        Matching(ctx.SensorGlucose.AsNoTracking(), from, to, device: null, source: null,
            query => narrow(WithAttribution(query, patientDeviceId: null, GlucoseStreams.Canonical)));

    /// <inheritdoc />
    public async Task<int> CountAsync(
        DateTime? from, DateTime? to, string? device, string? source, Guid? patientDeviceId,
        GlucoseStreams streams = GlucoseStreams.All, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await Matching(
            ctx.SensorGlucose.AsNoTracking(), from, to, device, source,
            query => WithAttribution(query, patientDeviceId, streams))
            .CountAsync(ct);
    }

    /// <inheritdoc />
    /// <remarks>NIGHTSCOUT-COMPAT: as <see cref="ReadForEntriesAsync"/> leaves the untrusted readings out.</remarks>
    public async Task<int> CountForEntriesAsync(
        DateTime? from, DateTime? to, string? source, GlucoseStreams streams, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await Matching(ctx.SensorGlucose.AsNoTracking(), from, to, device: null, source,
                query => WithAttribution(query, patientDeviceId: null, streams).Trusted())
            .CountAsync(ct);
    }

    public async Task<IEnumerable<SensorGlucose>> GetForAnalyticsAsync(
        DateTime? from, DateTime? to, string? device, string? source,
        int limit = 100, int offset = 0, bool descending = true,
        DateTime? afterTimestamp = null, Guid? afterId = null,
        CancellationToken ct = default, Guid? patientDeviceId = null,
        GlucoseStreams streams = GlucoseStreams.All)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var exclusions = await StatisticsExclusions.ReadAsync(ctx, ct);
        return await BuildReadQuery(ctx, from, to, device, source, limit, offset,
                descending, afterTimestamp, afterId, patientDeviceId, streams,
                narrow: query => query.CountedInStatistics(exclusions))
            .Select(e => new SensorGlucose
            {
                Id = e.Id,
                Timestamp = e.Timestamp,
                Mgdl = e.Mgdl,
                PatientDeviceId = e.PatientDeviceId,
                DataSource = e.DataSource,
                Device = e.Device,
                UtcOffset = e.UtcOffset,
                Direction = SensorGlucoseMapper.ParseDirection(e.Direction),
                TrendRate = e.TrendRate,
                Noise = e.Noise,
                OutsideSensorRange = SensorGlucoseWireFields.ParseRangeSide(e.OutsideSensorRange),
            })
            .ToListAsync(ct);
    }

    private static IQueryable<SensorGlucoseEntity> BuildReadQuery(
        NocturneDbContext ctx, DateTime? from, DateTime? to, string? device, string? source,
        int limit, int offset, bool descending,
        DateTime? afterTimestamp, Guid? afterId, Guid? patientDeviceId,
        GlucoseStreams streams, bool orderByValue = false, bool includeDeleted = false,
        Func<IQueryable<SensorGlucoseEntity>, IQueryable<SensorGlucoseEntity>>? narrow = null)
    {
        return PagedRead(
            includeDeleted ? ctx.SensorGlucose.IncludingDeleted().AsNoTracking() : ctx.SensorGlucose.AsNoTracking(),
            from, to, device, source, limit, offset, descending,
            query =>
            {
                query = WithAttribution(query, patientDeviceId, streams, includeDeleted);
                return narrow is null ? query : narrow(query);
            },
            afterTimestamp, afterId,
            query => orderByValue
                ? descending
                    ? query.OrderByDescending(e => e.Mgdl).ThenByDescending(e => e.Timestamp).ThenByDescending(e => e.Id)
                    : query.OrderBy(e => e.Mgdl).ThenBy(e => e.Timestamp).ThenBy(e => e.Id)
                : query.InObservationOrder(descending));
    }

    /// <summary>The readings that stand for their bucket: not the secondary stream's.</summary>
    private static readonly Expression<Func<SensorGlucoseEntity, bool>> Canonical = e => !e.IsSecondaryStream;

    /// <inheritdoc/>
    /// <remarks>Leaves out a reading a later change of the write made secondary again.</remarks>
    protected override IQueryable<SensorGlucoseEntity> Announceable(IQueryable<SensorGlucoseEntity> rows) =>
        rows.Where(Canonical);

    /// <remarks>
    /// With <paramref name="includeDeleted"/>, a deleted or untrusted reading is kept whichever stream it was, as
    /// <see cref="GetCanonicalModifiedSinceAsync"/> keeps it.
    /// </remarks>
    private static IQueryable<SensorGlucoseEntity> WithAttribution(
        IQueryable<SensorGlucoseEntity> query, Guid? patientDeviceId, GlucoseStreams streams, bool includeDeleted = false)
    {
        if (patientDeviceId.HasValue)
            query = query.Where(e => e.PatientDeviceId == patientDeviceId.Value);
        if (streams != GlucoseStreams.All)
            query = includeDeleted
                ? query.CanonicalOrDeliveredAsDeleted()
                : query.Where(Canonical);
        if (streams == GlucoseStreams.CanonicalExcludingEphemeral)
            query = WithoutEphemeral(query);
        return query;
    }

    private static IQueryable<SensorGlucoseEntity> WithoutEphemeral(IQueryable<SensorGlucoseEntity> query) =>
        query.Where(e => e.DataSource == null
            || (e.DataSource != DataSources.DemoService && e.DataSource != DataSources.Testing));

    /// <inheritdoc />
    public override async Task<SyncUpsert<SensorGlucose>> UpsertAsync(
        SensorGlucose model, WriteOrigin origin, CancellationToken ct = default)
    {
        var written = await base.UpsertAsync(model, origin, ct);
        await AdvanceTenantLastReadingAsync([written.Record], ct);
        return written;
    }

    /// <inheritdoc />
    protected override async Task<BulkWrite<SensorGlucose>> BulkWriteAsync(
        List<SensorGlucose> records, WriteOrigin origin, bool updateByLegacyId, IReadOnlyList<ReplacedRecords> replaced,
        CancellationToken ct)
    {
        var written = await base.BulkWriteAsync(records, origin, updateByLegacyId, replaced, ct);
        await AdvanceTenantLastReadingAsync([.. written], ct);
        return written;
    }

    /// <inheritdoc />
    public override async Task<BulkWrite<SensorGlucose>> MoveHereAsync(
        SensorGlucose record, IReadOnlyList<IRecordRetirement> from, WriteOrigin origin, CancellationToken ct = default)
    {
        var written = await base.MoveHereAsync(record, from, origin, ct);
        await AdvanceTenantLastReadingAsync([.. written], ct);
        return written;
    }

    /// <summary>
    /// Advances the tenant's LastReadingAt to the newest <see cref="Credible"/> written reading
    /// timestamp, held at now (never backwards). Maintained here, the one chokepoint every
    /// sensor glucose write passes through, so uploader POSTs, connector publishes, and imports
    /// all keep it current; the alert sweep and tenant overview read the column as the cheap
    /// "when did CGM data last arrive" signal without querying the readings table. Reading time,
    /// not ingestion time: a backfill of old history must not make a silent sensor look fresh.
    /// </summary>
    private async Task AdvanceTenantLastReadingAsync(
        IReadOnlyCollection<SensorGlucose> written, CancellationToken ct)
    {
        // A reading stamped far ahead does not say when data last arrived, so counting it as now would
        // hold off signal loss. One within the tolerance is held at now, or the column, which only
        // advances, would stay ahead of the clock.
        var now = _time.GetUtcNow().UtcDateTime;
        var newest = Credible(written, now).Select(r => r.Timestamp).DefaultIfEmpty().Max();
        if (newest == default)
            return;

        newest = TimeBounds.Earlier(now, newest);

        try
        {
            await using var ctx = await ContextFactory.CreateAsync(ct);
            if (ctx.TenantId == Guid.Empty)
                return;

            await ctx.Tenants
                .Where(t => t.Id == ctx.TenantId
                    && (t.LastReadingAt == null || t.LastReadingAt < newest))
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.LastReadingAt, newest), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Failed to advance tenant LastReadingAt");
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Queries raw storage without the duplicate filter: a reading whose copies
    /// are all linked non-primary is still a stored duplicate, and hiding it here caused uploads
    /// from a second source to re-insert their whole window on every cycle.
    /// </remarks>
    public override async Task<SensorGlucose?> FindStoredDuplicateAsync(
        string? device, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await StoredDuplicateQuery(ctx, device is null ? null : [device], from, to)
            .FirstOrDefaultAsync(ct);
        return entity is null ? null : SensorGlucoseMapper.ToDomainModel(entity);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SensorGlucose>> FindStoredDuplicateCandidatesAsync(
        IReadOnlyCollection<string>? devices, DateTime from, DateTime to, int limit,
        CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await StoredDuplicateQuery(ctx, devices, from, to)
            .Take(limit)
            .ToListAsync(ct);
        return entities.Select(SensorGlucoseMapper.ToDomainModel).ToList();
    }

    /// <summary>
    /// The duplicate probe's query, shared by the single-entry and whole-batch forms so both see
    /// the same rows in the same order. Deliberately without the duplicate filter.
    /// </summary>
    private static IQueryable<SensorGlucoseEntity> StoredDuplicateQuery(
        NocturneDbContext ctx, IReadOnlyCollection<string>? devices, DateTime from, DateTime to)
    {
        var query = ctx.SensorGlucose.AsNoTracking()
            .Where(e => e.Timestamp >= from && e.Timestamp < to);
        if (devices is { Count: 1 })
        {
            // One device is the overwhelmingly common case (a single uploader): keep it an
            // equality so the plan stays the index seek the multi-device `= ANY` cannot be.
            var device = ColumnText.DeviceOrApp(devices.First());
            query = query.Where(e => e.Device == device);
        }
        else if (devices is { Count: > 1 })
        {
            // `= ANY($1)`, generic-planned once auto-prepare has run it ten times on a connection. The
            // list is a chunk's devices, a handful, which a custom plan searches end to end as well
            // (ArrayFilterPlans.HashedArrayLength).
            var stored = devices.Select(d => ColumnText.DeviceOrApp(d)).Distinct(StringComparer.Ordinal).ToList();
            query = query.Where(e => e.Device != null && stored.Contains(e.Device));
        }
        return query.OrderByDescending(e => e.Timestamp).ThenByDescending(e => e.Id);
    }

    /// <inheritdoc />
    public async Task<int> DeleteAsync(RecordSelector selector, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx, ctx.SensorGlucose.Selected(selector), selector.Scope, DuplicateDelete.PromoteSurvivor, origin, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SensorGlucose>> GetAttributedReadingTimesAsync(
        Guid patientDeviceId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.SensorGlucose.AsNoTracking()
            .WithUsableValue()
            .Where(e => e.PatientDeviceId == patientDeviceId && e.Timestamp >= from && e.Timestamp <= to)
            .OrderBy(e => e.Timestamp)
            .Select(e => new SensorGlucose { Timestamp = e.Timestamp, UtcOffset = e.UtcOffset, DataSource = e.DataSource })
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    /// <remarks>Read as <see cref="StreamReadingsOfAsync"/> selects.</remarks>
    public async Task<SensorGlucose?> GetStreamPredecessorAsync(
        SensorGlucose reading, DateTime since, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await (await StreamReadingsOfAsync(ctx, reading, since, includeReading: false, ct))
            .OrderByDescending(e => e.Timestamp)
            .ThenByDescending(e => e.Id)
            .FirstOrDefaultAsync(ct);
        return entity is null ? null : SensorGlucoseMapper.ToDomainModel(entity);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Read as <see cref="StreamReadingsOfAsync"/> selects, each non-primary copy with its group's primary
    /// (<see cref="WithPrimariesAsync"/>).
    /// </remarks>
    public async Task<IReadOnlyList<(SensorGlucose Reading, Guid? DuplicateOf)>> GetStreamSeriesAsync(
        SensorGlucose newest, DateTime since, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = await (await StreamReadingsOfAsync(ctx, newest, since, includeReading: true, ct))
            .OrderBy(e => e.Timestamp)
            .ThenBy(e => e.Id)
            .ToListAsync(ct);
        return await WithPrimariesAsync(ctx, rows, ct);
    }

    /// <summary>
    /// The live readings with a usable value (<see cref="SensorGlucoseQualityRules.HasUsableValue"/>) of
    /// <paramref name="reading"/>'s stream and data source timestamped in [<paramref name="since"/>, the
    /// reading's timestamp], hidden copies included, leaving out the copies in the reading's own
    /// duplicate group, and the reading itself unless <paramref name="includeReading"/>.
    /// </summary>
    /// <remarks>
    /// A range of <c>ix_sensor_glucose_tenant_timestamp</c>, which unlike the partial list indexes
    /// keeps the duplicate copies, filtered by stream and data source. The own group is read first and
    /// left out as values (<see cref="DuplicateGroupPrimaries.GroupLinksAsync(NocturneDbContext, IReadOnlyCollection{RecordType}, Guid[], CancellationToken)"/>).
    /// </remarks>
    private static async Task<IQueryable<SensorGlucoseEntity>> StreamReadingsOfAsync(
        NocturneDbContext ctx, SensorGlucose reading, DateTime since, bool includeReading, CancellationToken ct)
    {
        var at = reading.Timestamp;
        var id = reading.Id;

        var dataSource = reading.DataSource ?? "";
        var query = ctx.SensorGlucose.AsNoTracking()
            .WithUsableValue()
            .Where(e => e.Timestamp >= since && e.Timestamp <= at && (e.DataSource ?? "") == dataSource);
        if (reading.PatientDeviceId is { } deviceId)
        {
            query = query.Where(e => e.PatientDeviceId == deviceId);
        }
        else
        {
            var device = ColumnText.DeviceOrApp(reading.Device) ?? "";
            query = query.Where(e => e.PatientDeviceId == null && (e.Device ?? "") == device);
        }

        var leftOut = (await DuplicateGroupPrimaries.GroupLinksAsync(ctx, RecordType.SensorGlucose, [id], ct))
            .Select(link => link.RecordId)
            .Where(member => member != id)
            .ToList();
        if (!includeReading)
            leftOut.Add(id);
        return query.Where(e => !leftOut.Contains(e.Id));
    }

    /// <summary>
    /// <paramref name="rows"/>, each non-primary copy with the primary of its duplicate group, which is
    /// null when the group has none.
    /// </summary>
    /// <remarks>The groups are read apart from the rows, as <see cref="StreamReadingsOfAsync"/> reads them.</remarks>
    private static async Task<IReadOnlyList<(SensorGlucose Reading, Guid? DuplicateOf)>> WithPrimariesAsync(
        NocturneDbContext ctx, List<SensorGlucoseEntity> rows, CancellationToken ct)
    {
        var links = await DuplicateGroupPrimaries.GroupLinksAsync(
            ctx, RecordType.SensorGlucose, [.. rows.Where(e => e.IsDuplicate).Select(e => e.Id)], ct);
        var groupOf = links.DistinctBy(link => link.RecordId).ToDictionary(link => link.RecordId, link => link.CanonicalId);
        var primaryOf = links.Where(link => link.IsPrimary)
            .DistinctBy(link => link.CanonicalId)
            .ToDictionary(link => link.CanonicalId, link => link.RecordId);

        Guid? DuplicateOf(SensorGlucoseEntity e) =>
            e.IsDuplicate && groupOf.TryGetValue(e.Id, out var group) && primaryOf.TryGetValue(group, out var primary)
                ? primary
                : null;
        return rows.Select(e => (SensorGlucoseMapper.ToDomainModel(e), DuplicateOf(e))).ToList();
    }

    /// <inheritdoc />
    public async Task<IEnumerable<GlucoseStreamArrival>> GetStreamFirstArrivalsAsync(CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var streams = ctx.SensorGlucose.AsNoTracking()
            .GroupBy(e => new { e.WriterGrantId, e.DataSource, e.Device })
            .Select(g => new { g.Key.WriterGrantId, g.Key.DataSource, g.Key.Device, First = g.Min(e => e.SysCreatedAt) });
        var rows = await ctx.WriteWithHistoryClampLiftedAsync(token => streams.ToListAsync(token), ct);
        return rows.Select(r => new GlucoseStreamArrival(r.WriterGrantId, r.DataSource, r.Device, r.First)).ToList();
    }

    /// <inheritdoc />
    public async Task<IEnumerable<GlucoseStreamReading>> GetStreamReadingsAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.SensorGlucose.AsNoTracking()
            .Where(e => e.Timestamp >= from && e.Timestamp <= to)
            .Select(e => new GlucoseStreamReading(e.Id, e.Timestamp, e.WriterGrantId, e.DataSource, e.Device))
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GlucoseArrival>> GetArrivalsAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.SensorGlucose.AsNoTracking()
            .WithUsableValue()
            .Where(e => e.Timestamp >= from && e.Timestamp < to)
            .Select(e => new GlucoseArrival(
                new GlucoseStreamReading(e.Id, e.Timestamp, e.WriterGrantId, e.DataSource, e.Device),
                e.SysCreatedAt, e.PatientDeviceId, !e.IsDuplicate && !e.IsSecondaryStream))
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(SensorGlucose Reading, Guid? DuplicateOf)>> GetHiddenAsync(
        DateTime from, DateTime to, int limit, DateTime? afterTimestamp, Guid? afterId,
        CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var query = ctx.SensorGlucose.AsNoTracking()
            .Where(e => e.Timestamp >= from && e.Timestamp <= to && (e.IsDuplicate || e.IsSecondaryStream));
        if (afterTimestamp is { } cursorAt && afterId is { } cursorId)
            query = query.Where(e => e.Timestamp > cursorAt || (e.Timestamp == cursorAt && e.Id > cursorId));

        var rows = await query
            .OrderBy(e => e.Timestamp)
            .ThenBy(e => e.Id)
            .Take(limit)
            .ToListAsync(ct);
        return await WithPrimariesAsync(ctx, rows, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredSource>> GetDiscoveredSourcesAsync(DateTime since, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        // Project the aggregate into an anonymous type so it translates to SQL GROUP BY; the record
        // is constructed client-side (EF can't translate a positional-record constructor projection).
        var grouped = await ctx.SensorGlucose
            .AsNoTracking()
            .Where(e => e.PatientDeviceId == null && e.Timestamp >= since)
            .GroupBy(e => new { e.DataSource, e.Device })
            .Select(g => new
            {
                g.Key.DataSource,
                g.Key.Device,
                Count = g.Count(),
                LastSeen = g.Max(e => e.Timestamp),
            })
            .ToListAsync(ct);
        return grouped
            .Select(g => new DiscoveredSource(g.DataSource, g.Device, g.Count, g.LastSeen))
            .OrderByDescending(d => d.LastSeen)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SensorGlucose>> GetUnattributedAsync(DateTime? from, DateTime? to, int limit, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.GetUnattributedAsync<SensorGlucoseEntity>(from, to, limit, ct);
        return entities.Select(SensorGlucoseMapper.ToDomainModel).ToList();
    }

    /// <inheritdoc />
    /// <remarks>
    /// A reading's device is its stream, so the back-stamp requests the tenant's stream recompute in
    /// the same transaction (<see cref="GlucoseStreamFlags"/>).
    /// </remarks>
    public async Task<int> SetPatientDeviceIdsAsync(IReadOnlyDictionary<Guid, Guid> patientDeviceIdByRecordId, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.ExecuteInTransactionAsync(async token =>
        {
            var stamped = await ctx.SetPatientDeviceIdsAsync<SensorGlucoseEntity>(patientDeviceIdByRecordId, token);
            if (stamped > 0)
                // Stryker disable once Statement,Boolean : the request is a no-op off PostgreSQL, so no SQLite unit test can tell it apart; the PostgreSQL integration tests pin the job it names
                await GlucoseStreamFlags.RequestHistoryAsync(ctx, stamp: true, token);
            return stamped;
        }, ct: ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(Guid? PatientDeviceId, int Count)>> CountByPatientDeviceAsync(
        DateTime from, DateTime to, Guid? patientDeviceId = null, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var exclusions = await StatisticsExclusions.ReadAsync(ctx, ct);
        var query = ctx.SensorGlucose.AsNoTracking().ExcludeDuplicates().CountedInStatistics(exclusions)
            .Where(e => e.Timestamp >= from && e.Timestamp <= to);
        if (patientDeviceId is { } deviceId)
            query = query.Where(e => e.PatientDeviceId == deviceId);
        return (await query
                .GroupBy(e => e.PatientDeviceId)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToListAsync(ct))
            .Select(g => (g.Key, g.Count))
            .ToList();
    }

    /// <inheritdoc />
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: a reading a stream flip makes secondary is not delivered as deleted, so a
    /// follower that already holds it keeps it beside the reading that took its place, as it would
    /// with Nightscout. Only the reading a flip makes canonical is sent (<see cref="GlucoseStreamFlags"/>).
    /// </remarks>
    public async Task<IReadOnlyList<HistoryRecord<SensorGlucose>>> GetCanonicalModifiedSinceAsync(
        long cursorMills, int limit, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await HistoryPage.GetAsync(
            ctx,
            ctx.SensorGlucose.IncludingDeleted().AsNoTracking()
                .ExcludeDuplicatesKeepingDeleted()
                .CanonicalOrDeliveredAsDeleted(),
            e => e.SysUpdatedAt,
            e => e.Id,
            cursorMills,
            limit,
            Logger,
            nameof(SensorGlucose),
            ct);

        return await ServeForEntriesAsync(ctx, [.. entities
            .Select(e => (Reading: ToDomain(e), e.DeletedAt, e.Moved))
            .Select(r => new HistoryRecord<SensorGlucose>(r.Reading, r.DeletedAt is not null || !r.Reading.IsTrusted()) { Moved = r.DeletedAt is not null && r.Moved })], ct);
    }

    /// <inheritdoc />
    public async Task<int> RecomputeStreamsAsync(bool stampPromoted, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await GlucoseStreamFlags.RecomputeHistoryAsync(ctx, GlucoseStreamFlags.HistoryPageSize, stampPromoted, ct);
    }

    /// <summary>
    /// Deletes all sensor glucose records within the given time range.
    /// </summary>
    /// <param name="from">Inclusive start, or null for no lower bound.</param>
    /// <param name="to">Inclusive end, or null for no upper bound.</param>
    /// <param name="origin">Whether the delete is a live event; see <see cref="V4RepositoryBase{TModel,TEntity}.RaiseBroadcastAsync"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Number of records deleted.</returns>
    public async Task<int> DeleteByTimeRangeAsync(DateTime? from, DateTime? to, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var query = ctx.SensorGlucose.InWindow(from, to);

        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx, query, $"timestamp={from:O}..{to:O}", DuplicateDelete.PromoteSurvivor, origin, ct);
    }

    /// <inheritdoc />
    public async Task<int> DeleteByClientIdOrTimestampAsync(
        string clientId, DateTime timestamp, Guid? onlyId, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = ctx.SensorGlucose.MatchingEntry(clientId, timestamp, onlyId);
        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx, rows, $"client id or timestamp={timestamp:O}", DuplicateDelete.PromoteSurvivor, origin, ct);
    }

    /// <inheritdoc />
    public async Task<int> DeleteAtInstantsAsync(
        IReadOnlyCollection<DateTime> instants, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx, ctx.SensorGlucose.AtInstants(instants), $"timestamp={instants.Count} instants, {instants.Min():O}..{instants.Max():O}",
            DuplicateDelete.PromoteSurvivor, origin, ct);
    }
}
