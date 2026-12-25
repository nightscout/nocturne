using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for managing device event records in the database. A deduplication participant on
/// top of the sync-key upsert of <see cref="SyncUpsertRepositoryBase{TModel,TEntity}"/>, so it keeps only
/// the <c>GetAsync</c> overload that adds a patient device to the base read and the event-type query helpers.
/// </summary>
public class DeviceEventRepository : SyncUpsertRepositoryBase<DeviceEvent, DeviceEventEntity>, IDeviceEventRepository
{
    private readonly IDeviceEventReactor? _reactor;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeviceEventRepository"/> class.
    /// </summary>
    /// <param name="contextFactory">The tenant database context factory.</param>
    /// <param name="linker">Links committed inserts into their duplicate groups.</param>
    /// <param name="auditContext">The audit context for tracking mutations.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="changes">Optional; null tells no one of a write.</param>
    /// <param name="reactor">Optional domain reaction to live creates and deletes — the tracker trigger.
    /// Null when the repository is constructed without DI, in which case writes simply run no reaction.</param>
    public DeviceEventRepository(
        INocturneDbContextFactory contextFactory,
        IDuplicateLinker linker,
        IAuditContext auditContext,
        ILogger<DeviceEventRepository> logger,
        IRecordChangePublisher? changes = null,
        IDeviceEventReactor? reactor = null)
        : base(contextFactory, auditContext, logger, changes, linker: linker)
    {
        _reactor = reactor;
    }

    /// <remarks>The span of a suspension is found by the legacy id its event was stored under, so an event keeps that one.</remarks>
    protected override bool NewestDocumentCounts => false;

    /// <inheritdoc />
    /// <remarks>
    /// Device events are the one V4 type carrying a domain reaction: a site or sensor change advances
    /// the tracker instances configured to trigger on it. Failures are logged and swallowed — the event
    /// itself is already committed, and a tracker that misses a change is recoverable in a way that
    /// failing the ingest of the underlying record is not.
    /// </remarks>
    protected override async Task OnLiveCreatedAsync(IReadOnlyList<DeviceEvent> created, CancellationToken ct)
    {
        if (_reactor is null)
            return;

        try
        {
            await _reactor.OnCreatedAsync(created, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogError(ex, "Device event reaction failed for {Count} created event(s)", created.Count);
        }
    }

    /// <inheritdoc />
    /// <remarks>Failures are swallowed for the reason <see cref="OnLiveCreatedAsync"/> gives.</remarks>
    protected override async Task OnLiveDeletedAsync(IReadOnlyList<DeviceEvent> deleted, CancellationToken ct)
    {
        if (_reactor is null)
            return;

        try
        {
            await _reactor.OnDeletedAsync(deleted, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogError(ex, "Device event reaction failed for {Count} deleted event(s)", deleted.Count);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// A copy promoted in place of a deleted survivor is now the record of its change, so it is replayed
    /// to the trackers the deleted one advanced. Failures are swallowed for the reason
    /// <see cref="OnLiveCreatedAsync"/> gives.
    /// </remarks>
    protected override async Task OnLivePromotedAsync(IReadOnlyList<DeviceEvent> promoted, CancellationToken ct)
    {
        if (_reactor is null)
            return;

        try
        {
            await _reactor.OnReplayedAsync(promoted, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogError(ex, "Device event reaction failed for {Count} promoted event(s)", promoted.Count);
        }
    }

    /// <inheritdoc />
    protected override Task OnOutrankedAsync(IReadOnlyCollection<Guid> outranked, CancellationToken ct) =>
        TrackerRepicks.TellAsync(ContextFactory, _reactor, outranked, Logger, ct);

    /// <inheritdoc cref="PersonsDeletesOfAsync"/>
    protected override Task<IReadOnlyList<(IQueryable<DeviceEventEntity> Rows, DuplicateDelete Duplicates)>> UserDeletesOfAsync(
        NocturneDbContext ctx, IQueryable<DeviceEventEntity> rows, CancellationToken ct) =>
        PersonsDeletesOfAsync(ctx, rows, ct);

    /// <summary>
    /// The deletes that together are a person's delete of <paramref name="rows"/>, by what each does to the other
    /// copies of its changes. A change the precedence covers (<see cref="DeviceEventPrecedence.Covers"/>) that
    /// Nocturne also inferred still happened when a person deletes their entry of it, so when every other live copy
    /// is an inference (<see cref="DeviceEventPrecedence.IsInferred"/>) it is promoted in place of the entry.
    /// A copy another source recorded means the change is gone whoever recorded it, so every copy goes,
    /// as it does for every other kind. Deleting the inference itself deletes it alone. Each change is decided by
    /// its own duplicate group, whatever else the delete takes.
    /// </summary>
    /// <remarks>
    /// A batch that reclassifies its treatments deletes as many changes as it holds, so the groups are read
    /// planned for them (<see cref="ArrayFilterPlans"/>). Inside the delete's open transaction that plans the rest
    /// of it too, the delete of the same rows first.
    /// </remarks>
    internal static async Task<IReadOnlyList<(IQueryable<DeviceEventEntity> Rows, DuplicateDelete Duplicates)>> PersonsDeletesOfAsync(
        NocturneDbContext ctx, IQueryable<DeviceEventEntity> rows, CancellationToken ct)
    {
        var deleted = await rows.Select(e => new { e.Id, e.EventType, e.IsInferred, e.DataSource }).ToListAsync(ct);
        var covered = deleted.Where(e => DeviceEventPrecedence.Covers(DeviceEventMapper.EventTypeOf(e.EventType))).ToList();
        if (covered.Count == 0)
            return [(rows, DuplicateDelete.EveryCopy)];

        var recorded = covered.Where(e => !DeviceEventPrecedence.IsInferred(e.IsInferred, e.DataSource)).Select(e => e.Id).ToHashSet();
        var deletedIds = deleted.Select(e => e.Id).ToHashSet();
        Guid[] ids = [.. covered.Select(e => e.Id)];
        var alone = recorded.Count == 0
            ? [.. ids]
            : await ctx.ReadPlannedForAsync(ids.Length, async token =>
            {
                var groups = (await DuplicateGroupPrimaries.GroupLinksAsync(ctx, RecordType.DeviceEvent, ids, token))
                    .GroupBy(l => l.CanonicalId, l => l.RecordId)
                    .Select(g => g.ToHashSet())
                    .ToList();
                Guid[] mates = [.. groups.SelectMany(g => g).Where(id => !deletedIds.Contains(id)).Distinct()];
                var stillToPlan = ids.Length >= ArrayFilterPlans.HashedArrayLength ? 0 : mates.Length;
                var recordedMates = (await ctx.ReadPlannedForAsync(stillToPlan, inner => DuplicateGroupPrimaries.GroupCopies(ctx.DeviceEvents)
                        .Where(e => mates.Contains(e.Id))
                        .Select(e => new { e.Id, e.IsInferred, e.DataSource })
                        .ToListAsync(inner), token))
                    .Where(e => !DeviceEventPrecedence.IsInferred(e.IsInferred, e.DataSource))
                    .Select(e => e.Id)
                    .ToHashSet();
                var gone = groups
                    .Where(g => g.Overlaps(recorded) && g.Overlaps(recordedMates))
                    .SelectMany(g => g)
                    .ToHashSet();
                return ids.Where(id => !gone.Contains(id)).ToHashSet();
            }, ct);

        if (alone.Count == 0)
            return [(rows, DuplicateDelete.EveryCopy)];
        if (alone.Count == deleted.Count)
            return [(rows, DuplicateDelete.PromoteSurvivor)];

        Guid[] promoting = [.. alone];
        return
        [
            (rows.Where(e => promoting.Contains(e.Id)), DuplicateDelete.PromoteSurvivor),
            (rows.Where(e => !promoting.Contains(e.Id)), DuplicateDelete.EveryCopy),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> WithCopiesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        Guid[] own = [.. ids];
        return [.. own, .. await DuplicateGroupPrimaries.GroupMatesAsync(ctx, RecordType.DeviceEvent, own, ct)];
    }

    /// <inheritdoc />
    public Task ReactToDeleteAsync(
        IReadOnlyCollection<Guid> deleted, IReadOnlyCollection<Guid> promoted, CancellationToken ct = default) =>
        ReactToLiveDeleteAsync(deleted, promoted, ct);

    /// <inheritdoc />
    /// <remarks>The inferred sensor starts that detection turned off hides are still inference's to withdraw.</remarks>
    protected override IQueryable<DeviceEventEntity> Withdrawable(IQueryable<DeviceEventEntity> rows) =>
        DuplicateGroupPrimaries.GroupCopies(rows);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeviceEvent>> GetAllCopiesAsync(
        DateTime from, DateTime to, IReadOnlyCollection<DeviceEventType> eventTypes, CancellationToken ct = default)
    {
        var typeNames = eventTypes.Select(t => t.ToString()).ToList();
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.DeviceEvents.AsNoTracking()
            .Where(e => e.Timestamp >= from && e.Timestamp < to && typeNames.Contains(e.EventType))
            .OrderBy(e => e.Timestamp)
            .ToListAsync(ct);
        return entities.Select(DeviceEventMapper.ToDomainModel).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeviceEvent>> GetInferredSessionStartsAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.DeviceEvents.IgnoreQueryFilters([NocturneDbContext.InferredSensorSessionFilterKey])
            .AsNoTracking()
            .Where(e => e.DataSource == DataSources.SensorSessionInference
                && e.EventType == nameof(DeviceEventType.SensorStart) && e.Timestamp >= from && e.Timestamp < to)
            .OrderBy(e => e.Timestamp)
            .ToListAsync(ct);
        return entities.Select(DeviceEventMapper.ToDomainModel).ToList();
    }

    /// <inheritdoc />
    public async Task<int> SetInferredSessionStartsHiddenAsync(bool hidden, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.SetInferredSensorSessionsHiddenAsync(hidden, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredArrival>> GetKeyedArrivalsAsync(
        DateTime from, DateTime? storedAfter, IReadOnlyCollection<DeviceEventType> eventTypes, int count,
        CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await StoredArrivals.ReadAsync(
            Keyed(ctx, eventTypes).Where(e => e.Timestamp >= from),
            e => new StoredArrival(e.Id, e.SysCreatedAt, e.Timestamp, e.LegacyId),
            storedAfter, count, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeviceEvent>> GetKeyedTimelineAsync(
        DateTime from, DateTime through, IReadOnlyCollection<DeviceEventType> eventTypes, DateTime? storedBy = null,
        CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var events = Keyed(ctx, eventTypes);
        if (storedBy is { } by)
            events = events.Where(e => e.SysCreatedAt <= by);
        var timeline = events
            .Where(e => e.Timestamp >= from && e.Timestamp <= through)
            .Concat(events
                .Where(e => e.Timestamp == events.Where(p => p.Timestamp > through).Min(p => (DateTime?)p.Timestamp)));
        var entities = await ctx.WriteWithHistoryClampLiftedAsync(token => timeline.ToListAsync(token), ct);
        return [.. entities.Select(DeviceEventMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    /// <remarks>
    /// On PostgreSQL each time reads forward from it through <c>ix_device_events_tenant_event_type_timestamp</c> to
    /// the first such event, one lateral probe per time in one plan, however many times are asked. The ids left out
    /// can be as many as a backfill's events, so the probe is planned for its arrays (<see cref="ArrayFilterPlans"/>).
    /// Elsewhere it reads every candidate and picks them out.
    /// </remarks>
    public async Task<IReadOnlyList<DeviceEvent>> GetFirstKeyedAfterAsync(
        DeviceEventType eventType, IReadOnlyCollection<DateTime> after, IReadOnlyCollection<Guid> except,
        DateTime? storedBy = null, CancellationToken ct = default)
    {
        if (after.Count == 0)
            return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var times = after.Distinct().ToArray();
        var excluded = except.Distinct().ToArray();
        if (!ctx.Database.IsNpgsql())
        {
            var events = Keyed(ctx, [eventType]).Where(e => !excluded.Contains(e.Id));
            if (storedBy is { } by)
                events = events.Where(e => e.SysCreatedAt <= by);
            var candidates = (await events.ToListAsync(ct)).OrderBy(e => e.Timestamp).ThenBy(e => e.Id).ToList();
            return [.. times.Select(at => candidates.FirstOrDefault(e => e.Timestamp > at)).OfType<DeviceEventEntity>()
                .DistinctBy(e => e.Id).Select(DeviceEventMapper.ToDomainModel)];
        }

        var tenant = ctx.TenantId;
        var type = eventType.ToString();
        var entities = await ctx.WriteWithHistoryClampLiftedAsync(lifted => ctx.ExecuteInTransactionAsync(async token =>
        {
            await ctx.PlanForEachArrayAsync(Math.Max(times.Length, excluded.Length), token);
            return await ctx.DeviceEvents.FromSql(LiveRows.Apply(tenant, $"""
                SELECT * FROM device_events WHERE id = ANY(ARRAY(
                    SELECT f.id FROM unnest({times}::timestamptz[]) a(at)
                    CROSS JOIN LATERAL (
                        SELECT e.id FROM device_events e
                        WHERE LIVE_ROWS(e) AND e.event_type = {type} AND e."timestamp" > a.at
                          AND e.legacy_id <> '' AND e.data_source IS DISTINCT FROM {PumpSuspensionEvents.MirroredSource}
                          AND NOT (e.id = ANY({excluded}))
                          AND ({storedBy}::timestamptz IS NULL OR e.sys_created_at <= {storedBy}::timestamptz)
                        ORDER BY e."timestamp", e.id
                        LIMIT 1) f))
                """,
                // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                "e")).AsNoTracking().ToListAsync(token);
        }, ct: lifted), ct);
        return [.. entities.Select(DeviceEventMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeviceEvent>> GetByLegacyIdsPastClampAsync(
        IEnumerable<string> legacyIds, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.WriteWithHistoryClampLiftedAsync(token => LoadByLegacyIdsAsync(ctx, legacyIds, token), ct);
    }

    /// <summary><see cref="PumpSuspensionEvents.Reads"/> in SQL, but for the type of the event.</summary>
    public static readonly Expression<Func<DeviceEventEntity, bool>> ReadByTheSuspensionFold =
        e => e.LegacyId != null && e.LegacyId != "" && e.DataSource != PumpSuspensionEvents.MirroredSource;

    /// <summary>The live events of <paramref name="eventTypes"/> the suspension fold may read, hidden copies included.</summary>
    private static IQueryable<DeviceEventEntity> Keyed(NocturneDbContext ctx, IReadOnlyCollection<DeviceEventType> eventTypes)
    {
        var typeNames = eventTypes.Select(t => t.ToString()).ToList();
        return ctx.DeviceEvents.AsNoTracking().Where(e => typeNames.Contains(e.EventType)).Where(ReadByTheSuspensionFold);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeviceEvent>> GetOfTypesAsync(
        DateTime from, DateTime to, IReadOnlyCollection<DeviceEventType> eventTypes, int limit, CancellationToken ct = default)
    {
        var types = eventTypes.Select(t => t.ToString()).ToList();
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.DeviceEvents.AsNoTracking()
            .Where(e => types.Contains(e.EventType) && e.Timestamp >= from && e.Timestamp < to)
            .ExcludeDuplicates()
            .InObservationOrder(descending: false)
            .Take(limit)
            .ToListAsync(ct);
        return [.. entities.Select(DeviceEventMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeviceEvent>> GetUserDeletedAsync(
        DateTime from, DateTime to, IReadOnlyCollection<DeviceEventType> eventTypes, CancellationToken ct = default)
    {
        var typeNames = eventTypes.Select(t => t.ToString()).ToList();
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.UserTombstones<DeviceEventEntity>()
            .Where(e => e.Timestamp >= from && e.Timestamp < to && typeNames.Contains(e.EventType))
            .OrderBy(e => e.Timestamp)
            .ToListAsync(ct);
        return entities.Select(DeviceEventMapper.ToDomainModel).ToList();
    }

    /// <inheritdoc />
    protected override DeviceEventEntity ToEntity(DeviceEvent model) => DeviceEventMapper.ToEntity(model);

    /// <inheritdoc cref="DecomposedTreatmentTables.IsStoredRecord"/>
    protected override bool UpdatesStored(DeviceEventEntity stored, DeviceEvent record) =>
        DecomposedTreatmentTables.IsStoredRecord(stored, () => ToEntity(record));

    /// <inheritdoc />
    protected override DeviceEvent ToDomain(DeviceEventEntity entity) => DeviceEventMapper.ToDomainModel(entity);

    /// <inheritdoc />
    protected override void ApplyUpdate(DeviceEventEntity target, DeviceEvent source) => DeviceEventMapper.UpdateEntity(target, source);

    /// <summary>
    /// Gets device event records based on filter criteria.
    /// Hides the non-primary copies of duplicate groups.
    /// </summary>
    /// <param name="from">Optional start timestamp filter.</param>
    /// <param name="to">Optional end timestamp filter.</param>
    /// <param name="device">Optional device filter.</param>
    /// <param name="source">Optional data source filter.</param>
    /// <param name="limit">The maximum number of records to return.</param>
    /// <param name="offset">The number of records to skip.</param>
    /// <param name="descending">Whether to sort by timestamp in descending order.</param>
    /// <param name="patientDeviceId">Optional filter restricting results to events linked to a single registered patient device.</param>
    /// <param name="eventTypes">Optional filter restricting results to events of any of these types.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A collection of device events.</returns>
    public async Task<IEnumerable<DeviceEvent>> GetAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        int limit = 100,
        int offset = 0,
        bool descending = true,
        Guid? patientDeviceId = null,
        IReadOnlyCollection<DeviceEventType>? eventTypes = null,
        CancellationToken ct = default
    )
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await PagedRead(
            ctx.DeviceEvents.AsNoTracking(), from, to, device, source, limit, offset, descending,
            query => WithAttribution(query, patientDeviceId, eventTypes))
            .ToListAsync(ct);
        return entities.Select(DeviceEventMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public async Task<int> CountAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        Guid? patientDeviceId,
        IReadOnlyCollection<DeviceEventType>? eventTypes,
        CancellationToken ct = default
    )
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await Matching(
            ctx.DeviceEvents.AsNoTracking(), from, to, device, source,
            query => WithAttribution(query, patientDeviceId, eventTypes))
            .CountAsync(ct);
    }

    private static IQueryable<DeviceEventEntity> WithAttribution(
        IQueryable<DeviceEventEntity> query, Guid? patientDeviceId, IReadOnlyCollection<DeviceEventType>? eventTypes)
    {
        if (patientDeviceId.HasValue)
            query = query.Where(e => e.PatientDeviceId == patientDeviceId.Value);
        if (eventTypes is { Count: > 0 })
        {
            var names = eventTypes.Select(t => t.ToString()).ToList();
            query = query.Where(e => names.Contains(e.EventType));
        }
        return query;
    }

    /// <summary>
    /// Gets the latest device event of a specific type.
    /// </summary>
    /// <param name="eventType">The type of device event.</param>
    /// <param name="asOf">Optional upper bound on event timestamp; <c>null</c> means latest.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The latest device event, or null if none found.</returns>
    public Task<DeviceEvent?> GetLatestByEventTypeAsync(DeviceEventType eventType, DateTime? asOf, CancellationToken ct = default) =>
        GetLatestOfAnyTypeAsync([eventType], asOf, ct);

    /// <inheritdoc />
    public Task<DeviceEvent?> GetLatestOfAnyTypeAsync(
        IReadOnlyCollection<DeviceEventType> eventTypes, DateTime? asOf, CancellationToken ct = default) =>
        GetLatestByEventTypesAsync([.. eventTypes], patientDeviceId: null, asOf, ct);

    /// <summary>
    /// Gets the latest device event from a set of event types.
    /// </summary>
    /// <param name="eventTypes">The types of device events to search for.</param>
    /// <param name="patientDeviceId">Optional filter restricting the search to a single registered patient device.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The latest device event, or null if none found.</returns>
    public Task<DeviceEvent?> GetLatestByEventTypesAsync(
        DeviceEventType[] eventTypes,
        Guid? patientDeviceId = null,
        CancellationToken ct = default) =>
        GetLatestByEventTypesAsync(eventTypes, patientDeviceId, asOf: null, ct);

    /// <inheritdoc />
    /// <remarks>
    /// Reads the newest survivor of the matching events (<see cref="DuplicateGroupPrimaries.ReadNewestSurvivorAsync"/>), so
    /// a change whose survivor is of another kind, an inferred reservoir change a person recorded as an
    /// insulin change say, is still found. The bound applies to the survivor as well as to the copies it
    /// was found by, since a survivor may be dated after the copy that matched.
    /// </remarks>
    public async Task<DeviceEvent?> GetLatestByEventTypesAsync(
        DeviceEventType[] eventTypes,
        Guid? patientDeviceId,
        DateTime? asOf,
        CancellationToken ct = default) =>
        asOf is not { } at
            ? await ReadLatestByEventTypesAsync(eventTypes, patientDeviceId, null, ct)
            : await HistoryReadWindow.BetweenChangesAsync(
                this, ("latest", string.Join(',', eventTypes), patientDeviceId), [at],
                async (from, to) =>
                {
                    await using var ctx = await ContextFactory.CreateAsync(ct);
                    return await ctx.DeviceEvents.AsNoTracking().InWindow(from, to).Select(e => e.Timestamp).ToListAsync(ct);
                },
                () => ReadLatestByEventTypesAsync(eventTypes, patientDeviceId, at, ct));

    private async Task<DeviceEvent?> ReadLatestByEventTypesAsync(
        DeviceEventType[] eventTypes, Guid? patientDeviceId, DateTime? asOf, CancellationToken ct)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        await ctx.HoldConnectionOpenAsync(ct);
        var eventTypeStrings = eventTypes.Select(t => t.ToString()).ToList();
        var query = ctx.DeviceEvents.Where(e => eventTypeStrings.Contains(e.EventType));

        if (patientDeviceId.HasValue)
            query = query.Where(e => e.PatientDeviceId == patientDeviceId.Value);
        if (asOf is { } cutoff)
            query = query.Where(e => e.Timestamp <= cutoff);

        var entity = await DuplicateGroupPrimaries.ReadNewestSurvivorAsync(
            ctx, RecordType.DeviceEvent, query,
            survivors => asOf is { } survivorCutoff ? survivors.Where(e => e.Timestamp <= survivorCutoff) : survivors,
            ct);

        return entity is null ? null : DeviceEventMapper.ToDomainModel(entity);
    }

    /// <inheritdoc />
    public async Task<int> CountByEventTypesSinceAsync(
        DeviceEventType[] eventTypes,
        DateTime since,
        CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        await ctx.HoldConnectionOpenAsync(ct);
        var eventTypeStrings = eventTypes.Select(t => t.ToString()).ToList();
        return await DuplicateGroupPrimaries.ReadSurvivorsAsync(
            ctx, RecordType.DeviceEvent,
            ctx.DeviceEvents.Where(e => eventTypeStrings.Contains(e.EventType) && e.Timestamp >= since),
            (survivors, token) => survivors.Where(e => e.Timestamp >= since).AsNoTracking().CountAsync(token),
            ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeviceEvent>> GetUnattributedAsync(
        DateTime? from,
        DateTime? to,
        IReadOnlyCollection<DeviceEventType> eventTypes,
        int limit,
        CancellationToken ct = default)
    {
        if (eventTypes.Count == 0) return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var eventTypeStrings = eventTypes.Select(t => t.ToString()).ToList();
        var entities = await ctx.GetUnattributedAsync<DeviceEventEntity>(
            from, to, limit, ct, filter: e => eventTypeStrings.Contains(e.EventType));
        return entities.Select(DeviceEventMapper.ToDomainModel).ToList();
    }

    /// <inheritdoc />
    public async Task<int> SetPatientDeviceIdsAsync(IReadOnlyDictionary<Guid, Guid> patientDeviceIdByRecordId, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.SetPatientDeviceIdsAsync<DeviceEventEntity>(patientDeviceIdByRecordId, ct);
    }
}
