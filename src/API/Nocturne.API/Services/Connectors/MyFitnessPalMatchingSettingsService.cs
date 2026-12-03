using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Manages the tenant's MyFitnessPal food-matching settings, its <see cref="MyFitnessPalMatchingSettingsEntity"/> row.
/// </summary>
/// <seealso cref="IMyFitnessPalMatchingSettingsService"/>
public class MyFitnessPalMatchingSettingsService : IMyFitnessPalMatchingSettingsService
{
    /// <summary>First key of the advisory lock that serialises saves of one tenant's row.</summary>
    private const int SaveLockClass = 0x4D46_504D;

    private readonly INocturneDbContextFactory _contexts;
    private readonly ILogger<MyFitnessPalMatchingSettingsService> _logger;

    public MyFitnessPalMatchingSettingsService(
        INocturneDbContextFactory contexts,
        ILogger<MyFitnessPalMatchingSettingsService> logger
    )
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<MyFitnessPalMatchingSettings?> GetSettingsAsync(
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            await using var db = await _contexts.CreateAsync(cancellationToken);
            var row = await db.MyFitnessPalMatchingSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);

            return row == null
                ? new MyFitnessPalMatchingSettings()
                : new MyFitnessPalMatchingSettings
                {
                    MatchTimeWindowMinutes = row.MatchTimeWindowMinutes,
                    MatchCarbTolerancePercent = row.MatchCarbTolerancePercent,
                    MatchCarbToleranceGrams = row.MatchCarbToleranceGrams,
                    EnableMatchNotifications = row.EnableMatchNotifications,
                };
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
            await using var db = await _contexts.CreateAsync(cancellationToken);
            await db.ExecuteInTransactionAsync(
                async token =>
                {
                    // A row nobody has saved yet has nothing to lock, so two first saves would both insert.
                    await db.LockForTransactionAsync(SaveLockClass, db.TenantId, token);

                    var row = await db.MyFitnessPalMatchingSettings.FirstOrDefaultAsync(token);
                    if (row == null)
                    {
                        row = new MyFitnessPalMatchingSettingsEntity { TenantId = db.TenantId };
                        db.MyFitnessPalMatchingSettings.Add(row);
                    }

                    row.MatchTimeWindowMinutes = settings.MatchTimeWindowMinutes;
                    row.MatchCarbTolerancePercent = settings.MatchCarbTolerancePercent;
                    row.MatchCarbToleranceGrams = settings.MatchCarbToleranceGrams;
                    row.EnableMatchNotifications = settings.EnableMatchNotifications;

                    await db.SaveChangesAsync(token);
                },
                cancellationToken
            );
            return settings;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving MyFitnessPal matching settings");
            throw;
        }
    }
}
