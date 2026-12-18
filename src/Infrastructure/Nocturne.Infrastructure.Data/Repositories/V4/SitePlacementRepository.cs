using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

public class SitePlacementRepository(
    INocturneDbContextFactory contextFactory,
    TimeProvider time,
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
        var now = time.GetUtcNow().UtcDateTime;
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
}
