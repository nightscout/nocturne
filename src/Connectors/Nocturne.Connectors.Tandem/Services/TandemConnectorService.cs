using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Tandem.Services;

/// <summary>
/// Connector service for Tandem Source (t:connect). Authenticates, selects a pump, then walks its
/// event history in date-chunked windows, decoding each window's pump events and mapping them to
/// Nocturne V4 records. The data covered mirrors the open-source <c>tconnectsync</c> project:
/// CGM readings, boluses (with carbs and calculations), basal delivery, cartridge/cannula/tubing
/// and CGM-session device events, pump suspend/resume, alarms, CGM alerts, sleep/exercise spans,
/// device status, and profiles.
/// </summary>
public class TandemConnectorService
    : TokenConnectorService<TandemConnectorConfiguration, TandemAuthTokenProvider>
{
    private readonly TandemSourceApiClient _apiClient;
    private readonly ITherapySettingsResolver? _therapySettings;
    private readonly ITimezoneTimelineService? _timezoneTimeline;

    public TandemConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<TandemConnectorConfiguration> serverResolver,
        ILogger<TandemConnectorService> logger,
        IRetryDelayStrategy retryDelayStrategy,
        TandemAuthTokenProvider tokenProvider,
        IConnectorPublisher? publisher = null,
        TimeProvider? timeProvider = null,
        ITherapySettingsResolver? therapySettings = null,
        ITimezoneTimelineService? timezoneTimeline = null)
        : base(httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, publisher, timeProvider)
    {
        _therapySettings = therapySettings;
        _timezoneTimeline = timezoneTimeline;
        _apiClient = new TandemSourceApiClient(httpClient, logger);
    }

    public override string ServiceName => "Tandem Source";


    /// <summary>
    ///     The run starts at the earlier of the glucose and treatment points, which only an
    ///     open-ended request reads.
    /// </summary>
    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, TandemConnectorConfiguration config) =>
        request.To is null ? [ResumeFamily.Glucose, ResumeFamily.Treatments] : [];

    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request,
        TandemConnectorConfiguration config,
        TokenSession session,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult { Success = true };
        var activeTypes = ResolveActiveTypes(request, config);
        var region = TandemConstants.ForRegion(config.Region);

        try
        {
            var cached = await TokenProvider.GetCachedSessionAsync();
            var pumperId = cached?.Metadata?.GetValueOrDefault(TandemAuthTokenProvider.PumperIdKey);
            if (string.IsNullOrEmpty(pumperId))
            {
                _logger.LogError("[{Source}] Tandem Source authentication failed", ConnectorSource);
                result.Success = false;
                result.Errors.Add("Authentication failed");
                return result;
            }

            var pumper = await _apiClient.GetPumperAsync(region, session.Token, pumperId, cancellationToken);
            var pumps = pumper?.Pumps ?? [];
            var device = ChooseDevice(pumps, config.PumpSerialNumber);
            if (device == null)
            {
                if (pumps.Count > 0 && IsRealSerial(config.PumpSerialNumber))
                {
                    // A configured serial that matches no pump is a misconfiguration, not an empty
                    // account — surface it (with the valid serials) so a typo is diagnosable.
                    var serials = string.Join(", ", pumps.Select(m => m.SerialNumber));
                    _logger.LogError(
                        "[{Source}] Configured pump serial {Serial} not found on account; available: {Serials}",
                        ConnectorSource, config.PumpSerialNumber, serials);
                    result.Success = false;
                    result.Errors.Add(
                        $"Pump serial '{config.PumpSerialNumber}' not found on account (available: {serials})");
                }
                else
                {
                    _logger.LogWarning("[{Source}] No Tandem pumps found on the account", ConnectorSource);
                }

                return result;
            }

            var time = await ResolveTimeAsync(config, cancellationToken);

            await SyncProfilesAsync(device, activeTypes, result, config, cancellationToken);

            var unclosed = await SyncEventsAsync(
                request, region, pumperId, device, activeTypes, time, result, config, session, cancellationToken);

            // Assigned here, after everything that can fail: on a run that did, Message is the
            // failure summary the tenant's card reads and must not be a coverage notice instead.
            if (result.Success)
                result.Message = string.Join(" ", new[] { ClampNotice(request, device, time), unclosed }
                    .Where(notice => notice is not null));
        }
        catch (OperationCanceledException ex) when (!CallerCancellation.IsTimeout(ex, cancellationToken))
        {
            _logger.LogInformation("[{Source}] Tandem sync canceled", ConnectorSource);
            throw;
        }
        catch (Exception ex)
        {
            RecordSyncError(result, ex);
        }

        return result;
    }

    private async Task<TandemTimeResolver> ResolveTimeAsync(
        TandemConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var tenantZone = TandemTimeResolver.NeedsTenantZone(config.TimezoneOffset, config.TimeZoneId)
            ? await TenantZone.ReadAsync(_timezoneTimeline, _therapySettings, cancellationToken)
            : new TenantZone(null, null);

        var time = new TandemTimeResolver(
            config.TimezoneOffset, config.TimeZoneId, tenantZone.ZoneId, tenantZone.Timeline, Clock.GetUtcNow().UtcDateTime);

        if (time.ReadsAsUtc)
            _logger.LogWarning(
                "[{Source}] No time zone covers some pump times; reading them as UTC",
                ConnectorSource);

        await RememberTimeZoneAsync(time.ResolvedZone, cancellationToken);
        return time;
    }

    /// <summary>Keeps the zone the run reads the pump's clock in where the connection list finds it.</summary>
    private Task RememberTimeZoneAsync(ConnectorTimeZone zone, CancellationToken cancellationToken) =>
        WriteStateBestEffortAsync(
            "record the time zone in use",
            async () =>
            {
                if (await VendorStateAsync<ConnectorTimeZone>(ConnectorTimeZone.VendorStateKey, cancellationToken) is { } known
                    && known.Id == zone.Id && known.Source == zone.Source)
                    return;

                await SetVendorStateAsync(ConnectorTimeZone.VendorStateKey, zone, cancellationToken);
            },
            cancellationToken);

    private async Task SyncProfilesAsync(
        TandemBffPump device, HashSet<SyncDataType> activeTypes, SyncResult result,
        TandemConnectorConfiguration config, CancellationToken cancellationToken)
    {
        if (!activeTypes.Contains(SyncDataType.Profiles))
            return;

        var profile = new TandemProfileMapper(_logger).Map(device.Settings?.Details, Clock.GetUtcNow().UtcDateTime);
        if (profile == null)
            return;

        var key = PublishedProfileKey(device);
        var fingerprint = TandemProfileMapper.Fingerprint(profile);
        var unchanged = await PublishedProfileFingerprintAsync(key, cancellationToken) == fingerprint;

        var published = await PublishRecordTypeAsync<Nocturne.Core.Models.Profile>(
            result, activeTypes, unchanged ? [] : [profile], config, cancellationToken);

        if (published)
            await RememberPublishedProfileAsync(key, fingerprint, cancellationToken);
    }

    /// <summary>
    /// The vendor-state key the fingerprint of the profile last published for <paramref name="device"/>
    /// is kept under.
    /// </summary>
    /// <remarks>
    /// The pump's settings carry no time of their own, so <see cref="TandemProfileMapper.Map"/>
    /// stamps each sync's profile with the time of the sync and every one would be stored as a new
    /// profile document. The fingerprint lets a sync publish only settings that differ from the
    /// last ones published, so a return to earlier settings is still a new document.
    /// </remarks>
    private static string PublishedProfileKey(TandemBffPump device) => $"profile:{device.AssignmentId}";

    private Task<string?> PublishedProfileFingerprintAsync(string key, CancellationToken cancellationToken) =>
        ReadStateBestEffortAsync(
            "read the published profile; publishing",
            null,
            () => VendorStateAsync<string>(key, cancellationToken),
            cancellationToken);

    private Task RememberPublishedProfileAsync(string key, string fingerprint, CancellationToken cancellationToken) =>
        WriteStateBestEffortAsync(
            "record the published profile",
            () => SetVendorStateAsync(key, fingerprint, cancellationToken),
            cancellationToken);

    /// <returns>What the run has to say about a span it could not close, or <c>null</c>.</returns>
    private async Task<string?> SyncEventsAsync(
        SyncRequest request, TandemConstants.RegionUrls region, string pumperId, TandemBffPump device,
        HashSet<SyncDataType> activeTypes, TandemTimeResolver time, SyncResult result,
        TandemConnectorConfiguration config, TokenSession session, CancellationToken cancellationToken)
    {
        // The pump's newest event is a hard ceiling: there is nothing above it to ask for. So is now,
        // since a pump whose clock ran ahead reports a newest event that has not happened yet.
        var now = Clock.GetUtcNow().UtcDateTime;
        var ceiling = TimeBounds.Earlier(now, ParseWallClockUtc(device.MaxDateOfEvents, time));
        var end = TimeBounds.Earlier(ceiling, request.To);

        var position = await PositionAsync(device, cancellationToken);
        var start = ResolveStart(request, device, time, config, position);
        if (start >= end)
        {
            if (start > now)
                _logger.LogWarning(
                    "[{Source}] Nothing to sync for device {Device}: the sync starts at {Start}, after now ({Now})",
                    ConnectorSource, device.AssignmentId, start, now);
            else
                _logger.LogInformation(
                    "[{Source}] Nothing to sync for device {Device} (start {Start} >= end {End})",
                    ConnectorSource, device.AssignmentId, start, end);
            return null;
        }

        // A record at either edge of a bounded window is assembled from, or closed by, events on
        // the far side of it: a bolus's request messages, a basal span's successor, an exercise
        // stop. The fetch reaches a day past each edge so those events are in hand — the pump-logs
        // endpoint is day-granular, so this is one more chunk-day, not a different request shape —
        // and only the window itself is published. An open-ended run already spans the pump's
        // whole range and neither pads nor filters.
        var window = request.To is null
            ? (PublishWindow?)null
            : new PublishWindow(start.Date, end.Date.AddDays(1).AddTicks(-1));
        var fetchFrom = window is null ? start : TimeBounds.Later(start.Date.AddDays(-1), FirstEvent(device, time));
        var fetchTo = window is null ? end : TimeBounds.Earlier(end.AddDays(1), ceiling);

        // LID_DAILY_BASAL (device status) is not in the backend's default event filter, so the full
        // history log must be requested when device status is enabled — matching tconnectsync.
        var fetchAll = config.FetchAllEventTypes || activeTypes.Contains(SyncDataType.DeviceStatus);
        var eventIdsFilter = fetchAll ? null : TandemConstants.DefaultEventIds;

        var cgm = new TandemCgmMapper(_logger, time);
        var bolus = new TandemBolusMapper(_logger, time);
        var basal = new TandemBasalMapper(_logger, time);
        var deviceEvents = new TandemDeviceEventMapper(_logger, time);
        var systemEvents = new TandemSystemEventMapper(_logger, time);
        var userMode = new TandemUserModeMapper(_logger, time);
        var deviceStatus = new TandemDeviceStatusMapper(_logger, time, device.AssignmentId);

        // Fetch and decode every window first, then map over the full event set. Bolus
        // reassembly (request messages + completion) and sleep/exercise start/stop pairing can
        // straddle a window boundary, so — like tconnectsync, which processes the whole requested
        // range in one pass — the connector must not map each window in isolation. Events that
        // appear in more than one window are deduplicated by their (sequenceGroup, sequenceNumber)
        // identity, and the separately-returned clockChanges are not consumed (matching upstream).
        var allEvents = new List<TandemPumpEvent>();
        var seen = new HashSet<(long, uint)>();
        foreach (var (windowStart, windowEnd) in Chunk(fetchFrom, fetchTo))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var response = await FetchWindowAsync(
                region, pumperId, device.AssignmentId, windowStart, windowEnd, eventIdsFilter,
                config, session, cancellationToken);
            foreach (var logEvent in response?.Events ?? [])
                if (seen.Add((logEvent.SequenceGroup, logEvent.SequenceNumber)))
                    allEvents.Add(TandemEventDecoder.Decode(logEvent, _logger));
        }

        var latestCredible = DeviceClockSkew.LatestCredible(now);
        var ahead = allEvents.RemoveAll(e => time.ToUtc(e.RawTimestampSeconds) > latestCredible);
        if (ahead > 0)
            _logger.LogWarning(
                "[{Source}] {Count} pump events are dated after {LatestCredible:yyyy-MM-dd HH:mm} UTC and are not published: the pump clock ran ahead",
                ConnectorSource, ahead, latestCredible);

        if (allEvents.Count == 0)
            return null;

        var groups = allEvents
            .Select(e => (Event: e, Class: TandemEventClasses.ForEvent(e)))
            .Where(x => x.Class != null)
            .GroupBy(x => x.Class!.Value, x => x.Event)
            .ToDictionary(g => g.Key, g => g.ToList());

        // What the payload is complete through: the ceiling only when the fetch reached it.
        var fetchedThrough = fetchTo < ceiling ? null : (DateTime?)ceiling;

        var unclosed = await PublishEventsAsync(
            groups, activeTypes, fetchedThrough, window, cgm, bolus, basal, deviceEvents,
            systemEvents, userMode, deviceStatus, result, config, cancellationToken);

        if (result.Success && TandemPosition.Of(allEvents, time) is { } reached && reached.IsAfter(position))
            await RememberPositionAsync(device, reached, cancellationToken);

        return unclosed;
    }

    private Task<TandemPosition?> PositionAsync(TandemBffPump device, CancellationToken cancellationToken) =>
        ReadStateBestEffortAsync(
            "read the pump position; resuming from stored records",
            null,
            () => VendorStateAsync<TandemPosition>(TandemPosition.StateKey(device.AssignmentId), cancellationToken),
            cancellationToken);

    private Task RememberPositionAsync(TandemBffPump device, TandemPosition position, CancellationToken cancellationToken) =>
        WriteStateBestEffortAsync(
            "record the pump position",
            () => SetVendorStateAsync(TandemPosition.StateKey(device.AssignmentId), position, cancellationToken),
            cancellationToken);

    /// <summary>
    /// The span of a bounded run's own window. The fetch reaches a day either side of it, and those
    /// days' records belong to the neighbouring windows: only a record assembled or closed across
    /// the edge is this run's to publish, and it lands inside. It bounds the record types whose
    /// correctness depends on an event across the edge — spans and the bolus family. A record
    /// complete in one event is published as fetched, so a padded day's own can reach the tenant:
    /// it upserts on a stable id to the same values whichever window carries it.
    /// </summary>
    private readonly record struct PublishWindow(DateTime From, DateTime Through)
    {
        internal bool Holds(DateTime at) => at >= From && at <= Through;
    }

    /// <summary>The oldest event the pump still holds, or <c>null</c> when it does not say.</summary>
    private static DateTime? FirstEvent(TandemBffPump device, TandemTimeResolver time) =>
        ParseWallClockUtc(device.AvailableDataRange?.Start, time);

    /// <returns>What the run has to say about a span it could not close, or <c>null</c>.</returns>
    private async Task<string?> PublishEventsAsync(
        IReadOnlyDictionary<TandemEventClass, List<TandemPumpEvent>> groups,
        HashSet<SyncDataType> activeTypes, DateTime? fetchedThrough, PublishWindow? window,
        TandemCgmMapper cgm, TandemBolusMapper bolus, TandemBasalMapper basal,
        TandemDeviceEventMapper deviceEvents, TandemSystemEventMapper systemEvents,
        TandemUserModeMapper userMode, TandemDeviceStatusMapper deviceStatus,
        SyncResult result, TandemConnectorConfiguration config, CancellationToken cancellationToken)
    {
        // The records a padded day can only complete, rather than carry whole: a bolus reassembled
        // from messages either side of the edge, a span closed by an event beyond it. The padded
        // day's own are the neighbouring window's to publish.
        List<T> Inside<T>(List<T> records, Func<T, DateTime> at) =>
            window is { } bounds ? records.Where(record => bounds.Holds(at(record))).ToList() : records;

        if (groups.TryGetValue(TandemEventClass.CgmReading, out var cgmEvents))
            await PublishRecordTypeAsync(result, activeTypes,
                cgm.Map(cgmEvents), config, cancellationToken);

        if (groups.TryGetValue(TandemEventClass.Bolus, out var bolusEvents))
        {
            var decomposed = bolus.Map(bolusEvents);
            await PublishRecordTypeAsync(result, activeTypes,
                Inside(decomposed.Boluses, record => record.Timestamp),
                config, cancellationToken);
            await PublishRecordTypeAsync(result, activeTypes,
                Inside(decomposed.CarbIntakes, record => record.Timestamp),
                config, cancellationToken);
            await PublishRecordTypeAsync(result, activeTypes,
                Inside(decomposed.BolusCalculations, record => record.Timestamp),
                config, cancellationToken);
        }

        string? unclosed = null;
        if (groups.TryGetValue(TandemEventClass.Basal, out var basalEvents))
        {
            var spans = basal.Map(basalEvents, fetchedThrough, config.IgnoreZeroUnitBasal);

            // The padded day held no further delivery event, so this span ran longer than the day
            // the fetch reached past the window and is the tenant's to chase, not silently absent.
            if (spans.UnclosedFrom is { } unclosedFrom && window is { } bounds && bounds.Holds(unclosedFrom))
                unclosed =
                    $"The basal span starting {unclosedFrom.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} "
                    + "UTC is not published: the delivery event that ends it is more than a day above the window.";

            await PublishRecordTypeAsync(result, activeTypes,
                Inside(spans.Spans, record => record.StartTimestamp), config, cancellationToken);
        }

        var devEvents = Concat(groups, TandemEventClass.Cartridge, TandemEventClass.CgmStartJoinStop,
            TandemEventClass.BasalSuspension, TandemEventClass.BasalResume);
        await PublishRecordTypeAsync(result, activeTypes,
            deviceEvents.Map(devEvents), config, cancellationToken);

        var sysEvents = Concat(groups, TandemEventClass.Alarm, TandemEventClass.CgmAlert);
        await PublishRecordTypeAsync(result, activeTypes,
            systemEvents.Map(sysEvents), config, cancellationToken);

        if (groups.TryGetValue(TandemEventClass.UserMode, out var userModeEvents))
            await PublishRecordTypeAsync(result, activeTypes,
                Inside(userMode.Map(userModeEvents), record => record.StartTimestamp),
                config, cancellationToken);

        if (groups.TryGetValue(TandemEventClass.DeviceStatus, out var dailyBasal))
            await PublishRecordTypeAsync(result, activeTypes,
                deviceStatus.Map(dailyBasal), config, cancellationToken);

        return unclosed;
    }

    private async Task<TandemPumpLogsResponse?> FetchWindowAsync(
        TandemConstants.RegionUrls region, string pumperId, string deviceAssignmentId,
        DateTime windowStart, DateTime windowEnd, int[]? eventIdsFilter,
        TandemConnectorConfiguration config, TokenSession session, CancellationToken cancellationToken)
    {
        return await ExecuteWithRetryAsync(
            () => _apiClient.GetPumpLogsAsync(
                region, session.Token, pumperId, deviceAssignmentId, windowStart, windowEnd, eventIdsFilter, cancellationToken),
            session.ReauthenticateAsync,
            maxRetries: config.MaxRetryAttempts,
            operationName: "FetchPumpEvents",
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Resolves the start of the sync window from the caller's bound and the pump's own resume
    /// point: the earliest catch-up point across glucose and treatments, so no active data type is
    /// missed, and never after the pump's <paramref name="position"/>. It is never earlier than the
    /// pump's first event, which is where <see cref="ClampNotice"/> reports a caller's bound below.
    /// </summary>
    private DateTime ResolveStart(
        SyncRequest request, TandemBffPump device, TandemTimeResolver time, TandemConnectorConfiguration config,
        TandemPosition? position)
    {
        DateTime? ResumePoint()
        {
            var candidates = new[] { request.Resume.Point(ResumeFamily.Glucose), request.Resume.Point(ResumeFamily.Treatments) }
                .Where(d => d.HasValue).Select(d => d!.Value).ToList();
            var stored = candidates.Count > 0 ? candidates.Min() : ConcreteFirstSyncStart(config);
            return TimeBounds.Earlier(stored, position?.At);
        }

        // The pump's own range is how far back this source goes, so an open start begins at its
        // first event.
        var first = FirstEvent(device, time);
        var start = ResumeFrom(request, ResumePoint) ?? first ?? DefaultInitialSyncFloor();

        return TimeBounds.Later(start, first);
    }

    /// <summary>
    /// What the run says when it covered less than its caller asked for: the pump serves nothing
    /// before its available range begins, and a success over a range that was silently narrowed reads
    /// the same as one that covered it. A scheduled run names no bound, so it is never told.
    /// </summary>
    private static string? ClampNotice(
        SyncRequest request, TandemBffPump device, TandemTimeResolver time) =>
        FirstEvent(device, time) is { } first && request.From < first
            ? $"The pump holds no data before {first.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC; "
              + "the sync started there."
            : null;

    /// <summary>
    /// Selects the pump to follow: the one matching the configured serial number, or — when none is
    /// configured — the pump with the most recent events, skipping pumps that have never uploaded
    /// (null <c>maxDateOfEvents</c>) and falling back to the first pump when none has events.
    /// Mirrors tconnectsync's ChooseDevice.
    /// </summary>
    internal static TandemBffPump? ChooseDevice(
        IReadOnlyList<TandemBffPump> pumps, string? serialNumber)
    {
        if (pumps.Count == 0)
            return null;

        if (IsRealSerial(serialNumber))
            return pumps.FirstOrDefault(m =>
                string.Equals(m.SerialNumber, serialNumber, StringComparison.OrdinalIgnoreCase));

        // maxDateOfEvents values share the pump's timezone, so ordering the naive wall-clock
        // values directly is equivalent to ordering their UTC conversions.
        return pumps
            .Where(m => ParseWallClock(m.MaxDateOfEvents) != null)
            .OrderByDescending(m => ParseWallClock(m.MaxDateOfEvents)!.Value)
            .FirstOrDefault() ?? pumps[0];
    }

    /// <summary>Parses a naive pump-local BFF timestamp, or null when absent/unparseable.</summary>
    private static DateTime? ParseWallClock(string? value) =>
        DateTime.TryParse(
            value, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    /// <summary>Parses a naive pump-local BFF timestamp and converts it to UTC in the configured zone or offset.</summary>
    private static DateTime? ParseWallClockUtc(string? value, TandemTimeResolver time) =>
        ParseWallClock(value) is { } wallClock ? time.ToUtc(wallClock) : null;

    /// <summary>
    /// Whether a configured serial actually selects a pump. Empty/whitespace means "no preference",
    /// and "11111111" is tconnectsync's sentinel for the same.
    /// </summary>
    private static bool IsRealSerial(string? serial) =>
        !string.IsNullOrWhiteSpace(serial) && serial != "11111111";

    private static List<TandemPumpEvent> Concat(
        IReadOnlyDictionary<TandemEventClass, List<TandemPumpEvent>> groups, params TandemEventClass[] classes) =>
        classes
            .Select(groups.GetValueOrDefault)
            .Where(list => list != null)
            .SelectMany(list => list!)
            .ToList();

    /// <summary>
    /// Splits the range into inclusive day-granular windows no larger than the pump-logs endpoint's
    /// ~4-week cap, mirroring tconnectsync's <c>_pump_log_windows</c>. Bounds are dates: the API
    /// expands them to T00:00:00Z–T23:59:59Z, so adjacent windows do not overlap.
    /// </summary>
    private static IEnumerable<(DateTime Start, DateTime End)> Chunk(DateTime start, DateTime end)
    {
        var cursor = start.Date;
        var last = end.Date;
        while (cursor <= last)
        {
            var windowEnd = cursor.AddDays(TandemConstants.PumpLogsWindowDays - 1);
            windowEnd = TimeBounds.Earlier(last, windowEnd);
            yield return (cursor, windowEnd);
            cursor = windowEnd.AddDays(1);
        }
    }
}
