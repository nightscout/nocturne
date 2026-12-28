using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The tenant's <see cref="GlucoseProcessingSettings"/>, read once per scope and tenant.
/// </summary>
/// <remarks>
/// The resolver asks for them once per reading, so a batch of readings would otherwise read the same row for every
/// reading in it. Keyed by tenant because a scope can switch tenants, as DevAdmin's sync-all does.
/// </remarks>
/// <seealso cref="IGlucoseProcessingConfigProvider"/>
/// <seealso cref="GlucoseProcessingResolver"/>
public class GlucoseProcessingConfigProvider(
    IGlucoseProcessingSettingsRepository repository,
    ITenantAccessor tenantAccessor)
    : IGlucoseProcessingConfigProvider
{
    private readonly Dictionary<Guid, GlucoseProcessingSettings> _settings = [];

    public async Task<GlucoseProcessing?> GetPreferredProcessingAsync(CancellationToken ct = default) =>
        (await GetAsync(ct)).Preferred;

    public async Task<List<GlucoseProcessingSourceDefault>> GetSourceDefaultsAsync(CancellationToken ct = default) =>
        [.. (await GetAsync(ct)).SourceDefaults];

    public async Task SetPreferredProcessingAsync(GlucoseProcessing? processing, CancellationToken ct = default)
    {
        await repository.SavePreferredAsync(processing, ct);
        _settings.Remove(tenantAccessor.TenantId);
    }

    public async Task SetSourceDefaultsAsync(List<GlucoseProcessingSourceDefault> defaults, CancellationToken ct = default)
    {
        await repository.SaveSourceDefaultsAsync(defaults, ct);
        _settings.Remove(tenantAccessor.TenantId);
    }

    private async Task<GlucoseProcessingSettings> GetAsync(CancellationToken ct)
    {
        if (!_settings.TryGetValue(tenantAccessor.TenantId, out var settings))
            _settings[tenantAccessor.TenantId] = settings = await repository.GetAsync(ct);
        return settings;
    }
}
