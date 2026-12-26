using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>The tenant's <see cref="GlucoseProcessingSettings"/>.</summary>
public interface IGlucoseProcessingSettingsRepository
{
    /// <summary>
    /// The settings, <see cref="GlucoseProcessingSettings.Unset"/> when nothing was saved. A stored value that cannot
    /// be read counts as unset, because glucose uploads read these settings and must not be refused for them.
    /// </summary>
    Task<GlucoseProcessingSettings> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>Saves the preferred processing and leaves the source rules.</summary>
    Task SavePreferredAsync(GlucoseProcessing? preferred, CancellationToken cancellationToken = default);

    /// <summary>Replaces the source rules and leaves the preferred processing.</summary>
    Task SaveSourceDefaultsAsync(
        IReadOnlyList<GlucoseProcessingSourceDefault> sourceDefaults, CancellationToken cancellationToken = default);
}
