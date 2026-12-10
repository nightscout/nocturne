using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Manages the tenant's MyFitnessPal food-matching settings; a tenant that has saved none uses the defaults.
/// </summary>
/// <seealso cref="IMyFitnessPalMatchingSettingsService"/>
public class MyFitnessPalMatchingSettingsService : IMyFitnessPalMatchingSettingsService
{
    private readonly IMyFitnessPalMatchingSettingsRepository _settings;

    public MyFitnessPalMatchingSettingsService(
        IMyFitnessPalMatchingSettingsRepository settings
    )
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public async Task<MyFitnessPalMatchingSettings> GetSettingsAsync(
        CancellationToken cancellationToken = default
    ) => await _settings.GetAsync(cancellationToken) ?? new MyFitnessPalMatchingSettings();

    public async Task<MyFitnessPalMatchingSettings> SaveSettingsAsync(
        MyFitnessPalMatchingSettings settings,
        CancellationToken cancellationToken = default
    )
    {
        await _settings.SaveAsync(settings, cancellationToken);
        return settings;
    }
}
