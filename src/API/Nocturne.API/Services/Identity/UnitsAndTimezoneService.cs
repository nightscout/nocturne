using Nocturne.Infrastructure.Outbound;
using System.Text.Json;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Migration;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Cache.Abstractions;

namespace Nocturne.API.Services.Identity;

/// <summary>
/// The glucose units and timezone onboarding asks the owner to confirm, and the stores one answer
/// seeds.
/// </summary>
/// <remarks>
/// One units answer sets the owner's own display units and the tenant default
/// (<see cref="ITenantService.GetDefaultGlucoseUnitsAsync"/>), which a member who has never chosen
/// their own reads until they do (the session carries it beside their own preferences). The
/// legacy <see cref="DisplaySettings.Units"/> is not that default: it held "mg/dl" for every
/// tenant that ever saved its features, chosen or not. Therapy settings are entered in the
/// editor's display units, so the owner's display units are also the unit the owner enters them
/// in; a profile's stored
/// <c>TherapySettings.Units</c> is never rewritten, because it says what its numbers mean. The
/// timezone is the patient's (<c>PatientRecord.Timezone</c>).
/// </remarks>
public interface IUnitsAndTimezoneService
{
    /// <summary>
    /// The answer to pre-fill. Units come from the Nightscout instance's display units when
    /// <paramref name="readNightscout"/> reads them, then from the owner's saved display units,
    /// then from <paramref name="locale"/>. The timezone comes from the Nightscout profile, then
    /// from the patient record; null leaves it to the browser.
    /// </summary>
    Task<UnitsAndTimezoneDto> GetAsync(
        Guid ownerSubjectId, string? locale, bool readNightscout, CancellationToken ct = default);

    /// <summary>Saves the answer. <paramref name="glucoseUnits"/> is "mg/dl" or "mmol".</summary>
    Task<UnitsAndTimezoneDto> SetAsync(
        Guid tenantId, Guid ownerSubjectId, string glucoseUnits, string timezone, CancellationToken ct = default);
}

/// <param name="GlucoseUnits">"mg/dl" or "mmol".</param>
/// <param name="Timezone">IANA timezone, or null when none is known yet.</param>
/// <param name="Nightscout">What the saved Nightscout instance says, when it was asked and answered.</param>
/// <param name="NightscoutUnavailable">A saved Nightscout instance was asked and could not be read.</param>
public record UnitsAndTimezoneDto(
    string GlucoseUnits,
    string? Timezone,
    NightscoutDisplaySettings? Nightscout = null,
    bool NightscoutUnavailable = false);

/// <inheritdoc />
public class UnitsAndTimezoneService(
    ISubjectRepository subjects,
    ITenantService tenants,
    IPatientRecordRepository patientRecords,
    IConnectorConfigurationService connectorConfigurations,
    IMigrationJobService migrations,
    ICacheService cache,
    CacheFlights flights,
    ILogger<UnitsAndTimezoneService> logger) : IUnitsAndTimezoneService
{
    /// <summary>The connector onboarding saves a Nightscout instance under.</summary>
    public const string NightscoutConnector = "nightscout";

    public async Task<UnitsAndTimezoneDto> GetAsync(
        Guid ownerSubjectId, string? locale, bool readNightscout, CancellationToken ct = default)
    {
        var (nightscout, unavailable) = readNightscout ? await ReadNightscoutAsync(ct) : (null, false);

        var preferences = (await subjects.GetAsync(ownerSubjectId, ct))?.Preferences;
        var record = await patientRecords.GetAsync(ct);

        return new UnitsAndTimezoneDto(
            nightscout?.DisplayUnits
                ?? UserDisplayPreferences.Deserialize(preferences).GlucoseUnits
                ?? GlucoseUnitDefaults.ForLocale(locale),
            nightscout?.ProfileTimezone ?? record?.Timezone,
            nightscout,
            unavailable);
    }

    public async Task<UnitsAndTimezoneDto> SetAsync(
        Guid tenantId, Guid ownerSubjectId, string glucoseUnits, string timezone, CancellationToken ct = default)
    {
        var stored = await subjects.GetAsync(ownerSubjectId, ct)
            ?? throw new InvalidOperationException($"Subject {ownerSubjectId} not found.");
        var preferences = UserDisplayPreferences.Deserialize(stored.Preferences);
        preferences.GlucoseUnits = glucoseUnits;
        await subjects.UpdateAsync(ownerSubjectId, new SubjectEdit(Preferences: preferences.Serialize()), ct);

        await tenants.SetDefaultGlucoseUnitsAsync(tenantId, glucoseUnits, ct);
        await flights.RemoveByPatternAsync(cache, StatusService.SystemStatusCacheKey(tenantId.ToString()) + "*", ct);

        var record = await patientRecords.GetOrCreateAsync(ct);
        record.Timezone = timezone;
        await patientRecords.UpdateAsync(record, WriteOrigin.Live, ct);

        return new UnitsAndTimezoneDto(glucoseUnits, timezone);
    }

    private async Task<(NightscoutDisplaySettings?, bool Unavailable)> ReadNightscoutAsync(CancellationToken ct)
    {
        var source = await NightscoutConnectorSource.ReadAsync(connectorConfigurations, NightscoutConnector, ct);
        if (string.IsNullOrEmpty(source?.Url))
            return (null, false);

        using var reach = PrivateAddressPermit.Enter(source.ApprovedOrigins);
        try
        {
            return (await migrations.ReadDisplaySettingsAsync(source.Url, source.ApiSecret, ct), false);
        }
        catch (Exception ex) when (ex is MigrationSourceException or JsonException)
        {
            logger.LogWarning(ex, "Could not read the saved Nightscout instance's display settings");
            return (null, true);
        }
    }
}
