using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for managing pump snapshot records (point-in-time pump state) in the database. Takes the
/// sync-key upsert and keyed delete of <see cref="SyncUpsertRepositoryBase{TModel,TEntity}"/>, so it
/// keeps only the pump-specific queries.
/// </summary>
public class PumpSnapshotRepository : SyncUpsertRepositoryBase<PumpSnapshot, PumpSnapshotEntity>, IPumpSnapshotRepository
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PumpSnapshotRepository"/> class.
    /// </summary>
    /// <param name="contextFactory">The tenant database context factory.</param>
    /// <param name="auditContext">The audit context for tracking mutations (used by the base soft-delete path).</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="changes">Optional; null tells no one of a write.</param>
    // logger is unused but retained for DI + direct test construction.
    public PumpSnapshotRepository(
        INocturneDbContextFactory contextFactory,
        IAuditContext auditContext,
        ILogger<PumpSnapshotRepository> logger,
        IRecordChangePublisher? changes = null)
        : base(contextFactory, auditContext, logger, changes)
    {
    }

    /// <inheritdoc />
    protected override PumpSnapshotEntity ToEntity(PumpSnapshot model) => PumpSnapshotMapper.ToEntity(model);

    /// <inheritdoc />
    protected override PumpSnapshot ToDomain(PumpSnapshotEntity entity) => PumpSnapshotMapper.ToDomainModel(entity);

    /// <inheritdoc />
    protected override void ApplyUpdate(PumpSnapshotEntity target, PumpSnapshot source) =>
        PumpSnapshotMapper.UpdateEntity(target, source);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PumpIobPoint>> GetIobPointsAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.PumpSnapshots.AsNoTracking()
            .Where(e => e.Timestamp >= from && e.Timestamp <= to)
            .OrderBy(e => e.Timestamp)
            .Select(e => new PumpIobPoint(e.Timestamp, e.Iob, e.BolusIob, e.Device, e.CorrelationId))
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PumpSnapshot>> GetTimelineAsync(
        DateTime from, DateTime through, DateTime? storedBy = null, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var snapshots = ctx.PumpSnapshots.AsNoTracking();
        if (storedBy is { } by)
            snapshots = snapshots.Where(e => e.SysCreatedAt <= by);
        var timeline = snapshots
            .Where(e => e.Timestamp == snapshots.Where(p => p.Timestamp < from).Max(p => (DateTime?)p.Timestamp))
            .Concat(snapshots.Where(e => e.Timestamp >= from && e.Timestamp <= through))
            .Concat(snapshots
                .Where(e => e.Timestamp == snapshots.Where(p => p.Timestamp > through).Min(p => (DateTime?)p.Timestamp)));
        var entities = await ctx.WriteWithHistoryClampLiftedAsync(token => timeline.ToListAsync(token), ct);
        return [.. entities.Select(PumpSnapshotMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    /// <remarks>
    /// On PostgreSQL each time reads forward from it through <c>ix_pump_snapshots_tenant_timestamp_id</c> to the
    /// first snapshot that says the pump is not suspended, one lateral probe per time in one plan, however many times are asked.
    /// The ids left out can be as many as a backfill's snapshots, so the probe is planned for its arrays
    /// (<see cref="ArrayFilterPlans"/>). Elsewhere it reads every candidate and picks them out.
    /// </remarks>
    public async Task<IReadOnlyList<PumpSnapshot>> GetFirstDeliveringAfterAsync(
        IReadOnlyCollection<DateTime> after, IReadOnlyCollection<Guid> except, DateTime? storedBy = null,
        CancellationToken ct = default)
    {
        if (after.Count == 0)
            return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var times = after.Distinct().ToArray();
        var excluded = except.Distinct().ToArray();
        if (!ctx.Database.IsNpgsql())
        {
            var delivering = ctx.PumpSnapshots.AsNoTracking().Where(SaysDelivering).Where(e => !excluded.Contains(e.Id));
            if (storedBy is { } by)
                delivering = delivering.Where(e => e.SysCreatedAt <= by);
            var candidates = (await delivering.ToListAsync(ct)).OrderBy(e => e.Timestamp).ThenBy(e => e.Id).ToList();
            return [.. times.Select(at => candidates.FirstOrDefault(e => e.Timestamp > at)).OfType<PumpSnapshotEntity>()
                .DistinctBy(e => e.Id).Select(PumpSnapshotMapper.ToDomainModel)];
        }

        var tenant = ctx.TenantId;
        var entities = await ctx.WriteWithHistoryClampLiftedAsync(lifted => ctx.ExecuteInTransactionAsync(async token =>
        {
            await ctx.PlanForEachArrayAsync(Math.Max(times.Length, excluded.Length), token);
            return await ctx.PumpSnapshots.FromSql(LiveRows.Apply(tenant, $"""
                SELECT * FROM pump_snapshots WHERE id = ANY(ARRAY(
                    SELECT f.id FROM unnest({times}::timestamptz[]) a(at)
                    CROSS JOIN LATERAL (
                        SELECT p.id FROM pump_snapshots p
                        WHERE LIVE_ROWS(p) AND p."timestamp" > a.at
                          AND (p.suspended = false OR (p.suspended IS NULL AND p.pump_status = ANY({Delivering})))
                          AND NOT (p.id = ANY({excluded}))
                          AND ({storedBy}::timestamptz IS NULL OR p.sys_created_at <= {storedBy}::timestamptz)
                        ORDER BY p."timestamp", p.id
                        LIMIT 1) f))
                """,
                // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                "p")).AsNoTracking().ToListAsync(token);
        }, ct: lifted), ct);
        return [.. entities.Select(PumpSnapshotMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PumpSnapshot>> GetNearestReportingAsync(
        DateTime? before, DateTime? after, DateTime? storedBy = null, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var reporting = StoredBy(ctx, storedBy).Where(Says);
        var entities = await ctx.WriteWithHistoryClampLiftedAsync(async token =>
        {
            var nearest = new List<PumpSnapshotEntity>();
            if (before is { } until)
            {
                nearest.AddRange(await reporting
                    .Where(e => e.Timestamp == reporting.Where(p => p.Timestamp < until).Max(p => (DateTime?)p.Timestamp))
                    .ToListAsync(token));
            }

            if (after is { } since)
            {
                nearest.AddRange(await reporting
                    .Where(e => e.Timestamp == reporting.Where(p => p.Timestamp > since).Min(p => (DateTime?)p.Timestamp))
                    .ToListAsync(token));
            }

            return nearest;
        }, ct);

        return [.. entities.Select(PumpSnapshotMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    public async Task<PumpSnapshot?> GetFirstOfSilenceAsync(
        DateTime reportedAt, DateTime expiresAt, DateTime? storedBy = null, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var snapshots = StoredBy(ctx, storedBy);
        var first = await ctx.WriteWithHistoryClampLiftedAsync(async token =>
        {
            var expired = await snapshots
                .Where(e => e.Timestamp > expiresAt && e.SysCreatedAt > expiresAt)
                .MinAsync(e => (DateTime?)e.Timestamp, token);
            if (expired is not { } through
                || await snapshots.Where(e => e.Timestamp > reportedAt && e.Timestamp < through).AnyAsync(Says, token))
                return null;

            return await snapshots.Where(e => e.Timestamp > reportedAt)
                .OrderBy(e => e.Timestamp).ThenBy(e => e.Id).FirstOrDefaultAsync(token);
        }, ct);
        return first is null ? null : PumpSnapshotMapper.ToDomainModel(first);
    }

    /// <inheritdoc />
    public async Task<DateTime?> GetFirstAapsModeAsync(CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await FirstAsync(
            ctx.PumpSnapshots.AsNoTracking(), TimedKey.Start,
            e => Suspended.Contains(e.PumpStatus) || Delivering.Contains(e.PumpStatus), ct);
    }

    /// <summary>The date of the first of <paramref name="rows"/> after <paramref name="start"/> that <paramref name="found"/> holds for.</summary>
    private static async Task<DateTime?> FirstAsync(
        IQueryable<PumpSnapshotEntity> rows, TimedKey start, Expression<Func<PumpSnapshotEntity, bool>> found, CancellationToken ct)
    {
        await foreach (var key in RowsReadPaging.SearchAsync(
            start, rows.After, StatesPage, e => new TimedKey(e.Timestamp, e.Id), found, ct))
            return key.At;
        return null;
    }

    /// <summary>The date of the last of <paramref name="rows"/> dated before <paramref name="end"/> that <paramref name="found"/> holds for.</summary>
    private static async Task<DateTime?> LastAsync(
        IQueryable<PumpSnapshotEntity> rows, DateTime end, Expression<Func<PumpSnapshotEntity, bool>> found, CancellationToken ct)
    {
        await foreach (var key in RowsReadPaging.SearchAsync(
            new TimedKey(end, Guid.Empty), Before, StatesPage, e => new TimedKey(e.Timestamp, e.Id), found, ct))
            return key.At;
        return null;

        IOrderedQueryable<PumpSnapshotEntity> Before(TimedKey position)
        {
            var (at, id) = position;
            return rows.Where(e => e.Timestamp <= at && (e.Timestamp < at || e.Id < id))
                .OrderByDescending(e => e.Timestamp).ThenByDescending(e => e.Id);
        }
    }

    /// <inheritdoc />
    public async Task<PumpSnapshot?> GetFirstSuspendedAsync(DateTime from, DateTime? before, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var suspended = ctx.PumpSnapshots.AsNoTracking().Where(SaysSuspended).Where(e => e.Timestamp >= from);
        if (before is { } until)
            suspended = suspended.Where(e => e.Timestamp < until);
        var first = await ctx.WriteWithHistoryClampLiftedAsync(
            token => suspended.OrderBy(e => e.Timestamp).ThenBy(e => e.Id).FirstOrDefaultAsync(token), ct);
        return first is null ? null : PumpSnapshotMapper.ToDomainModel(first);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(DateTime At, Guid Id)>> GetSuspendedRunAsync(
        DateTime through, DateTime? storedBy = null, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var snapshots = StoredBy(ctx, storedBy);
        return await ctx.WriteWithHistoryClampLiftedAsync(async token =>
        {
            var delivered = await snapshots.Where(SaysDelivering).Where(e => e.Timestamp < through)
                .MaxAsync(e => (DateTime?)e.Timestamp, token);
            var run = snapshots.Where(SaysSuspended).Where(e => e.Timestamp <= through);
            if (delivered is { } after)
                run = run.Where(e => e.Timestamp > after);
            var dated = await run.Select(e => new { e.Timestamp, e.Id }).ToListAsync(token);
            return (IReadOnlyList<(DateTime At, Guid Id)>)[.. dated.Select(e => (e.Timestamp, e.Id))];
        }, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PumpSnapshot>> GetByIdsPastClampAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.WriteWithHistoryClampLiftedAsync(token => LoadAsync(ctx, ids, token), ct);
    }

    private static readonly string[] Suspended = PumpSnapshotSuspension.SuspendedTexts;
    private static readonly string[] Delivering = PumpSnapshotSuspension.DeliveringTexts;

    /// <summary><see cref="PumpSnapshotSuspension.SaysSuspended(PumpSnapshot)"/> is true, as a query.</summary>
    private static readonly Expression<Func<PumpSnapshotEntity, bool>> SaysSuspended =
        e => e.Suspended == true || (e.Suspended == null && Suspended.Contains(e.PumpStatus));

    private static readonly Expression<Func<PumpSnapshotEntity, bool>> SaysDelivering =
        e => e.Suspended == false || (e.Suspended == null && Delivering.Contains(e.PumpStatus));

    private static readonly Expression<Func<PumpSnapshotEntity, bool>> Says =
        e => e.Suspended != null || Suspended.Contains(e.PumpStatus) || Delivering.Contains(e.PumpStatus);

    private static IQueryable<PumpSnapshotEntity> StoredBy(NocturneDbContext ctx, DateTime? storedBy)
    {
        var snapshots = ctx.PumpSnapshots.AsNoTracking();
        return storedBy is { } by ? snapshots.Where(e => e.SysCreatedAt <= by) : snapshots;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PumpSnapshot>> GetPageAfterAsync(
        (DateTime At, Guid Id) after, DateTime through, int count, DateTime? storedBy = null, CancellationToken ct = default)
    {
        var (at, id) = after;
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var snapshots = ctx.PumpSnapshots.AsNoTracking()
            .Where(e => e.Timestamp >= at && e.Timestamp <= through && (e.Timestamp > at || e.Id > id));
        if (storedBy is { } by)
            snapshots = snapshots.Where(e => e.SysCreatedAt <= by);
        var page = snapshots.OrderBy(e => e.Timestamp).ThenBy(e => e.Id).Take(count);
        var entities = await ctx.WriteWithHistoryClampLiftedAsync(token => page.ToListAsync(token), ct);
        return [.. entities.Select(PumpSnapshotMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PumpSnapshot>> GetReportsAsync(
        DateTime from, DateTime through, DateTime? storedBy = null, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var reports = StoredBy(ctx, storedBy).Where(e => e.Timestamp >= from && e.Timestamp <= through)
            .OrderBy(e => e.Timestamp).ThenBy(e => e.Id)
            .Select(e => new PumpSnapshot
            {
                Id = e.Id,
                Timestamp = e.Timestamp,
                CreatedAt = e.SysCreatedAt,
                Clock = e.Clock,
                Suspended = e.Suspended,
                PumpStatus = e.PumpStatus,
            });
        return await ctx.WriteWithHistoryClampLiftedAsync(token => reports.ToListAsync(token), ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredArrival>> GetArrivalsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await StoredArrivals.ReadAsync(
            ctx.PumpSnapshots.AsNoTracking(), wanted: null,
            e => new StoredArrival(e.Id, e.SysCreatedAt, e.Timestamp, e.LegacyId)
            {
                Delivering = e.Suspended == false || (e.Suspended == null && Delivering.Contains(e.PumpStatus)),
            },
            from, storedAfter, count, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// One pass over the snapshots in date order, a page a statement: a lookup for each of the newest before it that says
    /// whether the pump is suspended would read back to the start of an account whose app never says, and one snapshot
    /// stored late can be dated at the start of the history.
    /// </remarks>
    public async Task<IReadOnlySet<Guid>> GetStateChangesAsync(
        DateTime from, DateTime? storedAfter, DateTime storedThrough, TimeSpan expiry, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var all = ctx.PumpSnapshots.AsNoTracking();
        var after = storedAfter ?? TimedKey.Start.At;
        Expression<Func<PumpSnapshotEntity, bool>> stored = e =>
            e.Timestamp >= from && e.SysCreatedAt <= storedThrough && e.SysCreatedAt > after;
        if (await FirstAsync(all, new TimedKey(from, Guid.Empty), stored, ct) is not { } first)
            return new HashSet<Guid>();
        var last = (await LastAsync(all, DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc), stored, ct))!.Value;

        var earlier = all.Where(e => e.Timestamp < first);
        var before = await States(earlier.Where(e => e.Timestamp == earlier.Max(p => (DateTime?)p.Timestamp))).ToListAsync(ct);
        var saidAt = await LastAsync(all, first, Says, ct);
        var reported = await States(earlier.Where(Says).Where(e => e.Timestamp == saidAt)).ToListAsync(ct);
        var expired = false;
        if (reported.Any(p => p.SaysSuspended == true))
        {
            var expiresAt = reported[0].At + expiry;
            expired = await FirstAsync(
                earlier, new TimedKey(expiresAt, Guid.Empty), e => e.Timestamp > expiresAt && e.SysCreatedAt > expiresAt, ct) is not null;
        }

        var changes = new HashSet<Guid>();
        var newestStored = new PriorityQueue<Guid, long>();
        var dated = new List<SnapshotState>();
        var (at, id) = (first, Guid.Empty);
        while (true)
        {
            var page = await States(all
                    .Where(e => e.Timestamp >= at && e.Timestamp <= last && (e.Timestamp > at || e.Id > id))
                    .OrderBy(e => e.Timestamp).ThenBy(e => e.Id).Take(StatesPage))
                .ToListAsync(ct);
            foreach (var state in page)
            {
                if (dated.Count > 0 && dated[0].At != state.At)
                    Pass();
                dated.Add(state);
            }

            if (page.Count < StatesPage)
                break;
            (at, id) = (page[^1].At, page[^1].Id);
        }

        Pass();
        if (newestStored.Count > 0)
        {
            await foreach (var later in RowsReadPaging.SearchAsync(
                new ArrivalKey(last, Guid.Empty, default), key => all.After(new TimedKey(key.At, key.Id)), StatesPage,
                e => new ArrivalKey(e.Timestamp, e.Id, e.SysCreatedAt), e => e.Timestamp > last, ct))
            {
                TakeStoredAfter(later.ArrivedAt);
                if (newestStored.Count == 0)
                    break;
            }
        }

        return changes;

        void Pass()
        {
            if (dated.Count > 0)
                TakeStoredAfter(dated.Min(e => e.StoredAt));
            foreach (var e in dated.Where(e => e.StoredAt <= storedThrough && !(e.StoredAt <= storedAfter)))
            {
                if (MayChange(e))
                    changes.Add(e.Id);
                else if (e.SaysSuspended == true)
                    newestStored.Enqueue(e.Id, -e.StoredAt.Ticks);
            }

            expired |= dated.Any(Expires);
            before = dated;
            if (dated.Where(e => e.SaysSuspended is not null).ToList() is { Count: > 0 } saying)
                (reported, expired) = (saying, false);
            dated = [];
        }

        // Of the suspended snapshots passed, those stored after one dated later arrived late.
        void TakeStoredAfter(DateTime later)
        {
            while (newestStored.TryPeek(out var id, out var stored) && -stored > later.Ticks)
            {
                changes.Add(id);
                newestStored.Dequeue();
            }
        }

        bool MayChange(SnapshotState e) =>
            before.Count == 0
            || before.Any(p => p.StoredAt > e.StoredAt || (e.Mode is not null && ChangesMode(e, p)))
            || reported.Any(p => p.StoredAt > e.StoredAt)
            || (e.SaysSuspended is { } suspended
                ? reported.Count == 0 ? suspended : reported.Any(p => p.SaysSuspended != suspended)
                    || (suspended && (expired || Expires(e) || before[0].At != reported[0].At))
                : reported.Any(p => p.SaysSuspended == true) && (before[0].At == reported[0].At || (!expired && Expires(e))));

        // One device's unknown text says nothing of what another one reported.
        bool ChangesMode(SnapshotState e, SnapshotState prior) =>
            prior.Mode != e.Mode || e.At > prior.At + expiry || (e.Mode is { Unknown: true } && prior.Device != e.Device);

        bool Expires(SnapshotState e) =>
            reported.Any(p => p.SaysSuspended == true && e.At > p.At + expiry && e.StoredAt > p.At + expiry);
    }

    private const int StatesPage = 10_000;

    private readonly record struct ArrivalKey(DateTime At, Guid Id, DateTime ArrivedAt);

    private readonly record struct ClockKey(DateTime At, Guid Id, string? Clock);

    private static IQueryable<SnapshotState> States(IQueryable<PumpSnapshotEntity> snapshots) =>
        snapshots.Select(e => new SnapshotState
        {
            Id = e.Id,
            At = e.Timestamp,
            StoredAt = e.SysCreatedAt,
            Device = e.Device,
            Suspended = e.Suspended,
            PumpMode = e.PumpMode,
            PumpStatus = e.PumpStatus,
        });

    /// <summary>What <see cref="GetStateChangesAsync"/> reads of a snapshot.</summary>
    private sealed class SnapshotState
    {
        public required Guid Id { get; init; }
        public required DateTime At { get; init; }
        public required DateTime StoredAt { get; init; }
        public required string? Device { get; init; }
        public required bool? Suspended { get; init; }
        public required string? PumpMode { get; init; }
        public required string? PumpStatus { get; init; }

        public bool? SaysSuspended => PumpSnapshotSuspension.SaysSuspended(Suspended, PumpStatus);

        public PumpModeReport? Mode => PumpModeReport.Of(PumpMode, PumpStatus);
    }

    /// <inheritdoc />
    public async Task<DateTime?> FindFirstByClockAsync(
        string dataSource, Func<DateTime, string, bool> matches, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var sent = ctx.PumpSnapshots.AsNoTracking().Where(e => e.DataSource == dataSource);
        await foreach (var (at, _, clock) in RowsReadPaging.SearchAsync(
            new ClockKey(TimedKey.Start.At, Guid.Empty, null), key => sent.After(new TimedKey(key.At, key.Id)), StatesPage,
            e => new ClockKey(e.Timestamp, e.Id, e.Clock), e => e.Clock != null, ct))
        {
            if (matches(at, clock!))
                return at;
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<((DateTime At, Guid Id)? Last, int Written)> CorrectClocksAsync(
        string dataSource, (DateTime At, Guid Id)? after, int count, Func<PumpSnapshot, PumpSnapshot?> correct,
        CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var start = after is { } position ? new TimedKey(position.At, position.Id) : TimedKey.Start;
        var page = await ctx.PumpSnapshots.AsNoTracking().Where(e => e.DataSource == dataSource).After(start)
            .ReadPageAsync(count, e => new TimedKey(e.Timestamp, e.Id), e => e.Clock != null, ct);
        (DateTime, Guid)? next = page.Next is { } last ? (last.At, last.Id) : null;
        if (page.Found.Count == 0)
            return (next, 0);

        Guid[] ids = [.. page.Found.Select(key => key.Id)];
        var entities = await ctx.ReadPlannedForAsync(
            ids.Length, token => ctx.PumpSnapshots.Where(e => ids.Contains(e.Id)).ToListAsync(token), ct);
        var written = 0;
        foreach (var entity in entities)
        {
            if (correct(ToDomain(entity)) is not { } corrected)
                continue;

            entity.Clock = corrected.Clock;
            var properties = ToEntity(corrected).AdditionalPropertiesJson;
            if (entity.AdditionalPropertiesJson != properties)
                entity.AdditionalPropertiesJson = properties;
            written++;
        }

        if (written > 0)
        {
            await ctx.SaveChangesAsync(ct);
            await ReportWrittenAsync();
        }

        return (next, written);
    }

    /// <inheritdoc />
    public async Task<PumpSnapshot?> GetLatestAsync(DateTime? asOf, CancellationToken ct = default) =>
        await NewestAsync("newest", asOf, of: null, e => e, e => e.Timestamp, ct) is { } entity
            ? PumpSnapshotMapper.ToDomainModel(entity)
            : null;

    /// <inheritdoc />
    public async Task<PumpSnapshot?> GetLatestFromPumpAsync(DateTime? asOf, CancellationToken ct = default) =>
        await NewestAsync(
            "newest from a pump", asOf, rows => rows.Where(e => e.DataSource == null || e.DataSource != DataSources.ManualEntry),
            e => e, e => e.Timestamp, ct) is { } entity
            ? PumpSnapshotMapper.ToDomainModel(entity)
            : null;

    /// <inheritdoc />
    public async Task<PumpSnapshot?> GetLastWithLevelAsync(PumpSnapshot snapshot, PumpLevel level, CancellationToken ct = default)
    {
        var (device, deviceId, from) = (snapshot.Device, snapshot.DeviceId, snapshot.Timestamp - CareLinkLevels.LastLevelReach);
        // The steps of an open window share what it holds, so there the reach of each is only checked on the answer.
        var shared = HistoryReadWindow.Current is not null;
        return await NewestAsync(
            $"last {level} of {device} {deviceId}", snapshot.Timestamp, rows => WithLevel(shared ? rows : rows.InWindow(from, null)),
            e => e, e => e.Timestamp, ct) is { } entity && entity.Timestamp >= from
            ? PumpSnapshotMapper.ToDomainModel(entity)
            : null;

        IQueryable<PumpSnapshotEntity> WithLevel(IQueryable<PumpSnapshotEntity> rows) =>
            level == PumpLevel.Reservoir
                ? rows.Where(e => (e.Device == device && e.DeviceId == deviceId && e.Reservoir > 0)
                    || (e.DataSource == DataSources.ManualEntry && e.Reservoir != null))
                : rows.Where(e => e.Device == device && e.DeviceId == deviceId && e.BatteryPercent > 0);
    }
}
