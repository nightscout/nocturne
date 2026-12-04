using Nocturne.Core.Models.Configuration;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>The tenant's saved MyFitnessPal food-matching settings.</summary>
public interface IMyFitnessPalMatchingSettingsRepository
{
    /// <summary>The tenant's saved settings, or null when it has saved none.</summary>
    Task<MyFitnessPalMatchingSettings?> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>Replaces the tenant's saved settings with <paramref name="settings"/>.</summary>
    Task SaveAsync(MyFitnessPalMatchingSettings settings, CancellationToken cancellationToken = default);
}
