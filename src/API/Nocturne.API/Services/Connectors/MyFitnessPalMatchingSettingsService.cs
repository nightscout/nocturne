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
    private readonly ILogger<MyFitnessPalMatchingSettingsService> _logger;

    public MyFitnessPalMatchingSettingsService(
        IMyFitnessPalMatchingSettingsRepository settings,
        ILogger<MyFitnessPalMatchingSettingsService> logger
    )
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<MyFitnessPalMatchingSettings?> GetSettingsAsync(
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            return await _settings.GetAsync(cancellationToken) ?? new MyFitnessPalMatchingSettings();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving MyFitnessPal matching settings");
            return null;
        }
    }

    public async Task<MyFitnessPalMatchingSettings> SaveSettingsAsync(
        MyFitnessPalMatchingSettings settings,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            await _settings.SaveAsync(settings, cancellationToken);
            return settings;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving MyFitnessPal matching settings");
            throw;
        }
    }
}
