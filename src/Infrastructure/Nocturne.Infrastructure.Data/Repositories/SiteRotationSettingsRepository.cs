using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>The tenant's <see cref="SiteRotationSettingsEntity"/> row.</summary>
public class SiteRotationSettingsRepository(INocturneDbContextFactory contexts) : ISiteRotationSettingsRepository
{
    /// <summary>First key of the advisory lock that serialises saves of one tenant's row.</summary>
    private const int SaveLockClass = 0x5349_5253;

    /// <inheritdoc />
    public async Task<SiteRotationSettings> GetAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.SiteRotationSettings.AsNoTracking().FirstOrDefaultAsync(ct) is { } row
            ? new SiteRotationSettings(
            [
                new(SitePlacementKind.InfusionSite, row.InfusionSiteEnabled, row.InfusionSiteRestDays),
                new(SitePlacementKind.Sensor, row.SensorEnabled, row.SensorRestDays),
                new(SitePlacementKind.Injection, row.InjectionEnabled, row.InjectionRestDays),
            ])
            : SiteRotationSettings.Default;
    }

    /// <inheritdoc />
    public async Task SaveAsync(SiteRotationSettings settings, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        await db.ExecuteInTransactionAsync(
            async token =>
            {
                // A row nobody has saved yet has nothing to lock, so two first saves would both insert.
                await db.LockForTransactionAsync(SaveLockClass, db.TenantId, token);

                var row = await db.SiteRotationSettings.FirstOrDefaultAsync(token);
                if (row is null)
                {
                    row = new SiteRotationSettingsEntity { TenantId = db.TenantId };
                    db.SiteRotationSettings.Add(row);
                }

                (_, row.InfusionSiteEnabled, row.InfusionSiteRestDays) = settings.Of(SitePlacementKind.InfusionSite);
                (_, row.SensorEnabled, row.SensorRestDays) = settings.Of(SitePlacementKind.Sensor);
                (_, row.InjectionEnabled, row.InjectionRestDays) = settings.Of(SitePlacementKind.Injection);
                await db.SaveChangesAsync(token);
            },
            ct);
    }
}
