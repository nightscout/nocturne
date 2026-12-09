using Nocturne.Core.Models.Configuration;

namespace Nocturne.Core.Contracts.Connectors;

/// <summary>
/// Service interface for managing global MyFitnessPal matching settings.
/// </summary>
public interface IMyFitnessPalMatchingSettingsService
{
    /// <summary>
    /// Get current global MyFitnessPal matching settings. A tenant that has saved none reads back
    /// defaults; a read that fails throws, since the defaults are not that tenant's answer.
    /// </summary>
    /// <returns>The matching settings</returns>
    Task<MyFitnessPalMatchingSettings> GetSettingsAsync(
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Save global MyFitnessPal matching settings.
    /// </summary>
    Task<MyFitnessPalMatchingSettings> SaveSettingsAsync(
        MyFitnessPalMatchingSettings settings,
        CancellationToken cancellationToken = default
    );
}
