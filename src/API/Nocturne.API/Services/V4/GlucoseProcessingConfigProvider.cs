using System.Text.Json;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Reads glucose processing preferences and source-default rules from the settings repository.
/// </summary>
/// <remarks>
/// Scoped, and each value is read once per scope and tenant: the resolver asks for them once per
/// reading, so a batch of readings would otherwise re-read the same two settings rows for every
/// reading in it. Keyed by tenant because a scope can switch tenants, as DevAdmin's sync-all does.
/// </remarks>
/// <seealso cref="IGlucoseProcessingConfigProvider"/>
/// <seealso cref="GlucoseProcessingResolver"/>
public class GlucoseProcessingConfigProvider(
    ISettingsRepository settingsRepository,
    ITenantAccessor tenantAccessor,
    ILogger<GlucoseProcessingConfigProvider> logger)
    : IGlucoseProcessingConfigProvider
{
    private const string PreferenceKey = "preferredGlucoseProcessing";
    private const string SourceDefaultsKey = "glucoseProcessingSourceDefaults";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly Dictionary<Guid, GlucoseProcessing?> _preferred = [];
    private readonly Dictionary<Guid, List<GlucoseProcessingSourceDefault>> _sourceDefaults = [];

    public async Task<GlucoseProcessing?> GetPreferredProcessingAsync(CancellationToken ct = default)
    {
        if (_preferred.TryGetValue(tenantAccessor.TenantId, out var cached))
            return cached;

        var value = await ReadAsync<GlucoseProcessing?>(
            PreferenceKey,
            text => EnumNames.TryParseDefined<GlucoseProcessing>(text.Trim('"'), out var gp)
                ? gp
                : throw new JsonException("The value names no glucose processing."),
            ct);
        _preferred[tenantAccessor.TenantId] = value;
        return value;
    }

    public async Task<List<GlucoseProcessingSourceDefault>> GetSourceDefaultsAsync(CancellationToken ct = default)
    {
        if (_sourceDefaults.TryGetValue(tenantAccessor.TenantId, out var cached))
            return [.. cached];

        var defaults = await ReadAsync(
            SourceDefaultsKey,
            text => JsonSerializer.Deserialize<List<GlucoseProcessingSourceDefault>>(text, JsonOptions),
            ct) ?? [];
        // The converter reads any integer, so a stored rule can hold a processing that does not exist.
        if (defaults.RemoveAll(rule => rule is not null && !Enum.IsDefined(rule.Processing)) is > 0 and var dropped)
            logger.LogWarning("{Count} rules of the setting {SettingKey} name no processing and are left out", dropped, SourceDefaultsKey);
        _sourceDefaults[tenantAccessor.TenantId] = defaults;
        return [.. defaults];
    }

    /// <summary>
    /// The setting's value, whether it is stored as JSON or as a string that holds it. One that cannot be
    /// read counts as unset, because glucose uploads read these settings and must not be refused for them.
    /// </summary>
    private async Task<T?> ReadAsync<T>(string key, Func<string, T?> parse, CancellationToken ct)
    {
        var setting = await settingsRepository.GetSettingsByKeyAsync(key, ct);
        try
        {
            var text = KeptField.AnyKindAsText(setting?.Value);
            return string.IsNullOrWhiteSpace(text) ? default : parse(text);
        }
        // A JSON string with half a surrogate pair throws InvalidOperationException.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            logger.LogWarning(ex, "The setting {SettingKey} cannot be read and counts as unset", key);
            return default;
        }
    }

    public async Task SetPreferredProcessingAsync(GlucoseProcessing? processing, CancellationToken ct = default)
    {
        var existing = await settingsRepository.GetSettingsByKeyAsync(PreferenceKey, ct);
        var value = processing?.ToString();

        if (existing is not null)
        {
            existing.Value = value;
            await settingsRepository.UpdateSettingsAsync(existing.Id!, existing, ct);
        }
        else if (value is not null)
        {
            await settingsRepository.CreateSettingsAsync(
            [
                new Settings { Key = PreferenceKey, Value = value, IsActive = true }
            ], ct);
        }

        _preferred[tenantAccessor.TenantId] = processing;
    }

    public async Task SetSourceDefaultsAsync(List<GlucoseProcessingSourceDefault> defaults, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(defaults, JsonOptions);
        var existing = await settingsRepository.GetSettingsByKeyAsync(SourceDefaultsKey, ct);

        if (existing is not null)
        {
            existing.Value = json;
            await settingsRepository.UpdateSettingsAsync(existing.Id!, existing, ct);
        }
        else
        {
            await settingsRepository.CreateSettingsAsync(
            [
                new Settings { Key = SourceDefaultsKey, Value = json, IsActive = true }
            ], ct);
        }

        _sourceDefaults[tenantAccessor.TenantId] = [.. defaults];
    }
}
