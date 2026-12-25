using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>The tenant's <see cref="SiteRotationSettings"/>.</summary>
public interface ISiteRotationSettingsRepository
{
    /// <summary>The saved settings, or <see cref="SiteRotationSettings.Default"/> when there are none.</summary>
    Task<SiteRotationSettings> GetAsync(CancellationToken ct = default);

    Task SaveAsync(SiteRotationSettings settings, CancellationToken ct = default);
}
