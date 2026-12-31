using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Mappers;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.CareLink.Utilities;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.CareLink.Services;

/// <summary>
///     Connector service for Medtronic CareLink data.
///     Supports both patient and care-partner roles, tries BLE/SIMPLERA monitor path
///     before falling back to the legacy connect endpoint.
/// </summary>
public class CareLinkConnectorService
    : TokenConnectorService<CareLinkConnectorConfiguration, CareLinkAuthTokenProvider>
{
    private readonly IConnectorConfigurationService _configService;
    private readonly ITimezoneTimelineService? _timezoneTimelineService;
    private readonly ITherapySettingsResolver? _therapySettings;
    private readonly IPatientRecordRepository? _patientRecords;
    private readonly CareLinkSensorGlucoseMapper _sgMapper;

    private string? _cachedBleVersion;
    private TokenSession? _session;

    public CareLinkConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<CareLinkConnectorConfiguration> serverResolver,
        CareLinkAuthTokenProvider tokenProvider,
        [FromKeyedServices(ConnectorServiceKeys.Configuration)] IConnectorConfigurationService configService,
        ILogger<CareLinkConnectorService> logger,
        IRetryDelayStrategy retryDelayStrategy,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null,
        ITimezoneTimelineService? timezoneTimelineService = null,
        ITherapySettingsResolver? therapySettings = null,
        IPatientRecordRepository? patientRecords = null
    )
        : base(httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, timeProvider, publisher)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _timezoneTimelineService = timezoneTimelineService;
        _therapySettings = therapySettings;
        _patientRecords = patientRecords;
        _sgMapper = new CareLinkSensorGlucoseMapper(logger);
    }

    public override string ServiceName => ServiceNames.CareLinkConnector;

    /// <inheritdoc />
    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request,
        CareLinkConnectorConfiguration config,
        TokenSession session,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult { Success = true };

        // Held for per-request use; never mutate DefaultRequestHeaders
        _session = session;
        TrackSuccessfulRequest();

        var userInfo = await FetchUserInfoAsync(config, cancellationToken);
        var isCarePartner = HasRole(userInfo, CareLinkConstants.CarePartnerRole);
        if (userInfo is null || !isCarePartner && !HasRole(userInfo, CareLinkConstants.PatientRole))
        {
            _logger.LogError(
                "[{ConnectorSource}] CareLink did not say that the account is a patient or a care partner (role: {Role})",
                ConnectorSource, userInfo?.Role ?? "none");
            RecordFetchFailure(result, "CareLink did not say that the account is a patient or a care partner", RequestFailure);
            return result;
        }

        if (!isCarePartner && !IsPatientThemself(config, userInfo))
        {
            _logger.LogError(
                "[{ConnectorSource}] The CareLink account belongs to a patient who is not the configured one",
                ConnectorSource);
            RecordFetchFailure(
                result, "The CareLink account is not that of the configured patient", ConnectorSyncReason.PatientNotFound);
            return result;
        }

        var data = await TryFetchDataAsync(config, userInfo, isCarePartner, result, cancellationToken);
        if (data == null)
        {
            return result;
        }

        // Seed the tenant timezone timeline from the pump's reported zone (idempotent; first sync only).
        await ConfigureCareLinkTimezoneAsync(data, cancellationToken);

        var activeTypes = ResolveActiveTypes(request, config);
        var firstSeen = await RememberLastUploadAsync(data, cancellationToken);

        var pumpOffset = await ResolvePumpOffsetAsync(data, result, cancellationToken);

        if (pumpOffset is { Ms: var ms })
        {
            await PublishSensorGlucoseStepAsync(data, ms, firstSeen, config, activeTypes, result, cancellationToken);
            await PublishDeviceStatusStepAsync(data, ms, config, activeTypes, result, cancellationToken);
            await PublishAlarmStepAsync(data, ms, config, activeTypes, result, cancellationToken);
        }
        await PublishLevelRiseStepAsync(CareLinkLevelRise.Reservoir, data, config, activeTypes, result, cancellationToken);
        await PublishLevelRiseStepAsync(CareLinkLevelRise.PumpBattery, data, config, activeTypes, result, cancellationToken);
        if (pumpOffset is not null)
            await PublishTreatmentsStepAsync(data, pumpOffset, config, activeTypes, result, cancellationToken);

        return result;
    }

    /// <summary>
    ///     Resolves the offset the sync reads pump times with, and logs how it was found. Null when
    ///     neither the payload's two times nor the tenant's time zone gives one: the records that
    ///     carry a pump time are then not published, since any offset would be a guess, and the run
    ///     fails with the reason so the tenant's connector does not read as healthy.
    /// </summary>
    private async Task<CareLinkPumpOffset?> ResolvePumpOffsetAsync(
        CareLinkData data, SyncResult result, CancellationToken ct)
    {
        var hasServerTime = CareLinkPumpOffset.HasServerTime(data.CurrentServerTime);
        var pumpTimeReads = UploaderTimestamp.TryParse(data.MedicalDeviceTime, out _);
        var missing = hasServerTime ? "pump time that reads" : "server time";

        (TenantZone? Zone, bool ReadFailed) tenantZone = (null, false);
        if (hasServerTime != pumpTimeReads)
            tenantZone = await ReadTenantZoneAsync(ct);

        var offset = CareLinkPumpOffset.Resolve(data.MedicalDeviceTime, data.CurrentServerTime, tenantZone.Zone);
        if (offset is null)
        {
            var reason = !hasServerTime && !pumpTimeReads
                ? "its pump time does not read"
                : tenantZone.ReadFailed
                    ? "the tenant's time zone could not be read"
                    : "the tenant has no time zone for that time";
            _logger.LogWarning(
                "[{ConnectorSource}] The CareLink payload has no {Missing} and {Reason}; skipping the records that carry a pump time",
                ConnectorSource, missing, reason);
            result.Success = false;
            result.Errors.Add($"The CareLink payload has no {missing} and {reason}, so the records that carry a pump time were not stored");
            return null;
        }

        _logger.LogDebug(
            "[{ConnectorSource}] Pump offset {OffsetMinutes} min from {OffsetSource}; quarter-hour rounding residual {ResidualMinutes} min; pumpCommunicationState {PumpCommunicationState}",
            ConnectorSource, offset.Ms / 60_000, offset.Source, offset.ResidualMinutes, data.PumpCommunicationState);
        if (offset.Source is CareLinkPumpOffsetSource.TenantZone)
            _logger.LogWarning(
                "[{ConnectorSource}] The CareLink payload has no {Missing}; its pump times were read with the tenant's time zone",
                ConnectorSource, missing);
        return offset;
    }

    /// <summary>
    ///     Keeps the pump's last upload where the connection list finds it, and returns what an earlier sync kept
    ///     of the same one. A payload that names no upload, or comes from a Guardian sensor with no pump,
    ///     clears it, since the one kept may be another patient's.
    /// </summary>
    private async Task<ConnectorLastUpload?> RememberLastUploadAsync(CareLinkData data, CancellationToken ct)
    {
        var (wasRead, kept) = await ReadStateBestEffortAsync<(bool, ConnectorLastUpload?)>(
            "read the last pump upload",
            (false, null),
            async () => (true, await VendorStateAsync<ConnectorLastUpload>(ConnectorLastUpload.VendorStateKey, ct)),
            ct);
        if (!wasRead)
            return null;

        var hasServerTime = CareLinkPumpOffset.HasServerTime(data.CurrentServerTime);
        var current = new ConnectorLastUpload(
            data.LastMedicalDeviceDataUpdateServerTime,
            hasServerTime ? data.CurrentServerTime : null,
            data.MedicalDeviceTime);
        if (current.UploadedAt is null || data.IsGuardian)
            current = null;
        if (kept?.UploadedAtMills == current?.UploadedAtMills
            && (kept?.SeenAtMills is not null || current?.SeenAtMills is null))
            return kept;

        await WriteStateBestEffortAsync(
            "record the last pump upload",
            () => SetVendorStateAsync(ConnectorLastUpload.VendorStateKey, current, ct),
            ct);
        return null;
    }

    /// <summary>
    ///     The tenant's zone history and profile zone. A read that fails gives no zone, so the sync skips
    ///     the records that carry a pump time rather than guess one.
    /// </summary>
    private async Task<(TenantZone? Zone, bool ReadFailed)> ReadTenantZoneAsync(CancellationToken ct)
    {
        try
        {
            return (await TenantZone.ReadAsync(_timezoneTimelineService, _therapySettings, ct), false);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogWarning(ex, "[{ConnectorSource}] Failed to read the tenant time zone", ConnectorSource);
            return (null, true);
        }
    }

    /// <summary>
    ///     Fetches the authenticated CareLink user, whose role decides whose data the endpoints that
    ///     name no patient answer with. Returns null on any failure but a refused request
    ///     (<see cref="ConnectorFaults.IsFinalRefusal"/>), with the cause noted; the run then stops.
    /// </summary>
    private async Task<CareLinkUserInfo?> FetchUserInfoAsync(
        CareLinkConnectorConfiguration config, CancellationToken cancellationToken)
    {
        try
        {
            var host = GetServerHost(config);
            var response = await AuthenticatedGetAsync(
                $"https://{host}{CareLinkConstants.Endpoints.UsersMe}",
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                NoteRequestFailure(ConnectorFaults.ReasonOf(response.StatusCode));
                return null;
            }

            var user = await DeserializeResponseAsync<CareLinkUserInfo>(response, cancellationToken);
            if (!HasRole(user, CareLinkConstants.PatientRole) && !HasRole(user, CareLinkConstants.CarePartnerRole))
                NoteRequestFailure(ConnectorSyncReason.AnswerUnreadable);
            return user;
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogWarning(ex, "[{ConnectorSource}] Failed to fetch user info", ConnectorSource);
            NoteRequestFailure(ConnectorFaults.ReasonOf(ex));
        }

        return null;
    }

    /// <summary>Whether the account has <paramref name="role"/> or a regional form of it, such as <c>PATIENT_OUS</c>.</summary>
    private static bool HasRole(CareLinkUserInfo? user, string role) =>
        user?.Role?.Trim().StartsWith(role, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    ///     Whether the configured patient, if any, is the patient who signed in. A patient's account reads
    ///     only its own data, whoever is configured. Only what CareLink answered counts: the username setting
    ///     may be newer than the stored sign-in.
    /// </summary>
    private static bool IsPatientThemself(CareLinkConnectorConfiguration config, CareLinkUserInfo user) =>
        string.IsNullOrWhiteSpace(config.PatientId)
        || new[] { user.Id, user.AccountId?.ToString(CultureInfo.InvariantCulture), user.Username }
            .Any(own => LinkedPerson.IsSame(own, config.PatientId));

    /// <summary>
    ///     Fetches CareLink data for the resolved role, recording a failure on <paramref name="result"/>
    ///     and returning null when no endpoint yields a payload. A working account always returns one,
    ///     even with no current readings, so an absent payload means every path failed.
    /// </summary>
    private async Task<CareLinkData?> TryFetchDataAsync(
        CareLinkConnectorConfiguration config,
        CareLinkUserInfo? userInfo,
        bool isCarePartner,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        var data = isCarePartner
            ? await FetchAsCarePartnerAsync(config, cancellationToken)
            : await FetchAsPatientAsync(config, userInfo, cancellationToken);

        if (data == null)
        {
            // Reporting success here would mark the connector healthy while nothing reaches the
            // tenant — the state the CareLink connector sat in when every endpoint was failing.
            _logger.LogError(
                "[{ConnectorSource}] No data returned from any CareLink endpoint", ConnectorSource);
            RecordFetchFailure(result, "No data returned from any CareLink endpoint", RequestFailure);
        }
        else if (data.PatientData is not null)
        {
            // See CareLinkData.PatientData for why this payload cannot be read.
            _logger.LogError(
                "[{ConnectorSource}] CareLink answered in its newer patientData format, which this version cannot read",
                ConnectorSource);
            RecordFetchFailure(
                result,
                "CareLink sent its newer data format (patientData), which this version cannot read",
                ConnectorSyncReason.AnswerUnreadable);
            return null;
        }

        return data;
    }

    /// <summary>
    ///     Publishes sensor glucose. The readings of a silent pump that cannot be dated
    ///     (<see cref="CareLinkPumpSilence"/>) are counted as unreadable.
    /// </summary>
    private async Task PublishSensorGlucoseStepAsync(
        CareLinkData data,
        double pumpOffsetMs,
        ConnectorLastUpload? firstSeen,
        CareLinkConnectorConfiguration config,
        HashSet<SyncDataType> activeTypes,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        if (!activeTypes.Contains(SyncDataType.Glucose))
            return;

        try
        {
            var undated = new List<DateTime>();
            var silentSince = CareLinkPumpSilence.SilentSince(data, Clock.GetUtcNow());
            var readings = _sgMapper.Map(data, pumpOffsetMs, silentSince, firstSeen, undated);
            if (undated.Count > 0)
            {
                // Most are stored from before the silence, and the connection list shows the last upload.
                Unread.CountedOnly += undated.Count;
                _logger.LogWarning(
                    "[{ConnectorSource}] Left out {Count} readings: the pump time stood still since the last pump upload at {LastUpload:o}, so it cannot date them",
                    ConnectorSource, undated.Count, silentSince);
            }

            await PublishRecordTypeAsync(result, activeTypes, readings, config, cancellationToken);
        }
        catch (HttpRequestException ex) when (!ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogError(ex, "[{ConnectorSource}] Error publishing SensorGlucose", ConnectorSource);
            RecordError(result, ex, $"SensorGlucose error: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "[{ConnectorSource}] Error publishing SensorGlucose", ConnectorSource);
            RecordError(result, ex, $"SensorGlucose error: {ex.Message}");
        }
    }

    private async Task PublishDeviceStatusStepAsync(
        CareLinkData data,
        double pumpOffsetMs,
        CareLinkConnectorConfiguration config,
        HashSet<SyncDataType> activeTypes,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        // Gated here as well as in the shared path, so a switched-off type is not mapped at all.
        if (!activeTypes.Contains(SyncDataType.DeviceStatus))
            return;

        try
        {
            List<Nocturne.Core.Models.DeviceStatus> deviceStatuses =
                CareLinkDeviceStatusMapper.Map(data, pumpOffsetMs) is { } deviceStatus ? [deviceStatus] : [];

            await PublishRecordTypeAsync(result, activeTypes,
                deviceStatuses, config, cancellationToken);
        }
        catch (HttpRequestException ex) when (!ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogError(ex, "[{ConnectorSource}] Error publishing DeviceStatus", ConnectorSource);
            RecordError(result, ex, $"DeviceStatus error: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "[{ConnectorSource}] Error publishing DeviceStatus", ConnectorSource);
            RecordError(result, ex, $"DeviceStatus error: {ex.Message}");
        }
    }

    /// <summary>
    ///     Publishes the latest alarm as a SystemEvent on every sync; the store upserts it by its legacy
    ///     id (the alarm code and time), so a repeat offer updates the one row. A transport exception is
    ///     only logged, matching the pre-existing policy for this step.
    ///     System events gate and count under <see cref="SyncDataType.DeviceEvents"/>.
    /// </summary>
    private async Task PublishAlarmStepAsync(
        CareLinkData data,
        double pumpOffsetMs,
        CareLinkConnectorConfiguration config,
        HashSet<SyncDataType> activeTypes,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        if (data.LastAlarm == null)
            return;

        try
        {
            var systemEvent = CareLinkSystemEventMapper.Map(data.LastAlarm, pumpOffsetMs);
            if (systemEvent != null)
                await PublishRecordTypeAsync(result, activeTypes,
                    [systemEvent], config, cancellationToken,
                    context: "from the last alarm");
        }
        catch (HttpRequestException ex) when (!ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogWarning(ex, "[{ConnectorSource}] Error publishing alarm event", ConnectorSource);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "[{ConnectorSource}] Error publishing alarm event", ConnectorSource);
        }
    }

    /// <summary>
    ///     Publishes the change <paramref name="rise"/> reads (<see cref="CareLinkLevelRise"/>) when the
    ///     level rose since the last pump upload the connector remembers, then remembers this one.
    ///     Without a state store there is no earlier reading and nothing is published.
    /// </summary>
    /// <remarks>
    ///     The remembered reading moves on only once the change it shows has reached the tenant, and
    ///     not at all when it could not be read: writing then would put the new level over the one
    ///     the rise is measured from. The change is written as live whatever the source has stored,
    ///     because it is always a current one and a backfill write starts no tracker.
    /// </remarks>
    private async Task PublishLevelRiseStepAsync(
        CareLinkLevelRise rise,
        CareLinkData data,
        CareLinkConnectorConfiguration config,
        HashSet<SyncDataType> activeTypes,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        if (!activeTypes.Contains(SyncDataType.DeviceEvents))
            return;

        if (rise.Read(data) is not { } current)
            return;

        var (wasRead, previous) = await ReadStateBestEffortAsync<(bool, CareLinkLevelReading?)>(
            $"read the last {rise.Consumable} level; recording no {rise.Consumable} change",
            (false, null),
            async () => (true, await VendorStateAsync<CareLinkLevelReading>(rise.StateKey, cancellationToken)),
            cancellationToken);

        if (!wasRead || !rise.IsNewer(previous, current))
            return;

        if (rise.Map(previous, current, data.MedicalDeviceFamily) is { } change)
        {
            _logger.LogInformation(
                "[{ConnectorSource}] The {Consumable} level rose from {Before} to {After} {Unit}; recording a {EventType}",
                ConnectorSource, rise.Consumable, previous!.LastLevelAboveZero, current.Level, rise.Unit, change.EventType);

            try
            {
                var published = await PublishRecordTypeAsync(result, activeTypes,
                    new List<Nocturne.Core.Models.V4.DeviceEvent> { change }, config, cancellationToken,
                    context: $"from a rise in the {rise.Consumable} level",
                    origin: WriteOrigin.Live);
                if (!published)
                    return;
            }
            catch (HttpRequestException ex) when (!ConnectorFaults.IsFinalRefusal(ex))
            {
                FailLevelRise(rise, ex, result);
                return;
            }
            catch (InvalidOperationException ex)
            {
                FailLevelRise(rise, ex, result);
                return;
            }
        }

        if (rise.Next(previous, current) is { } next)
            await WriteStateBestEffortAsync(
                $"record the {rise.Consumable} level",
                () => SetVendorStateAsync(rise.StateKey, next, cancellationToken),
                cancellationToken);
    }

    private void FailLevelRise(CareLinkLevelRise rise, Exception ex, SyncResult result)
    {
        _logger.LogError(ex, "[{ConnectorSource}] Error publishing the {Consumable} change", ConnectorSource, rise.Consumable);
        RecordError(result, ex, $"{char.ToUpperInvariant(rise.Consumable[0])}{rise.Consumable[1..]} change error: {ex.Message}");
    }

    /// <summary>
    ///     Publishes treatments (boluses, carbs, temp basals) plus notification events from the
    ///     periodic payload.
    /// </summary>
    /// <remarks>
    ///     A temp basal's id holds its corrected start. Read with the tenant's zone, that start moves when the
    ///     tenant edits the zone, so a stored span missing from the batch may be one the batch holds under
    ///     another id, and none is deleted.
    /// </remarks>
    private async Task PublishTreatmentsStepAsync(
        CareLinkData data,
        CareLinkPumpOffset pumpOffset,
        CareLinkConnectorConfiguration config,
        HashSet<SyncDataType> activeTypes,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        var pumpOffsetMs = pumpOffset.Ms;
        try
        {
            var served = new List<FeedRecord>();
            var boluses = CareLinkTreatmentMapper.MapBoluses(data, pumpOffsetMs, served);
            if (activeTypes.Contains(SyncDataType.Boluses)
                && Unread.Take(UnreadRecordKind.Insulin, served) is > 0 and var withoutAmount)
                _logger.LogWarning(
                    "[{ConnectorSource}] Left out {Count} boluses with no delivered amount or time",
                    ConnectorSource, withoutAmount);

            await PublishRecordTypeAsync(result, activeTypes, boluses, config, cancellationToken);

            await PublishRecordTypeAsync(result, activeTypes,
                CareLinkTreatmentMapper.MapCarbIntakes(data, pumpOffsetMs), config, cancellationToken);

            var servedBasals = new List<FeedRecord>();
            var tempBasals = CareLinkTreatmentMapper.MapTempBasals(data, pumpOffsetMs, servedBasals);
            if (activeTypes.Contains(SyncDataType.TempBasals)
                && Unread.Take(UnreadRecordKind.Insulin, servedBasals) is > 0 and var unreadBasals)
                _logger.LogWarning(
                    "[{ConnectorSource}] Left out {Count} automatic basal deliveries with no amount or time",
                    ConnectorSource, unreadBasals);

            await PublishRecordTypeAsync(result, activeTypes, tempBasals, config, cancellationToken,
                publish: Recorrecting || pumpOffset.Source is CareLinkPumpOffsetSource.ServerTime
                    ? null
                    : (publisher, spans, source, origin, token) =>
                        publisher.Treatments.PublishTempBasalsAsync(spans, source, origin, token, reconcile: false));

            await PublishRecordTypeAsync(result, activeTypes,
                CareLinkSystemEventMapper.MapNotifications(data.NotificationHistory, pumpOffsetMs),
                config, cancellationToken,
                context: "from notification history");
        }
        catch (HttpRequestException ex) when (!ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogError(ex, "[{ConnectorSource}] Error publishing treatments", ConnectorSource);
            RecordError(result, ex, $"Treatment error: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "[{ConnectorSource}] Error publishing treatments", ConnectorSource);
            RecordError(result, ex, $"Treatment error: {ex.Message}");
        }
    }

    /// <summary>
    ///     Seeds the tenant timezone timeline origin (<see cref="CareLinkTimezoneResolver.Resolve"/>).
    ///     Idempotent — <see cref="ITimezoneTimelineService.EnsureOriginAsync"/> only seeds when the
    ///     tenant has no timeline yet. Unresolved or UTC zones are skipped (never stored). Never fails
    ///     the sync.
    /// </summary>
    private async Task ConfigureCareLinkTimezoneAsync(CareLinkData data, CancellationToken ct)
    {
        if (_timezoneTimelineService is null)
            return;

        try
        {
            var pumpOffset = CareLinkPumpOffset.Resolve(data.MedicalDeviceTime, data.CurrentServerTime, tenantZone: null);
            // Not the therapy settings: they fall back to the zone of an uploaded profile, which no person chose.
            var setupZone = _patientRecords is null ? null : (await _patientRecords.GetAsync(ct))?.Timezone;
            var origin = CareLinkTimezoneResolver.Resolve(
                data.ClientTimeZoneName,
                setupZone,
                pumpOffset?.Ms,
                CareLinkPumpOffset.HasServerTime(data.CurrentServerTime)
                    ? data.CurrentServerTime
                    : Clock.GetUtcNow().ToUnixTimeMilliseconds());
            if (origin is null)
            {
                if (!string.IsNullOrWhiteSpace(data.ClientTimeZoneName))
                    _logger.LogDebug("[{ConnectorSource}] Could not resolve CareLink timezone '{Timezone}'; skipping timeline seed",
                        ConnectorSource, data.ClientTimeZoneName);
                return;
            }

            var seeded = origin.Alternative is null
                ? await _timezoneTimelineService.EnsureOriginAsync(origin.Id, ct)
                : await _timezoneTimelineService.EnsureGuessedOriginAsync(origin.Id, origin.Alternative, ct);
            if (seeded)
                _logger.LogInformation("[{ConnectorSource}] Seeded timezone timeline origin: {Zone}", ConnectorSource, origin.Id);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            // Never fail a sync over timeline setup.
            _logger.LogWarning(ex, "[{ConnectorSource}] Failed to configure timezone timeline", ConnectorSource);
        }
    }

    /// <summary>
    ///     Fetches data as the authenticated patient.
    ///     Tries the monitor endpoint first; if device is BLE/SIMPLERA, fetches via the BLE periodic endpoint.
    ///     Falls back to the legacy connect endpoint on failure.
    /// </summary>
    private async Task<CareLinkData?> FetchAsPatientAsync(
        CareLinkConnectorConfiguration config,
        CareLinkUserInfo? userInfo,
        CancellationToken ct)
    {
        var host = GetServerHost(config);

        // If the monitor endpoint returns inline readings, use them directly.
        var monitorData = await TryGetMonitorDataAsync(host, ct);
        if (HasReadings(monitorData))
            return monitorData;

        // Modern Medtronic pumps (NGP/BLE/SIMPLERA) serve sensor data only via the country-settings
        // periodic endpoint; the monitor and legacy connect endpoints return empty for them.
        var periodic = await FetchViaPeriodicEndpointAsync(host, config, role: "patient", patientId: userInfo?.Id, ct);
        if (periodic != null)
            return periodic;

        // Legacy connect fallback for older devices.
        return await FetchViaConnectEndpointAsync(host, ct);
    }

    /// <summary>
    ///     Fetches data as a care partner.
    ///     Resolves the patient ID (<see cref="ResolvePatientIdAsync"/>), then tries the periodic endpoint
    ///     before the versioned one, and the one of a Guardian sensor when neither has readings. Every request
    ///     for data names that patient: the monitor and connect endpoints do not, so what they answer with
    ///     cannot be told to be the patient's.
    /// </summary>
    private async Task<CareLinkData?> FetchAsCarePartnerAsync(
        CareLinkConnectorConfiguration config,
        CancellationToken ct)
    {
        var host = GetServerHost(config);

        var isSet = !string.IsNullOrWhiteSpace(config.PatientId);
        if (await ResolvePatientIdAsync(host, config.PatientId, ct) is not { } patientId)
            return null;

        if (await KeepPersonAsync(new ListedPerson(patientId, patientId), named: isSet, ct) is { } other)
        {
            NoteRequestFailure(other);
            return null;
        }

        var data = await FetchViaPeriodicEndpointAsync(host, config, role: "carepartner", patientId, ct)
            ?? await PostToVersionedEndpointAsync(host, config, patientId, ct);

        // An answer without readings is one CareLink may also give for a patient with a pump, so it does not
        // stand in for a failed one.
        return HoldsReadings(data) || await FetchViaGuardianEndpointAsync(host, patientId, ct) is not { } guardian
            || !HoldsReadings(guardian)
            ? data
            : guardian;

        // HasReadings does not see the readings of the newer format.
        static bool HoldsReadings(CareLinkData? answer) => HasReadings(answer) || answer?.PatientData is not null;
    }

    /// <summary>
    ///     Fetches the monitor endpoint, returning null on any failure but a refused request
    ///     (<see cref="ConnectorFaults.IsFinalRefusal"/>). The monitor endpoint returns
    ///     inline readings for some devices and an empty body for modern pumps that report via the
    ///     periodic endpoint.
    /// </summary>
    private async Task<CareLinkData?> TryGetMonitorDataAsync(string host, CancellationToken ct)
    {
        try
        {
            var monitorResponse = await AuthenticatedGetAsync(
                $"https://{host}{CareLinkConstants.Endpoints.MonitorData}", ct);
            if (monitorResponse.IsSuccessStatusCode)
                return await ReadDataAsync(monitorResponse, ct);

            NoteEndpointFailure(ConnectorFaults.ReasonOf(monitorResponse.StatusCode));
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogDebug(ex, "[{ConnectorSource}] Monitor endpoint unavailable", ConnectorSource);
            if (ex is not JsonException)
                NoteEndpointFailure(ConnectorFaults.ReasonOf(ex));
        }

        return null;
    }

    /// <summary>
    ///     Keeps why the first endpoint that names a cause failed, for the run in which every one does. The
    ///     endpoints after it are fallbacks, which an account's pump may not have. An unreadable answer of
    ///     the monitor endpoint is not noted, since an empty body is its normal answer for a modern pump.
    /// </summary>
    private void NoteEndpointFailure(ConnectorSyncReason? cause)
    {
        if (cause is not null && RequestFailure.Reason == ConnectorSyncReason.FetchFailed)
            NoteRequestFailure(cause);
    }

    /// <summary>
    ///     Reads a data payload without the null elements of its arrays, so <see cref="HasReadings"/> and the
    ///     mappers see records only.
    /// </summary>
    private async Task<CareLinkData?> ReadDataAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var data = await DeserializeResponseAsync<CareLinkData>(response, ct);
        if (data is null)
            return null;

        data.Sgs = NonNull(data.Sgs, "sensor glucose");
        data.Markers = NonNull(data.Markers, "marker");
        if (data.NotificationHistory is { } history)
        {
            history.ActiveNotifications = NonNull(history.ActiveNotifications, "active notification");
            history.ClearedNotifications = NonNull(history.ClearedNotifications, "cleared notification");
        }

        return data;
    }

    private List<T> NonNull<T>(List<T>? records, string recordType) where T : class =>
        [.. ConnectorFaults.NonNullRecords(records, _logger, ConnectorSource, recordType)];

    private static bool HasReadings(CareLinkData? data) =>
        data?.Sgs?.Count > 0 || data?.LastSG != null;

    /// <summary>
    ///     Fetches country settings and POSTs to the periodic data endpoint — the modern data source
    ///     for Medtronic NGP/BLE/SIMPLERA devices, which return empty monitor/connect responses.
    /// </summary>
    private async Task<CareLinkData?> FetchViaPeriodicEndpointAsync(
        string host,
        CareLinkConnectorConfiguration config,
        string role,
        string? patientId,
        CancellationToken ct)
    {
        try
        {
            var settingsResponse = await AuthenticatedGetAsync(
                $"https://{host}{CareLinkConstants.Endpoints.CountrySettings}" +
                $"?countryCode={config.CountryCode}&language={config.LanguageCode}", ct);

            if (!settingsResponse.IsSuccessStatusCode)
            {
                _logger.LogDebug("[{ConnectorSource}] Could not fetch country settings", ConnectorSource);
                NoteEndpointFailure(ConnectorFaults.ReasonOf(settingsResponse.StatusCode));
                return null;
            }

            var settings = await DeserializeResponseAsync<CareLinkCountrySettings>(settingsResponse, ct);
            var endpoint = settings?.BlePeriodicDataEndpoint;
            if (string.IsNullOrEmpty(endpoint))
            {
                _logger.LogDebug("[{ConnectorSource}] No BLE periodic data endpoint in country settings", ConnectorSource);
                return null;
            }

            var body = new Dictionary<string, string?> { ["username"] = config.Username, ["role"] = role };
            if (patientId != null)
                body["patientId"] = patientId;

            using var jsonContent = JsonContent.Create(body);
            var response = await AuthenticatedPostAsync(endpoint, jsonContent, ct);
            if (!response.IsSuccessStatusCode)
            {
                NoteEndpointFailure(ConnectorFaults.ReasonOf(response.StatusCode));
                return null;
            }

            return await ReadDataAsync(response, ct);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogDebug(ex, "[{ConnectorSource}] BLE endpoint fetch failed", ConnectorSource);
            NoteEndpointFailure(ConnectorFaults.ReasonOf(ex));
            return null;
        }
    }

    /// <summary>
    ///     Fetches via the legacy connect endpoint (patient role).
    /// </summary>
    private Task<CareLinkData?> FetchViaConnectEndpointAsync(string host, CancellationToken ct) =>
        GetLast24HoursAsync($"https://{host}{CareLinkConstants.Endpoints.ConnectData}", AuthenticatedGetAsync, ct);

    private async Task<CareLinkData?> GetLast24HoursAsync(
        string address, Func<string, CancellationToken, Task<HttpResponseMessage>> get, CancellationToken ct)
    {
        try
        {
            var response = await get(
                $"{address}?cpSerialNumber=NONE&msgType=last24hours&requestTime={Clock.GetUtcNow().ToUnixTimeMilliseconds()}", ct);
            if (!response.IsSuccessStatusCode)
            {
                NoteEndpointFailure(ConnectorFaults.ReasonOf(response.StatusCode));
                return null;
            }

            return await ReadDataAsync(response, ct);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogWarning(ex, "[{ConnectorSource}] The request for the last 24 hours failed", ConnectorSource);
            NoteEndpointFailure(ConnectorFaults.ReasonOf(ex));
            return null;
        }
    }

    /// <summary>
    ///     Fetches the readings of a patient with a Guardian sensor and no pump, for a care partner.
    /// </summary>
    private Task<CareLinkData?> FetchViaGuardianEndpointAsync(string host, string patientId, CancellationToken ct) =>
        GetLast24HoursAsync(
            $"https://{host}{CareLinkConstants.Endpoints.GuardianData}{Uri.EscapeDataString(patientId)}", GetKeepingTokenAsync, ct);

    /// <summary>
    ///     POSTs to a versioned care-partner endpoint.
    ///     Uses the cached version on first attempt; iterates <see cref="CareLinkConstants.BleEndpointVersions"/>
    ///     if uncached, caching the first version that succeeds.
    /// </summary>
    private async Task<CareLinkData?> PostToVersionedEndpointAsync(
        string host,
        CareLinkConnectorConfiguration config,
        string patientId,
        CancellationToken ct)
    {
        var versionsToTry = _cachedBleVersion != null
            ? [_cachedBleVersion]
            : CareLinkConstants.BleEndpointVersions;

        var body = new Dictionary<string, string?> { ["username"] = config.Username, ["role"] = "carepartner", ["patientId"] = patientId };

        foreach (var version in versionsToTry)
        {
            try
            {
                var url = $"https://{host}/connect/carepartner{version}display/data";
                using var jsonContent = JsonContent.Create(body);
                var response = await AuthenticatedPostAsync(url, jsonContent, ct);

                if (response.IsSuccessStatusCode)
                {
                    _cachedBleVersion = version;
                    return await ReadDataAsync(response, ct);
                }

                NoteEndpointFailure(ConnectorFaults.ReasonOf(response.StatusCode));
            }
            catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
            {
                _logger.LogDebug(ex, "[{ConnectorSource}] Versioned endpoint {Version} failed", ConnectorSource, version);
                NoteEndpointFailure(ConnectorFaults.ReasonOf(ex));
            }
        }

        // Full failure: reset cache
        _cachedBleVersion = null;
        _logger.LogWarning("[{ConnectorSource}] All versioned care-partner endpoints failed", ConnectorSource);
        return null;
    }

    /// <summary>
    ///     The patient <paramref name="set"/> names, or the only one linked to the care-partner account when it
    ///     names nobody (<see cref="LinkedPerson"/>). Null, with the reason noted, when there is no such patient.
    ///     A list that CareLink does not give stops no run that names a patient: each request for data names them.
    /// </summary>
    private async Task<string?> ResolvePatientIdAsync(string host, string? set, CancellationToken ct)
    {
        var isSet = !string.IsNullOrWhiteSpace(set);
        var (patients, failure) = await FetchLinkedPatientsAsync(host, ct);
        if (patients is null)
        {
            if (isSet)
                return set!.Trim();

            NoteEndpointFailure(failure);
            return null;
        }

        var (patient, problem) = LinkedPerson.Choose(patients, named: set, p => p.Username);
        if (!string.IsNullOrWhiteSpace(patient?.Username))
            return isSet ? set!.Trim() : patient.Username;

        _logger.LogError(
            "[{ConnectorSource}] No one patient to read among the {Count} linked to the CareLink account: {Problem}",
            ConnectorSource, patients.Count, problem?.ToString() ?? "none is linked");
        NoteRequestFailure(problem);
        return null;
    }

    /// <summary>The patients linked to a care-partner account, or null and the cause when CareLink did not list them.</summary>
    private async Task<(IReadOnlyList<CareLinkPatientLink>? Patients, ConnectorSyncReason? Failure)> FetchLinkedPatientsAsync(
        string host, CancellationToken ct)
    {
        try
        {
            var response = await GetKeepingTokenAsync(
                $"https://{host}{CareLinkConstants.Endpoints.LinkedPatients}", ct);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("[{ConnectorSource}] Failed to fetch linked patients: {Status}",
                    ConnectorSource, response.StatusCode);
                return (null, ConnectorFaults.ReasonOf(response.StatusCode));
            }

            var patients = await DeserializeResponseAsync<List<CareLinkPatientLink>>(response, ct);
            if (patients is null)
                return (null, null);

            var listed = NonNull(patients, "linked patient");
            // Entries that name nobody cannot tell that the set patient is not among them.
            return listed.Count > 0 && listed.All(p => string.IsNullOrWhiteSpace(p.Username))
                ? (null, ConnectorSyncReason.AnswerUnreadable)
                : (listed, null);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogWarning(ex, "[{ConnectorSource}] Failed to fetch linked patients", ConnectorSource);
            return (null, ConnectorFaults.ReasonOf(ex));
        }
    }

    /// <summary>
    ///     Stores the refresh token the sign-in ended with, which Auth0 rotates, and what it is redeemed with.
    /// </summary>
    protected override async Task StoreSignInAsync(CareLinkConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var signedIn = (await TokenProvider.GetCachedSessionAsync())?.Metadata;
        var updates = signedIn?.GetValueOrDefault("RefreshToken") is { Length: > 0 } refreshToken
            ? CareLinkSignInSecrets.Updates(
                refreshToken,
                config.Username,
                signedIn.GetValueOrDefault("ClientId"),
                signedIn.GetValueOrDefault("TokenUrl"),
                signedIn.GetValueOrDefault("Audience"))
            : new Dictionary<string, string?>();

        if (await _configService.TryPersistSecretsAsync(config, updates, _logger, cancellationToken))
            _logger.LogInformation("[{ConnectorSource}] Persisted updated refresh token", ConnectorSource);
    }

    /// <summary>
    ///     Returns a per-request Authorization header dictionary using the run's token. Avoids
    ///     mutating <c>DefaultRequestHeaders</c> which is not thread-safe.
    /// </summary>
    private Dictionary<string, string> AuthHeaders() =>
        new() { ["Authorization"] = $"Bearer {_session!.Token}" };

    /// <summary>
    ///     Asks for what a care partner's sync can go on without. The account was read with the same token just
    ///     before, so a refusal here is of the address, and a new sign-in on every sync would not change it.
    /// </summary>
    private Task<HttpResponseMessage> GetKeepingTokenAsync(string url, CancellationToken ct) =>
        GetWithHeadersAsync(url, AuthHeaders(), ct);

    private async Task<HttpResponseMessage> AuthenticatedGetAsync(string url, CancellationToken ct)
    {
        var response = await GetWithHeadersAsync(url, AuthHeaders(), ct);
        DropTokenIfRejected(response);
        return response;
    }

    private async Task<HttpResponseMessage> AuthenticatedPostAsync(
        string url, HttpContent content, CancellationToken ct)
    {
        var response = await PostWithHeadersAsync(url, content, AuthHeaders(), ct);
        DropTokenIfRejected(response);
        return response;
    }

    /// <summary>
    ///     Drops the cached token when CareLink rejects it, so the next sync re-authenticates.
    ///     Without this a token revoked or invalidated server-side stays cached until its nominal
    ///     expiry and every request until then fails.
    /// </summary>
    private void DropTokenIfRejected(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            TokenProvider.InvalidateToken();
    }

    /// <summary>
    ///     Maps config.Server to the appropriate CareLink host name.
    /// </summary>
    private static string GetServerHost(CareLinkConnectorConfiguration config) =>
        config.Server.Equals("EU", StringComparison.OrdinalIgnoreCase)
            ? CareLinkConstants.Servers.Eu
            : CareLinkConstants.Servers.Us;
}
