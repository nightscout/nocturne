using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// Stores the tenant's alert settings row, and saves the manual Do Not Disturb change that comes
/// with it on the same unit of work, so the two commit together.
/// </summary>
/// <remarks>
/// A committed write is announced (<see cref="IRecordChangePublisher"/>) as
/// <see cref="TenantAlertSettingsSnapshot"/>, with the windows it wrote as <see cref="DndWindowRecord"/>,
/// naming no record.
/// </remarks>
public class TenantAlertSettingsRepository : ITenantAlertSettingsRepository
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly TimeProvider _time;
    private readonly IRecordChangePublisher? _changes;

    /// <summary>Initializes a new instance of <see cref="TenantAlertSettingsRepository"/>.</summary>
    public TenantAlertSettingsRepository(
        INocturneDbContextFactory contexts, TimeProvider time, IRecordChangePublisher? changes = null)
    {
        _contexts = contexts;
        _time = time;
        _changes = changes;
    }

    /// <inheritdoc/>
    public virtual async Task<TenantAlertSettingsSnapshot> GetAsync(CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);

        var row = await db.TenantAlertSettings
            .AsNoTracking()
            .Select(s => new TenantAlertSettingsSnapshot(
                s.DndScheduleEnabled,
                s.DndScheduleStart,
                s.DndScheduleEnd))
            .FirstOrDefaultAsync(ct);

        return row ?? TenantAlertSettingsSnapshot.Empty;
    }

    /// <inheritdoc/>
    public virtual async Task<TenantAlertSettingsSnapshot> GetOrCreateAsync(CancellationToken ct)
    {
        await using (var db = await _contexts.CreateAsync(ct))
        {
            var entity = await db.TenantAlertSettings.FirstOrDefaultAsync(ct);
            if (entity is not null)
            {
                return new TenantAlertSettingsSnapshot(
                    entity.DndScheduleEnabled, entity.DndScheduleStart, entity.DndScheduleEnd);
            }

            entity = new TenantAlertSettingsEntity { TenantId = db.TenantId };
            db.TenantAlertSettings.Add(entity);
            try
            {
                await db.SaveChangesAsync(ct);
                await _changes.PublishWrittenAsync([typeof(TenantAlertSettingsSnapshot)]);
                return new TenantAlertSettingsSnapshot(
                    entity.DndScheduleEnabled, entity.DndScheduleStart, entity.DndScheduleEnd);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                // A concurrent first read created the row; the one it created is read below.
            }
        }

        return await GetAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task UpdateAsync(
        TenantAlertSettingsSnapshot settings, ManualDndToggle? manual, CancellationToken ct)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(_contexts, ct);
        var db = unit.Context;

        var entity = await db.TenantAlertSettings.FirstOrDefaultAsync(ct);
        if (entity is null)
        {
            entity = new TenantAlertSettingsEntity { TenantId = db.TenantId };
            db.TenantAlertSettings.Add(entity);
        }

        entity.DndScheduleEnabled = settings.DndScheduleEnabled;
        entity.DndScheduleStart = settings.DndScheduleStart;
        entity.DndScheduleEnd = settings.DndScheduleEnd;
        entity.UpdatedAt = _time.GetUtcNow().UtcDateTime;

        if (manual is { } toggle)
        {
            var windows = new DndWindowRepository(unit, _time);
            if (toggle.On)
                await windows.EnsureManualAsync(toggle.EndsAt, ct);
            else
                await windows.ClearManualAsync(ct);
        }

        unit.Wrote(typeof(TenantAlertSettingsSnapshot));
        await unit.CommitAsync(token => db.SaveChangesAsync(token), ct);
        await unit.AnnounceAsync(_changes);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<RelayFallbackChannel>> GetRelayFallbackChannelsAsync(CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var json = await db.TenantAlertSettings.AsNoTracking().Select(s => s.FallbackChannels).FirstOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<RelayFallbackChannel>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <inheritdoc/>
    public virtual async Task SetRelayFallbackChannelsAsync(IReadOnlyList<RelayFallbackChannel> channels, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var entity = await db.TenantAlertSettings.FirstOrDefaultAsync(ct);
        if (entity is null)
        {
            entity = new TenantAlertSettingsEntity { TenantId = db.TenantId };
            db.TenantAlertSettings.Add(entity);
        }

        entity.FallbackChannels = JsonSerializer.Serialize(channels);
        entity.UpdatedAt = _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
    }
}
