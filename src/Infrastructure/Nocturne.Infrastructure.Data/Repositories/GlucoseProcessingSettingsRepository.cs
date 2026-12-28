using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>The tenant's <see cref="GlucoseProcessingSettingsEntity"/> row.</summary>
public class GlucoseProcessingSettingsRepository(
    INocturneDbContextFactory contexts, ILogger<GlucoseProcessingSettingsRepository> logger)
    : IGlucoseProcessingSettingsRepository
{
    /// <summary>First key of the advisory lock that serialises saves of one tenant's row.</summary>
    private const int SaveLockClass = 0x4E47_5053;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <inheritdoc />
    public async Task<GlucoseProcessingSettings> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateAsync(cancellationToken);
        var row = await db.GlucoseProcessingSettings.AsNoTracking()
            .Select(s => new { s.PreferredProcessing, s.SourceDefaults })
            .FirstOrDefaultAsync(cancellationToken);

        return row is null
            ? GlucoseProcessingSettings.Unset
            : new GlucoseProcessingSettings(
                EnumNames.TryParseDefined<GlucoseProcessing>(row.PreferredProcessing, out var preferred) ? preferred : null,
                Rules(row.SourceDefaults));
    }

    /// <inheritdoc />
    public Task SavePreferredAsync(GlucoseProcessing? preferred, CancellationToken cancellationToken = default) =>
        SaveAsync(row => row.PreferredProcessing = preferred?.ToString(), cancellationToken);

    /// <inheritdoc />
    public Task SaveSourceDefaultsAsync(
        IReadOnlyList<GlucoseProcessingSourceDefault> sourceDefaults, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(sourceDefaults, Json);
        return SaveAsync(row => row.SourceDefaults = json, cancellationToken);
    }

    private async Task SaveAsync(Action<GlucoseProcessingSettingsEntity> change, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateAsync(cancellationToken);
        await db.ExecuteInTransactionAsync(
            async token =>
            {
                // A row nobody has saved yet has nothing to lock, so two first saves would both insert.
                await db.LockForTransactionAsync(SaveLockClass, db.TenantId, token);

                var row = await db.GlucoseProcessingSettings.FirstOrDefaultAsync(token);
                if (row == null)
                {
                    row = new GlucoseProcessingSettingsEntity { TenantId = db.TenantId };
                    db.GlucoseProcessingSettings.Add(row);
                }

                change(row);
                await db.SaveChangesAsync(token);
            },
            cancellationToken);
    }

    /// <summary>
    /// The rules of <paramref name="json"/>. While these settings were rows of the v3 collection a client could store any
    /// list there, and the move out of it kept the list as it was.
    /// </summary>
    private List<GlucoseProcessingSourceDefault> Rules(string json)
    {
        List<GlucoseProcessingSourceDefault?> stored;
        try
        {
            stored = JsonSerializer.Deserialize<List<GlucoseProcessingSourceDefault?>>(json, Json) ?? [];
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "The stored glucose processing rules cannot be read and count as unset");
            return [];
        }

        // The converter reads any integer, so a rule can hold a processing that does not exist.
        var rules = stored.OfType<GlucoseProcessingSourceDefault>()
            .Where(rule => rule is { Match: not null, Field: not null } && Enum.IsDefined(rule.Processing))
            .ToList();
        if (rules.Count < stored.Count)
            logger.LogWarning("{Count} stored glucose processing rules cannot be read and are left out", stored.Count - rules.Count);
        if (rules.Count <= GlucoseProcessingSettings.MaxSourceDefaults)
            return rules;

        logger.LogWarning(
            "{Count} glucose processing rules are stored, and the first {Limit} apply",
            rules.Count, GlucoseProcessingSettings.MaxSourceDefaults);
        return rules.GetRange(0, GlucoseProcessingSettings.MaxSourceDefaults);
    }
}
