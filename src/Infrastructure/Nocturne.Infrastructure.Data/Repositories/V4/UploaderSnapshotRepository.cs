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
    public async Task<UploaderSnapshot?> GetLatestAsync(DateTime? asOf, CancellationToken ct = default)
    {
        if (asOf is not { } at || !HistoryReadWindow.Holds(at) || at < HistoryReadWindow.Current!.From)
            return await ReadLatestAsync(asOf, ct);

        // The lowest level of all time: the lowest before the window, and those of the window by `at`.
        var from = HistoryReadWindow.Current.From;
        var before = await HistoryReadWindow.HeldAsync(this, "latest before the window", () => ReadLatestAsync(from.AddMicroseconds(-1), ct));
        var lowest = (await PageAsync("all", from, at, device: null, source: null, int.MaxValue, offset: 0, descending: true, ct))
            .MinBy(s => s.Battery ?? int.MaxValue);
        return lowest is not null && (before is null || (lowest.Battery ?? int.MaxValue) <= (before.Battery ?? int.MaxValue))
            ? ToDomain(lowest)
            : before;
    }

    private async Task<UploaderSnapshot?> ReadLatestAsync(DateTime? asOf, CancellationToken ct)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var query = ctx.UploaderSnapshots.AsNoTracking();
        if (asOf.HasValue) query = query.Where(e => e.Timestamp <= asOf.Value);
        var entity = await query
            .OrderBy(e => e.Battery == null)        // false (has battery) before true (null) — nulls last
            .ThenBy(e => e.Battery)                 // lowest battery first
            .ThenByDescending(e => e.Timestamp)     // tie-break: most recent
            .FirstOrDefaultAsync(ct);
        return entity is null ? null : UploaderSnapshotMapper.ToDomainModel(entity);
    }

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
}
