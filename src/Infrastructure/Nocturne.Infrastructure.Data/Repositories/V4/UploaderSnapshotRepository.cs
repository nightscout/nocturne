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
/// Repository for managing uploader snapshot records (point-in-time uploader state) in the database.
/// Takes the sync-key upsert and keyed delete of <see cref="SyncUpsertRepositoryBase{TModel,TEntity}"/>,
/// so it keeps only the uploader-specific queries.
/// </summary>
public class UploaderSnapshotRepository : SyncUpsertRepositoryBase<UploaderSnapshot, UploaderSnapshotEntity>, IUploaderSnapshotRepository
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UploaderSnapshotRepository"/> class.
    /// </summary>
    /// <param name="contextFactory">The tenant database context factory.</param>
    /// <param name="auditContext">The audit context for tracking mutations (used by the base soft-delete path).</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="changes">Optional; null tells no one of a write.</param>
    // logger is unused but retained for DI + direct test construction.
    public UploaderSnapshotRepository(
        INocturneDbContextFactory contextFactory,
        IAuditContext auditContext,
        ILogger<UploaderSnapshotRepository> logger,
        IRecordChangePublisher? changes = null)
        : base(contextFactory, auditContext, logger, changes)
    {
    }

    /// <inheritdoc />
    protected override UploaderSnapshotEntity ToEntity(UploaderSnapshot model) => UploaderSnapshotMapper.ToEntity(model);

    /// <inheritdoc />
    protected override UploaderSnapshot ToDomain(UploaderSnapshotEntity entity) => UploaderSnapshotMapper.ToDomainModel(entity);

    /// <inheritdoc />
    protected override void ApplyUpdate(UploaderSnapshotEntity target, UploaderSnapshot source) =>
        UploaderSnapshotMapper.UpdateEntity(target, source);

    /// <inheritdoc />
    public async Task<int?> GetWeakestBatteryAsync(DateTime from, DateTime notAfter, CancellationToken ct = default)
    {
        var asked = new HistoryReadWindow.TimePage(from, notAfter, int.MaxValue, 0, Descending: true);
        var levels = await HistoryReadWindow.PageAsync(this, "battery levels", asked, l => l.Timestamp, ReadAsync)
            ?? await ReadAsync(asked);
        return levels
            .GroupBy(l => string.IsNullOrEmpty(l.Device) ? null : l.Device)
            .Select(device => device.OrderByDescending(l => l.Timestamp).ThenBy(l => l.Battery).First().Battery)
            .Min();

        async Task<List<BatteryLevel>> ReadAsync(HistoryReadWindow.TimePage page)
        {
            await using var ctx = await ContextFactory.CreateAsync(ct);
            return await ctx.UploaderSnapshots.AsNoTracking()
                .Where(e => e.Battery != null)
                .InWindow(page.From, page.To)
                .InObservationOrder(page.Descending)
                .Take(page.Limit)
                .Select(e => new BatteryLevel(e.Device, e.Timestamp, e.Battery))
                .ToListAsync(ct);
        }
    }

    private sealed record BatteryLevel(string? Device, DateTime Timestamp, int? Battery);

    /// <inheritdoc />
    public async Task<UploaderSnapshot?> GetLatestWithUploaderAsync(DateTime from, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await ctx.UploaderSnapshots.AsNoTracking()
            .Where(e => (e.HasUploaderBlock || e.Battery != null) && e.Timestamp >= from)
            .OrderByDescending(e => e.Timestamp)
            .FirstOrDefaultAsync(ct);
        return entity is null ? null : UploaderSnapshotMapper.ToDomainModel(entity);
    }

    /// <inheritdoc />
    public async Task<UploaderSnapshot?> GetLatestOfTypeAsync(string type, DateTime? asOf, CancellationToken ct = default) =>
        await NewestAsync(
            $"type {type}", asOf, rows => rows.Where(e => e.Type == type), e => e, e => e.Timestamp, ct) is { } entity
            ? UploaderSnapshotMapper.ToDomainModel(entity)
            : null;

    /// <inheritdoc />
    public async Task<UploaderSnapshot?> GetNewestOfDeviceAsync(DateTime notAfter, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await ctx.UploaderSnapshots.AsNoTracking()
            .Where(e => e.Timestamp <= notAfter && (e.Type == null || e.Type != TransmitterStatus.UploaderType))
            .OrderByDescending(e => e.Timestamp)
            .ThenByDescending(e => e.Id)
            .FirstOrDefaultAsync(ct);
        return entity is null ? null : UploaderSnapshotMapper.ToDomainModel(entity);
    }
}
