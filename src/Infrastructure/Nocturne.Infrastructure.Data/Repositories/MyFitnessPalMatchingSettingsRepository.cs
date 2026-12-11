using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>The tenant's <see cref="MyFitnessPalMatchingSettingsEntity"/> row.</summary>
public class MyFitnessPalMatchingSettingsRepository(INocturneDbContextFactory contexts)
    : IMyFitnessPalMatchingSettingsRepository
{
    /// <summary>First key of the advisory lock that serialises saves of one tenant's row.</summary>
    private const int SaveLockClass = 0x4D46_504D;

    /// <inheritdoc />
    public async Task<MyFitnessPalMatchingSettings?> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateAsync(cancellationToken);
        var row = await db.MyFitnessPalMatchingSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);

        return row == null
            ? null
            : new MyFitnessPalMatchingSettings
            {
                MatchTimeWindowMinutes = row.MatchTimeWindowMinutes,
                MatchCarbTolerancePercent = row.MatchCarbTolerancePercent,
                MatchCarbToleranceGrams = row.MatchCarbToleranceGrams,
                EnableMatchNotifications = row.EnableMatchNotifications,
            };
    }

    /// <inheritdoc />
    public async Task SaveAsync(MyFitnessPalMatchingSettings settings, CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateAsync(cancellationToken);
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
            cancellationToken);
    }
}
