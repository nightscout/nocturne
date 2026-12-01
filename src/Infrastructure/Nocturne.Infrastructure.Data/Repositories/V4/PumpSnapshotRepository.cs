using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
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
            .Select(e => new PumpIobPoint(e.Timestamp, e.Iob, e.BolusIob))
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PumpSnapshot>> GetTimelineAsync(DateTime from, DateTime through, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var snapshots = ctx.PumpSnapshots.AsNoTracking();
        var entities = await snapshots.Where(e => e.Timestamp < from).OrderByDescending(e => e.Timestamp).Take(1)
            .Concat(snapshots.Where(e => e.Timestamp >= from && e.Timestamp <= through))
            .ToListAsync(ct);
        return [.. entities.Select(PumpSnapshotMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredArrival>> GetArrivalsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await StoredArrivals.ReadAsync(
            ctx.PumpSnapshots.AsNoTracking().Where(e => e.Timestamp >= from),
            e => new StoredArrival(e.Id, e.SysCreatedAt, e.Timestamp, e.LegacyId), storedAfter, count, ct);
    }

    /// <inheritdoc />
    public async Task<DateTime?> FindFirstByClockAsync(
        string dataSource, Func<DateTime, string, bool> matches, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var clocks = ctx.PumpSnapshots.AsNoTracking()
            .Where(e => e.DataSource == dataSource && e.Clock != null)
            .OrderBy(e => e.Timestamp)
            .Select(e => new { e.Timestamp, e.Clock })
            .AsAsyncEnumerable();
        await foreach (var row in clocks.WithCancellation(ct))
        {
            if (matches(row.Timestamp, row.Clock!))
                return row.Timestamp;
        }

        return null;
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
