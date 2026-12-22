using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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
        var entities = await snapshots
            .Where(e => e.Timestamp == snapshots.Where(p => p.Timestamp < from).Max(p => (DateTime?)p.Timestamp))
            .Concat(snapshots.Where(e => e.Timestamp >= from && e.Timestamp <= through))
            .Concat(snapshots
                .Where(e => e.Timestamp == snapshots.Where(p => p.Timestamp > through).Min(p => (DateTime?)p.Timestamp)))
            .ToListAsync(ct);
        return [.. entities.Select(PumpSnapshotMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    /// <remarks>
    /// On PostgreSQL each time reads forward from it through <c>ix_pump_snapshots_tenant_timestamp_id</c> to the
    /// first snapshot that is not suspended, one lateral probe per time in one plan, however many times are asked.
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
            var delivering = ctx.PumpSnapshots.AsNoTracking().Where(e => e.Suspended != true && !excluded.Contains(e.Id));
            if (storedBy is { } by)
                delivering = delivering.Where(e => e.SysCreatedAt <= by);
            var candidates = (await delivering.ToListAsync(ct)).OrderBy(e => e.Timestamp).ThenBy(e => e.Id).ToList();
            return [.. times.Select(at => candidates.FirstOrDefault(e => e.Timestamp > at)).OfType<PumpSnapshotEntity>()
                .DistinctBy(e => e.Id).Select(PumpSnapshotMapper.ToDomainModel)];
        }

        var tenant = ctx.TenantId;
        var entities = await ctx.ExecuteInTransactionAsync(async token =>
        {
            await ctx.PlanForEachArrayAsync(Math.Max(times.Length, excluded.Length), token);
            return await ctx.PumpSnapshots.FromSql(LiveRows.Apply(tenant, $"""
                SELECT * FROM pump_snapshots WHERE id IN (
                    SELECT f.id FROM unnest({times}::timestamptz[]) a(at)
                    CROSS JOIN LATERAL (
                        SELECT p.id FROM pump_snapshots p
                        WHERE LIVE_ROWS(p) AND p."timestamp" > a.at
                          AND p.suspended IS DISTINCT FROM true AND NOT (p.id = ANY({excluded}))
                          AND ({storedBy}::timestamptz IS NULL OR p.sys_created_at <= {storedBy}::timestamptz)
                        ORDER BY p."timestamp", p.id
                        LIMIT 1) f)
                """,
                // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                "p")).AsNoTracking().ToListAsync(token);
        }, ct: ct);
        return [.. entities.Select(PumpSnapshotMapper.ToDomainModel)];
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
        var entities = await snapshots.OrderBy(e => e.Timestamp).ThenBy(e => e.Id).Take(count).ToListAsync(ct);
        return [.. entities.Select(PumpSnapshotMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredArrival>> GetArrivalsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await StoredArrivals.ReadAsync(
            ctx.PumpSnapshots.AsNoTracking().Where(e => e.Timestamp >= from),
            e => new StoredArrival(e.Id, e.SysCreatedAt, e.Timestamp, e.LegacyId) { Delivering = e.Suspended == false },
            storedAfter, count, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetStateChangesAsync(
        DateTime from, DateTime? storedAfter, DateTime storedThrough, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var all = ctx.PumpSnapshots.AsNoTracking();
        var stored = all.Where(e => e.Timestamp >= from && e.SysCreatedAt <= storedThrough);
        if (storedAfter is { } after)
            stored = stored.Where(e => e.SysCreatedAt > after);
        var ids = await stored
            .Where(e => !all.Any(p => p.Timestamp < e.Timestamp)
                || all.Any(p => p.Timestamp == all.Where(q => q.Timestamp < e.Timestamp).Max(q => q.Timestamp)
                    && (p.SysCreatedAt > e.SysCreatedAt
                        || (p.Suspended ?? false) != (e.Suspended ?? false)
                        || (e.PumpMode != null && p.PumpMode != e.PumpMode))))
            .Select(e => e.Id)
            .ToListAsync(ct);
        return ids.ToHashSet();
    }

    /// <inheritdoc />
    /// <remarks>Read a page at a time: a reader left before its end reads the rest of its rows to close.</remarks>
    public async Task<DateTime?> FindFirstByClockAsync(
        string dataSource, Func<DateTime, string, bool> matches, CancellationToken ct = default)
    {
        const int pageSize = 1_000;
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var clocks = ctx.PumpSnapshots.AsNoTracking().Where(e => e.DataSource == dataSource && e.Clock != null);
        (DateTime At, Guid Id)? last = null;
        while (true)
        {
            var page = clocks;
            if (last is { } after)
            {
                var (at, id) = after;
                page = page.Where(e => e.Timestamp > at || (e.Timestamp == at && e.Id > id));
            }

            var rows = await page
                .OrderBy(e => e.Timestamp)
                .ThenBy(e => e.Id)
                .Take(pageSize)
                .Select(e => new { e.Id, e.Timestamp, e.Clock })
                .ToListAsync(ct);
            if (rows.FirstOrDefault(r => matches(r.Timestamp, r.Clock!)) is { } match)
                return match.Timestamp;
            if (rows.Count < pageSize)
                return null;
            last = (rows[^1].Timestamp, rows[^1].Id);
        }
    }

    /// <inheritdoc />
    public async Task<(Guid? LastId, int Written)> CorrectClocksAsync(
        string dataSource, Guid afterId, int count, Func<PumpSnapshot, PumpSnapshot?> correct,
        CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var page = await ctx.PumpSnapshots
            .Where(e => e.DataSource == dataSource && e.Clock != null && e.Id > afterId)
            .OrderBy(e => e.Id)
            .Take(count)
            .ToListAsync(ct);
        var written = 0;
        foreach (var entity in page)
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

        return (page.Count < count ? null : page[^1].Id, written);
    }

    /// <inheritdoc />
    public async Task<PumpSnapshot?> GetLatestAsync(DateTime? asOf, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var query = ctx.PumpSnapshots.AsNoTracking();
        if (asOf.HasValue) query = query.Where(e => e.Timestamp <= asOf.Value);
        var entity = await query
            .OrderByDescending(e => e.Timestamp)
            .ThenByDescending(e => e.Id)
            .FirstOrDefaultAsync(ct);
        return entity is null ? null : PumpSnapshotMapper.ToDomainModel(entity);
    }

}
