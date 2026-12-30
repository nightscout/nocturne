using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

public class SitePlacementRepository(
    INocturneDbContextFactory contextFactory,
    IRecordChangePublisher? changes = null) : ISitePlacementRepository
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<SitePlacement>> GetLiveByDeviceEventIdsAsync(
        IReadOnlyCollection<Guid> deviceEventIds, CancellationToken ct = default)
    {
        if (deviceEventIds.Count == 0)
            return [];

        await using var ctx = await contextFactory.CreateAsync(ct);
        var rows = await ctx.SitePlacements.AsNoTracking()
            .Where(p => p.DeviceEventId != null && deviceEventIds.Contains(p.DeviceEventId.Value))
            .ToListAsync(ct);
        return [.. rows.Select(SitePlacementMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    public async Task WriteForDeviceEventsAsync(
        IReadOnlyCollection<SitePlacement> placed, IReadOnlyCollection<SitePlacement> removed, CancellationToken ct = default)
    {
        if (placed.Count == 0 && removed.Count == 0)
            return;

        await using var ctx = await contextFactory.CreateAsync(ct);
        var now = ctx.NowAtStoredPrecision();
        var storedIds = placed.Where(p => p.Id != Guid.Empty).Concat(removed).Select(p => p.Id).ToList();
        var stored = await ctx.SitePlacements.Where(p => storedIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);

        foreach (var placement in placed)
        {
            if (placement.Id == Guid.Empty)
                ctx.SitePlacements.Add(SitePlacementMapper.ToEntity(placement));
            else if (stored.TryGetValue(placement.Id, out var row))
                row.EditKeepingSyncKey(() => SitePlacementMapper.UpdateEntity(row, placement));
        }

        foreach (var placement in removed)
        {
            if (stored.TryGetValue(placement.Id, out var row))
                row.DeletedAt = now;
        }

        var eventIds = placed.Concat(removed).Select(p => p.DeviceEventId).OfType<Guid>().Distinct().ToList();
        foreach (var deviceEvent in await ctx.DeviceEvents.Where(e => eventIds.Contains(e.Id)).ToListAsync(ct))
            deviceEvent.SysUpdatedAt = now;

        await ctx.SaveChangesAsync(ct);
        await changes.PublishWrittenAsync([typeof(SitePlacement)]);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SitePlacement>> GetAsync(
        SitePlacementQuery query, int limit, int offset, bool descending, CancellationToken ct = default)
    {
        await using var ctx = await contextFactory.CreateAsync(ct);
        var rows = Matching(ctx, query);
        rows = descending
            ? rows.OrderByDescending(p => p.Timestamp).ThenByDescending(p => p.Id)
            : rows.OrderBy(p => p.Timestamp).ThenBy(p => p.Id);
        return [.. (await rows.Skip(offset).Take(limit).ToListAsync(ct)).Select(SitePlacementMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    public async Task<int> CountAsync(SitePlacementQuery query, CancellationToken ct = default)
    {
        await using var ctx = await contextFactory.CreateAsync(ct);
        return await Matching(ctx, query).CountAsync(ct);
    }

    private static IQueryable<SitePlacementEntity> Matching(NocturneDbContext ctx, SitePlacementQuery query)
    {
        var rows = ctx.SitePlacements.AsNoTracking();
        if (!query.WithInjections)
            rows = rows.Where(p => p.Kind != nameof(SitePlacementKind.Injection));
        if (query.Kind?.ToString() is { } kind)
            rows = rows.Where(p => p.Kind == kind);
        if (query.Zone is BodySite.Other)
            rows = rows.Where(p => !SitePlacementMapper.StoredZones.Contains(p.BodySite));
        else if (query.Zone?.ToString() is { } zone)
            rows = rows.Where(p => p.BodySite == zone);
        if (query.From is { } from)
            rows = rows.Where(p => p.Timestamp >= from);
        if (query.To is { } to)
            rows = rows.Where(p => p.Timestamp <= to);
        if (query.DeviceEventId is { } deviceEvent)
            rows = rows.Where(p => p.DeviceEventId == deviceEvent);
        if (query.BolusId is { } bolus)
            rows = rows.Where(p => p.BolusId == bolus);
        if (query.BasalInjectionId is { } injection)
            rows = rows.Where(p => p.BasalInjectionId == injection);
        if (query.TrackerInstanceId is { } run)
            rows = rows.Where(p => p.TrackerInstanceId == run);
        return rows;
    }

    /// <inheritdoc />
    public async Task<SitePlacement?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var ctx = await contextFactory.CreateAsync(ct);
        return await ReadAsync(ctx, id, ct);
    }

    private static async Task<SitePlacement?> ReadAsync(NocturneDbContext ctx, Guid id, CancellationToken ct) =>
        await ctx.SitePlacements.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct) is { } row
            ? SitePlacementMapper.ToDomainModel(row)
            : null;

    /// <inheritdoc />
    public async Task<SitePlacement?> CreateAsync(SitePlacement placement, CancellationToken ct = default)
    {
        await using var ctx = await contextFactory.CreateAsync(ct);
        var row = SitePlacementMapper.ToEntity(placement);
        ctx.SitePlacements.Add(row);
        var stored = SitePlacementMapper.ToDomainModel(row);
        try
        {
            await SaveAsync(ctx, row.DeviceEventId, ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            return null;
        }

        // A history-clamped writer can store a site it may not read. What it wrote answers it, and not the row, which
        // now holds the end and the source that events hidden from it gave.
        return await ReadAsync(ctx, row.Id, ct) ?? stored;
    }

    /// <inheritdoc />
    public async Task<SitePlacement?> UpdateAsync(SitePlacement placement, CancellationToken ct = default)
    {
        await using var ctx = await contextFactory.CreateAsync(ct);
        if (await ctx.SitePlacements.FirstOrDefaultAsync(p => p.Id == placement.Id, ct) is not { } row)
            return null;

        row.EditKeepingSyncKey(() => SitePlacementMapper.UpdateEntity(row, placement));
        var stored = SitePlacementMapper.ToDomainModel(row);
        await SaveAsync(ctx, row.DeviceEventId, ct);
        return await ReadAsync(ctx, row.Id, ct) ?? stored;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var ctx = await contextFactory.CreateAsync(ct);
        if (await ctx.SitePlacements.FirstOrDefaultAsync(p => p.Id == id, ct) is not { } row)
            return false;

        row.DeletedAt = ctx.NowAtStoredPrecision();
        await SaveAsync(ctx, row.DeviceEventId, ct);
        return true;
    }

    /// <summary>
    /// Saves, and touches the device event the change belongs to for the reason
    /// <see cref="ISitePlacementRepository.WriteForDeviceEventsAsync"/> gives.
    /// </summary>
    private async Task SaveAsync(NocturneDbContext ctx, Guid? deviceEventId, CancellationToken ct)
    {
        if (deviceEventId is { } id && await ctx.DeviceEvents.FirstOrDefaultAsync(e => e.Id == id, ct) is { } deviceEvent)
            deviceEvent.SysUpdatedAt = ctx.NowAtStoredPrecision();
        await ctx.SaveChangesAsync(ct);
        ctx.ChangeTracker.Clear();
        await changes.PublishWrittenAsync([typeof(SitePlacement)]);
    }

    /// <inheritdoc />
    public async Task<SiteSourceRecord?> GetSourceAsync(SiteSourceId source, CancellationToken ct = default)
    {
        await using var ctx = await contextFactory.CreateAsync(ct);
        if (source.DeviceEventId is { } deviceEventId)
        {
            return await ctx.DeviceEvents.AsNoTracking().FirstOrDefaultAsync(e => e.Id == deviceEventId, ct) is { } row
                ? new(SiteEvents.KindInsertedBy(DeviceEventMapper.EventTypeOf(row.EventType)),
                    row.Timestamp, row.PatientDeviceId, row.DataSource, row.CorrelationId, row.UtcOffset)
                : null;
        }

        if (source.BolusId is { } bolusId)
        {
            return await ctx.Boluses.AsNoTracking().FirstOrDefaultAsync(e => e.Id == bolusId, ct) is { } row
                ? new(BolusMapper.ToDomainModel(row).IsInjectable() ? SitePlacementKind.Injection : null,
                    row.Timestamp, row.PatientDeviceId, row.DataSource, row.CorrelationId, row.UtcOffset)
                : null;
        }

        return await ctx.BasalInjections.AsNoTracking().FirstOrDefaultAsync(e => e.Id == source.BasalInjectionId, ct) is { } injection
            ? new(SitePlacementKind.Injection,
                injection.Timestamp, injection.PatientDeviceId, injection.DataSource, injection.CorrelationId, injection.UtcOffset)
            : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<Guid>> GetEventsServingAsync(SitePlacement placement, CancellationToken ct = default)
    {
        if (placement.Kind == SitePlacementKind.Injection)
            return [];

        await using var ctx = await contextFactory.CreateAsync(ct);
        string[] types = [.. SiteEvents.About(placement.Kind).Select(t => t.ToString())];
        var (since, until) = (placement.Timestamp - SiteWear.SameChange, placement.Timestamp + SiteWear.TakenOverWithin);
        return await ctx.DeviceEvents.AsNoTracking()
            .Where(e => e.Id == placement.DeviceEventId
                || types.Contains(e.EventType) && e.Timestamp >= since && e.Timestamp <= until)
            .Select(e => e.Id).ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SiteZoneUse>> GetZoneUsesAsync(DateTime now, bool withInjections, CancellationToken ct = default)
    {
        await using var ctx = await contextFactory.CreateAsync(ct);
        var uses = await ctx.SitePlacements.AsNoTracking()
            .Where(p => p.Timestamp <= now && (withInjections || p.Kind != nameof(SitePlacementKind.Injection)))
            .GroupBy(p => new { p.Kind, p.BodySite })
            .Select(g => new
            {
                g.Key.Kind,
                g.Key.BodySite,
                Placed = g.Max(p => p.Timestamp),
                Removed = g.Max(p => p.RemovedAt),
                Worn = g.Count(p => p.RemovedAt == null || p.RemovedAt > now),
            })
            .ToListAsync(ct);

        List<SiteZoneUse> read = [];
        foreach (var use in uses)
        {
            if (Enum.TryParse<SitePlacementKind>(use.Kind, out var kind) && Enum.TryParse<BodySite>(use.BodySite, out var zone))
                read.Add(new SiteZoneUse(zone, kind, use.Placed, use.Removed, use.Worn > 0));
        }

        return read;
    }

    /// <inheritdoc />
    public async Task<SiteRun?> GetRunAsync(Guid trackerInstanceId, CancellationToken ct = default)
    {
        await using var ctx = await contextFactory.CreateAsync(ct);
        return (await RunsAsync(ctx, r => r.Id == trackerInstanceId, ct)).SingleOrDefault();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RunWithoutSite>> GetRunsWithoutSiteAsync(CancellationToken ct = default)
    {
        await using var ctx = await contextFactory.CreateAsync(ct);
        var runs = (await RunsAsync(ctx, r => r.CompletedAt == null, ct)).Where(r => r.Kind is not null).ToList();
        if (runs.Count == 0)
            return [];

        var now = ctx.NowAtStoredPrecision();
        var worn = await ctx.SitePlacements.AsNoTracking()
            .Where(p => p.RemovedAt == null || p.RemovedAt > now)
            .Select(p => new { p.Kind, p.PatientDeviceId, p.TrackerInstanceId })
            .ToListAsync(ct);
        return
        [
            .. runs
                .Where(run => !worn.Any(p => p.Kind == run.Kind!.Value.ToString()
                    && (run.PatientDeviceId is null || p.PatientDeviceId is null || p.PatientDeviceId == run.PatientDeviceId
                        || p.TrackerInstanceId == run.TrackerInstanceId)))
                .Select(run => new RunWithoutSite(run.TrackerInstanceId, run.Kind!.Value)),
        ];
    }

    private static async Task<List<SiteRun>> RunsAsync(
        NocturneDbContext ctx, Expression<Func<TrackerInstanceEntity, bool>> which, CancellationToken ct)
    {
        var runs = (await ctx.TrackerInstances.AsNoTracking().Where(which)
                .Select(r => new { r.Id, r.StartedAt, r.StartTreatmentId, r.Definition.Category })
                .ToListAsync(ct))
            .Select(r => (r.Id, r.StartedAt, r.Category, StartedBy: Guid.TryParse(r.StartTreatmentId, out var id) ? id : (Guid?)null))
            .ToList();

        Guid[] startedBy = [.. runs.Select(r => r.StartedBy).OfType<Guid>()];
        string[] keys = [.. runs.Select(r => TrackerStartEvent.KeyOf(r.Id))];
        var events = await ctx.DeviceEvents.AsNoTracking()
            .Where(e => startedBy.Contains(e.Id)
                || e.DataSource == DataSources.Tracker && e.SyncIdentifier != null && keys.Contains(e.SyncIdentifier))
            .Select(e => new { e.Id, e.EventType, e.PatientDeviceId, e.DataSource, e.SyncIdentifier })
            .ToListAsync(ct);

        return
        [
            .. runs.Select(run =>
            {
                var kind = SiteEvents.KindFollowedBy(run.Category);
                var deviceEvent = events.Find(e => e.Id == run.StartedBy
                    || TrackerStartEvent.RunStartedBy(e.DataSource, e.SyncIdentifier) == run.Id);
                var putsIn = deviceEvent is not null && kind is not null
                    && SiteEvents.KindInsertedBy(DeviceEventMapper.EventTypeOf(deviceEvent.EventType)) == kind;
                return new SiteRun(run.Id, kind, run.StartedAt, putsIn ? deviceEvent!.Id : null, deviceEvent?.PatientDeviceId);
            }),
        ];
    }

    /// <inheritdoc />
    public async Task<int> SettleAllAsync(CancellationToken ct = default)
    {
        await using var ctx = await contextFactory.CreateAsync(ct);
        var settled = await SitePlacementSettlement.SettleAllAsync(ctx, ct);
        if (settled > 0)
            await changes.PublishWrittenAsync([typeof(SitePlacement)]);
        return settled;
    }
}
