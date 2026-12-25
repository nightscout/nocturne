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
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Tandem.Services;

/// <summary>
/// Connector service for Tandem Source (t:connect). Authenticates, selects a pump, then walks its
/// event history in date-chunked windows, decoding each window's pump events and mapping them to
/// Nocturne V4 records. The data covered mirrors the open-source <c>tconnectsync</c> project:
/// CGM readings, boluses (with carbs and calculations), basal delivery, cartridge/cannula/tubing
/// and CGM-session device events, pump suspend/resume, alarms, CGM alerts, sleep/exercise spans,
/// device status, and profiles.
/// </summary>
public partial class TandemConnectorService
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
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null,
        ITherapySettingsResolver? therapySettings = null,
        ITimezoneTimelineService? timezoneTimeline = null)
        : base(httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, timeProvider, publisher)
    {
        _therapySettings = therapySettings;
        _timezoneTimeline = timezoneTimeline;
        _apiClient = new TandemSourceApiClient(httpClient, logger);
    }

    public override string ServiceName => "Tandem Source";


    /// <summary>
    ///     A scheduled run starts at the earliest point of the families that are switched on. A range reads them too:
    ///     what it leaves out above them is recorded as owed (<see cref="TandemOwedHistory"/>).
    /// </summary>
    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, TandemConnectorConfiguration config) =>
        Families(config).Keys.Select(family => (ResumeKey)family);

    /// <summary>The families of the pump's log with a type switched on, each with those types.</summary>
    private Dictionary<ResumeFamily, HashSet<SyncDataType>> Families(TandemConnectorConfiguration config) =>
        EnabledTypes(config).Where(IsOfLog)
            .GroupBy(type => type == SyncDataType.Glucose ? ResumeFamily.Glucose : ResumeFamily.Treatments)
            .ToDictionary(family => family.Key, family => family.ToHashSet());

    /// <summary>Whether <paramref name="type"/> comes from the pump's log. The profiles come with the list of pumps.</summary>
    private static bool IsOfLog(SyncDataType type) => type != SyncDataType.Profiles;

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
                RecordFetchFailure(result, "Authentication failed", ConnectorSyncReason.SignInUnavailable);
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

            var pump = await PumpKeyAsync(device, remember: true, cancellationToken);
            var time = await ResolveTimeAsync(config, cancellationToken);

            await SyncProfilesAsync(device, activeTypes, result, config, cancellationToken);

            // How far the log was read does not depend on the profiles, which are no part of it.
            var profilesStored = result.Success;
            result.Success = true;
            var read = await SyncEventsAsync(
                request, region, pumperId, device, pump, activeTypes, time, result, config, session, cancellationToken);
            var unclosedOwed = result.Success
                ? await ReadOwedHistoryAsync(
                    request, read, region, pumperId, device, pump, time, result, config, session, cancellationToken)
                : null;
            result.Success &= profilesStored;

            // Assigned here, after everything that can fail: on a run that did, Message is the
            // failure summary the tenant's card reads and must not be a coverage notice instead.
            if (result.Success)
                result.Message = string.Join(" ", new[] { ClampNotice(request, device, time), read.Unclosed, unclosedOwed }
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
        var time = await ReadTimeAsync(config, cancellationToken);
        await RememberTimeZoneAsync(time.ResolvedZone, cancellationToken);
        return time;
    }

    private async Task<TandemTimeResolver> ReadTimeAsync(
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

        return time;
    }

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

    /// <summary>What <see cref="SyncEventsAsync"/> read.</summary>
    /// <param name="Unclosed">What the run has to say about a span it could not close, or <c>null</c>.</param>
    /// <param name="CompleteFrom">
    /// The time from which on, to the end asked for, every window was answered and every type switched on was
    /// published, or <c>null</c> when there is no such time. A publish that failed is on the run's result.
    /// </param>
    private readonly record struct EventsRead(string? Unclosed, DateTime? CompleteFrom);

    /// <param name="asked">
    /// The types the run was asked for. All types share the pump's log and its resume point, so the others
    /// that are switched on are stored from that point on as well.
    /// </param>
    /// <param name="owedReadLimit">
    /// Given when <paramref name="request"/> is a piece of the owed history, which moves no position and owes nothing
    /// itself. It cancels the piece's requests; one it cancels, or whose request fails, is a piece not answered.
    /// </param>
    private async Task<EventsRead> SyncEventsAsync(
        SyncRequest request, TandemConstants.RegionUrls region, string pumperId, TandemBffPump device,
        TandemPumpKey pump, HashSet<SyncDataType> asked, TandemTimeResolver time, SyncResult result,
        TandemConnectorConfiguration config, TokenSession session, CancellationToken cancellationToken,
        CancellationToken? owedReadLimit = null)
    {
        if (!asked.Any(IsOfLog))
            return new EventsRead(null, null);

        var readsOwed = owedReadLimit is not null;

        // The pump's newest event is a hard ceiling: there is nothing above it to ask for. So is now,
        // since a pump whose clock ran ahead reports a newest event that has not happened yet.
        var now = Clock.GetUtcNow().UtcDateTime;
        var ceiling = TimeBounds.Earlier(now, ParseWallClockUtc(device.MaxDateOfEvents, time));
        var end = TimeBounds.Earlier(ceiling, request.To);

        var position = await PositionAsync(device, cancellationToken);
        var first = FirstEvent(device, time);
        var readThrough = await ReadThroughAsync(device.AssignmentId, cancellationToken);
        if (!readsOwed)
            ResumeFromReadThrough(request, Families(config), readThrough, orNewestRecord: false);
        var resumePoint = readsOwed
            ? request.From!.Value
            : TimeBounds.Later(ResumePoint(request, config, position), first);
        var start = ResolveStart(request, first, resumePoint);

        var enabled = EnabledTypes(config);
        var others = !readsOwed && end > resumePoint ? enabled.Except(asked).ToHashSet() : [];
        HashSet<SyncDataType> activeTypes = [.. asked, .. others];
        DateTime? completeFrom = !activeTypes.SetEquals(enabled) ? null : others.Count == 0 ? start : TimeBounds.Later(start, resumePoint);
        if (completeFrom <= first)
            completeFrom = DateTime.MinValue;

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
            return new EventsRead(null, completeFrom);
        }

        var follows = FollowsExercises(request, activeTypes)
            ? await OpenExercisesAsync(pump, cancellationToken)
            : null;

        // A record at either edge of a bounded window is assembled from, or closed by, events on
        // the far side of it: a bolus's request messages, a basal span's successor, an exercise
        // stop. The fetch reaches a day past each edge so those events are in hand — the pump-logs
        // endpoint is day-granular, so this is one more chunk-day, not a different request shape —
        // and only the window itself is published. An open-ended run has no upper edge, and at its lower
        // one, the day of its resume point, it reads the held days of exercises and boluses instead.
        var window = request.To is null
            ? (PublishWindow?)null
            : new PublishWindow(start.Date, end.Date.AddDays(1).AddTicks(-1));
        var fetchFrom = window is null ? start : TimeBounds.Later(start.Date.AddDays(-1), first);
        var fetchTo = window is null ? end : TimeBounds.Earlier(end.AddDays(1), ceiling);

        // LID_DAILY_BASAL (device status) is not in the backend's default event filter, so the full
        // history log must be requested when device status is enabled — matching tconnectsync.
        var fetchAll = config.FetchAllEventTypes || activeTypes.Contains(SyncDataType.DeviceStatus);
        var eventIdsFilter = fetchAll ? null : TandemConstants.DefaultEventIds;

        // Fetch and decode every window first, then map over the full event set. Bolus
        // reassembly (request messages + completion) and sleep/exercise start/stop pairing can
        // straddle a window boundary, so the connector must not map each window in isolation, like
        // tconnectsync, which processes the whole requested range in one pass. The pump's clock
        // changes are read over the same set.
        var windows = Chunk(fetchFrom, fetchTo).ToList();
        FetchedEvents fetched;
        try
        {
            fetched = await FetchEventsAsync(
                region, pumperId, device.AssignmentId, windows, eventIdsFilter, config, session, owedReadLimit ?? cancellationToken);
        }
        catch (Exception ex) when (readsOwed && !ConnectorFaults.IsFinalRefusal(ex)
            && (ex is HttpRequestException || CallerCancellation.IsTimeout(ex, cancellationToken)))
        {
            _logger.LogWarning(ex, "[{Source}] The owed pump-logs of device {Device} were not answered", ConnectorSource, device.AssignmentId);
            return new EventsRead(null, null);
        }

        var (allEvents, clockChanges, answered) = (fetched.Events, fetched.ClockChanges, fetched.Answered);
        // Where no position leads a later run back to: there is none, or it lies past what some type still needs.
        var holdFrom = TimeBounds.Later(start, resumePoint);
        var holdsStart = window is null && !readsOwed && (position is null || holdFrom < ReadFrom(position.At, time));

        // The position leads only a scheduled run back to a window that was not answered, and only a re-correction
        // moves the stored records of one.
        var unanswered = readsOwed || request.Resume.Scheduled || Recorrecting
            ? null
            : UnansweredOf(fetched.Gaps, start.Date, end.Date);
        var heldBoluses = window is null
            ? await ReadHeldBolusesAsync(
                region, pumperId, device, time, allEvents, position, fetchFrom, activeTypes, config, session, cancellationToken)
            : null;
        if (heldBoluses is { Answered: false })
            fetched = fetched.After(heldBoluses);
        if (fetched.Gap is { } gap && window is null && unanswered is null)
            _logger.LogWarning(
                "[{Source}] The pump-logs window starting {Gap:yyyy-MM-dd} of device {Device} was not answered; the position stays before it and the next sync reads it again unless it gives the window up",
                ConnectorSource, gap.From, device.AssignmentId);
        else if (fetched.Gap is { } rangeGap && !readsOwed)
            _logger.LogWarning(
                "[{Source}] The pump-logs window starting {Gap:yyyy-MM-dd} of device {Device} was not answered; {Next}",
                ConnectorSource, rangeGap.From, device.AssignmentId,
                unanswered is null ? "run the range again to read it" : "the next scheduled syncs read it");
        var clock = TandemPumpClock.Of(time, allEvents, clockChanges);
        var held = follows is null
            ? null
            : await ReadHeldExercisesAsync(
                region, pumperId, device, pump, time, follows, position, fetchFrom, now, config, session, cancellationToken);

        DropEventsAhead(allEvents, clock, now);
        // What is published starts with the first day of the read.
        completeFrom = fetched.Answered ? completeFrom?.Date : null;

        // A run without an event stores none, so it moves no resume point past what it skipped.
        var skipped = !readsOwed && allEvents.Count > 0 && start.Date > resumePoint
            ? new HistoryStretch(resumePoint, start.Date)
            : null;
        if ((unanswered?.Hull(skipped) ?? skipped) is { } owes)
            await OweHistoryAsync(device, owes, cancellationToken);

        if (allEvents.Count == 0)
        {
            await RememberAsync(null);
            return new EventsRead(null, completeFrom);
        }

        // What the payload is complete through: the ceiling only when the fetch reached it.
        var fetchedThrough = fetchTo < ceiling ? null : (DateTime?)ceiling;

        var zone = TandemPumpClock.Of(time, [], []);
        var records = WithHeldBoluses(
            MapEvents(pump, allEvents, clock, fetchedThrough, config), pump, allEvents, heldBoluses,
            heldBoluses is null ? clock : TandemPumpClock.Of(
                time, [.. heldBoluses.Events, .. heldBoluses.Anchors, .. allEvents], clockChanges), now);
        // The store never writes over a calculation it holds, so one whose first message may still be read waits for it.
        if (!fetched.Answered && records.Boluses is { } decomposed)
            decomposed.BolusCalculations.RemoveAll(decomposed.CalculationsInPart.Contains);
        var (exercise, running) = ExercisesOf(
            pump, records.ExerciseSpans, allEvents, clockChanges, held, position?.Running, time, now,
            readToNewest: fetchedThrough is not null && answered);
        var stretches = allEvents
            .Where(e => TandemEventClasses.ForEvent(e) == TandemEventClass.Basal)
            .ToDictionary(e => TandemBasalMapper.LegacyIdOf(pump, e), clock.StretchOf);
        records = records with { ExerciseSpans = exercise };
        var zoneRecords = WithHeldBoluses(
            MapEvents(pump, allEvents, zone, fetchedThrough, config), pump, allEvents, heldBoluses, zone, now);
        var dailyStatuses = Recorrecting ? DailyStatuses(pump, allEvents, clock, time) : [];

        Task<string?> PublishAsync(TandemRecords published, HashSet<SyncDataType> types) => PublishEventsAsync(
            published, zoneRecords, span => stretches.GetValueOrDefault(span.LegacyId!, -1), dailyStatuses,
            types, window, result, config, cancellationToken);

        // A run that ends between two publishes has stored some types up to now and others not at all.
        if (holdsStart)
            await StorePositionAsync(device, TandemPosition.HeldFrom(position, holdFrom), cancellationToken);

        var before = others.Count > 0 && start < resumePoint;
        var unclosed = await PublishAsync(records, before ? asked : activeTypes);
        if (before)
            unclosed = await PublishAsync(records.Since(resumePoint.Date), others) ?? unclosed;

        await RememberAsync(running);

        if (result.Success && follows is not null)
            await ReadOpenExercisesAgainAsync(
                region, pumperId, device, pump, time, follows, answered ? fetchFrom.Date : null, activeTypes, ceiling,
                now, result, config, session, cancellationToken);

        return new EventsRead(unclosed, completeFrom);

        async Task RememberAsync(IReadOnlyList<TandemRunningExercise>? exercises)
        {
            if (readsOwed)
                return;

            var readTo = await RememberReadAsync(
                device, position, fetched, allEvents, clock, exercises, window is null, holdsStart ? holdFrom : null, result.Success, fetchFrom, end, now, time, cancellationToken);
            if (window is null && readTo is { } through)
                await RememberReadThroughAsync(
                    device.AssignmentId, Families(config), ReadFrom(through, time), readThrough, cancellationToken);
        }
    }

    /// <summary>
    /// Removes the events of <paramref name="events"/> dated after <see cref="DeviceClockSkew.LatestCredible"/>
    /// by <paramref name="clock"/>: a pump clock that ran ahead logged them, and they have not happened yet.
    /// </summary>
    /// <returns>How many events were removed.</returns>
    private int DropEventsAhead(List<TandemPumpEvent> events, TandemPumpClock clock, DateTime now)
    {
        var latestCredible = DeviceClockSkew.LatestCredible(now);
        var ahead = events.RemoveAll(e => clock.ToUtc(e) > latestCredible);
        if (ahead > 0)
            _logger.LogWarning(
                "[{Source}] {Count} pump events are dated after {LatestCredible:yyyy-MM-dd HH:mm} UTC and are not published: the pump clock ran ahead",
                ConnectorSource, ahead, latestCredible);
        return ahead;
    }

    /// <summary>
    /// Reads the log of the pump a sync follows over <paramref name="pumpDates"/>, dates as the pump clock
    /// read them, and maps it as a sync does, without publishing anything or recording any state.
    /// </summary>
    /// <remarks>
    /// The sync fetches by the dates it expects the events at, which stops at now. A stretch the pump
    /// logged with its clock ahead is under the dates that clock read, so it is read here by those dates,
    /// and so is each stretch whose real dates <paramref name="pumpDates"/> cover but whose pump dates the
    /// clock changes put elsewhere (<see cref="TandemPumpClock.ShiftedPumpDates"/>).
    /// </remarks>
    /// <param name="config">The connector's configuration.</param>
    /// <param name="pumpDates">The pump dates to read.</param>
    /// <param name="windowRead">Told of each window of pump dates as it is read.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The history, or <c>null</c> when the source refused the sign-in or the account has no such pump.
    /// </returns>
    public async Task<TandemPumpHistory?> ReadPumpHistoryAsync(
        TandemConnectorConfiguration config,
        IReadOnlyList<(DateOnly From, DateOnly To)> pumpDates, Action<TandemWindowRead>? windowRead,
        CancellationToken cancellationToken)
    {
        if (await SignInAsync(config, cancellationToken) is not { } session)
            return null;

        var pumperId = (await TokenProvider.GetCachedSessionAsync())?.Metadata
            ?.GetValueOrDefault(TandemAuthTokenProvider.PumperIdKey);
        if (string.IsNullOrEmpty(pumperId))
            return null;

        var region = TandemConstants.ForRegion(config.Region);
        var pumper = await _apiClient.GetPumperAsync(region, session.Token, pumperId, cancellationToken);
        if (ChooseDevice(pumper?.Pumps ?? [], config.PumpSerialNumber) is not { } device)
            return null;

        var pump = await PumpKeyAsync(device, remember: false, cancellationToken);
        var time = await ReadTimeAsync(config, cancellationToken);
        var (events, clockChanges) = await FetchEventsAsync(
            region, pumperId, device.AssignmentId, Windows(pumpDates), eventIdsFilter: null, config, session,
            cancellationToken, windowRead);
        var clock = TandemPumpClock.Of(time, events, clockChanges);

        List<(DateOnly From, DateOnly To)> shifted =
        [
            .. pumpDates.SelectMany(range => clock.ShiftedPumpDates(range.From, range.To)).Distinct()
                .Where(range => !pumpDates.Any(read => read.From <= range.From && range.To <= read.To)),
        ];
        if (shifted.Count > 0)
        {
            var (more, moreChanges) = await FetchEventsAsync(
                region, pumperId, device.AssignmentId, Windows(shifted), eventIdsFilter: null, config, session,
                cancellationToken, windowRead);
            events = [.. events.Concat(more).DistinctBy(e => (e.SequenceGroup, e.SeqNum))];
            clockChanges = [.. clockChanges.Concat(moreChanges).DistinctBy(e => (e.SequenceGroup, e.SeqNum))];
            clock = TandemPumpClock.Of(time, events, clockChanges);
        }

        var ceiling = TimeBounds.Earlier(Clock.GetUtcNow().UtcDateTime, ParseWallClockUtc(device.MaxDateOfEvents, time));
        var fetchedThrough = pumpDates.Count > 0 && pumpDates.Max(range => range.To).ToDateTime(TimeOnly.MinValue) >= ceiling.Date
            ? (DateTime?)ceiling
            : null;

        var dailyStatuses = DailyStatuses(pump, events, clock, time);

        return new TandemPumpHistory(
            device, clock, [.. pumpDates, .. shifted], events,
            MapEvents(pump, events, clock, fetchedThrough, config),
            MapEvents(pump, events, TandemPumpClock.Of(time, [], []), fetchedThrough, config),
            dailyStatuses);

        IEnumerable<(DateTime Start, DateTime End)> Windows(IEnumerable<(DateOnly From, DateOnly To)> ranges) =>
            ranges.SelectMany(range => Chunk(range.From.ToDateTime(TimeOnly.MinValue), range.To.ToDateTime(TimeOnly.MinValue)));
    }

    /// <summary>
    /// The events and clock changes of <paramref name="deviceAssignmentId"/> over <paramref name="windows"/>,
    /// each once: an event in more than one window is kept by its (sequenceGroup, sequenceNumber) identity.
    /// With <paramref name="filterOnClient"/> only the events <paramref name="eventIdsFilter"/> names and the
    /// clock changes among them are decoded, since the service returns every event whatever it is asked for;
    /// the reads that need the whole log leave it unset.
    /// </summary>
    private async Task<FetchedEvents> FetchEventsAsync(
        TandemConstants.RegionUrls region, string pumperId, string deviceAssignmentId,
        IEnumerable<(DateTime Start, DateTime End)> windows, int[]? eventIdsFilter,
        TandemConnectorConfiguration config, TokenSession session, CancellationToken cancellationToken,
        Action<TandemWindowRead>? windowRead = null, bool filterOnClient = false)
    {
        HashSet<int>? decoded = filterOnClient && eventIdsFilter is not null
            ? [.. eventIdsFilter, .. TandemPumpClock.ClockChangeIds]
            : null;
        var events = new List<TandemPumpEvent>();
        var clockChanges = new List<TandemPumpEvent>();
        var anchors = new List<TandemPumpEvent>();
        var seenEvents = new HashSet<(long, uint)>();
        var seenChanges = new HashSet<(long, uint)>();
        var gapsBefore = new Dictionary<(long, uint), int>();
        var gaps = new List<(DateTime From, DateTime Through)>();
        foreach (var (windowStart, windowEnd) in windows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var response = await FetchWindowAsync(
                region, pumperId, deviceAssignmentId, windowStart, windowEnd, eventIdsFilter,
                config, session, cancellationToken);
            if (response is null)
                gaps.Add((windowStart, windowEnd));
            foreach (var logEvent in response?.Events ?? [])
                if ((decoded is null || decoded.Contains(logEvent.EventCode))
                    && seenEvents.Add((logEvent.SequenceGroup, logEvent.SequenceNumber)))
                {
                    events.Add(TandemEventDecoder.Decode(logEvent, _logger));
                    gapsBefore[(logEvent.SequenceGroup, logEvent.SequenceNumber)] = gaps.Count;
                }

            if (decoded is not null && response is not null)
                anchors.AddRange(AnchorsOf(response, decoded).Select(anchor => TandemEventDecoder.Decode(new TandemPumpLogEvent
                {
                    EventCode = anchor.EventCode,
                    SequenceGroup = anchor.SequenceGroup,
                    SequenceNumber = anchor.SequenceNumber,
                    PumpDateTime = anchor.PumpDateTime,
                }, _logger)));

            foreach (var logEvent in response?.ClockChanges ?? [])
                if (seenChanges.Add((logEvent.SequenceGroup, logEvent.SequenceNumber)))
                    clockChanges.Add(TandemEventDecoder.Decode(logEvent, _logger));
            windowRead?.Invoke(new TandemWindowRead(
                DateOnly.FromDateTime(windowStart), DateOnly.FromDateTime(windowEnd), response?.Events.Count ?? 0));
        }

        return new FetchedEvents(events, clockChanges, anchors, gaps, gapsBefore);
    }

    /// <summary>
    /// The event that follows each clock change of <paramref name="response"/> in its sequence group, where a
    /// read that decodes <paramref name="decoded"/> alone does not decode it. The whole log reads the clock's
    /// offset before that change from it (<see cref="TandemPumpClock"/>), so the read needs it to date what it
    /// decoded as the whole log does; an event it decodes it has already.
    /// </summary>
    private static IEnumerable<TandemPumpLogEvent> AnchorsOf(TandemPumpLogsResponse response, IReadOnlySet<int> decoded)
    {
        var log = response.Events.Concat(response.ClockChanges).ToList();
        return log.Where(set => TandemPumpClock.ClockChangeIds.Contains(set.EventCode))
            .Select(set => log
                .Where(logEvent => logEvent.SequenceGroup == set.SequenceGroup && logEvent.SequenceNumber > set.SequenceNumber)
                .MinBy(logEvent => logEvent.SequenceNumber))
            .OfType<TandemPumpLogEvent>()
            .Where(next => !decoded.Contains(next.EventCode));
    }

    /// <summary>What <see cref="FetchEventsAsync"/> read.</summary>
    /// <param name="Events">The events of every window answered.</param>
    /// <param name="ClockChanges">The clock changes the answered windows returned apart from their events.</param>
    /// <param name="Anchors">
    /// Of a read that decodes some events alone, the events of each answered window it did not decode that its
    /// clock needs (<see cref="AnchorsOf"/>), without their properties. The read's clock is built with them, so
    /// a clock change that only undecoded events follow is read as the whole log reads it. They are never mapped.
    /// </param>
    /// <param name="Gaps">The windows that were not answered, in the order they were asked for.</param>
    /// <param name="GapsBefore">How many of <paramref name="Gaps"/> were asked for before each of <paramref name="Events"/> was first read.</param>
    /// <param name="Passed">How many of <paramref name="Gaps"/> the read goes on past (<see cref="PastGap"/>).</param>
    private sealed record FetchedEvents(
        List<TandemPumpEvent> Events, List<TandemPumpEvent> ClockChanges, List<TandemPumpEvent> Anchors,
        IReadOnlyList<(DateTime From, DateTime Through)> Gaps, IReadOnlyDictionary<(long, uint), int> GapsBefore,
        int Passed = 0)
    {
        /// <summary>The first window not answered that the read does not go on past, or <c>null</c> when there is none.</summary>
        internal (DateTime From, DateTime Through)? Gap => Gaps.Count > Passed ? Gaps[Passed] : null;

        internal bool Answered => Gaps.Count == 0;

        /// <summary>Whether <paramref name="ev"/> was read before <see cref="Gap"/> was asked for.</summary>
        internal bool InOrder(TandemPumpEvent ev) => GapsBefore[(ev.SequenceGroup, ev.SeqNum)] <= Passed;

        /// <summary>This read with the windows <paramref name="earlier"/> left unanswered asked for before its own.</summary>
        internal FetchedEvents After(FetchedEvents earlier) => this with
        {
            Gaps = [.. earlier.Gaps, .. Gaps],
            GapsBefore = GapsBefore.ToDictionary(ev => ev.Key, ev => ev.Value + earlier.Gaps.Count),
        };

        /// <summary>The read as if <see cref="Gap"/> had been answered with no event.</summary>
        internal FetchedEvents PastGap() => this with { Passed = Passed + 1 };

        internal void Deconstruct(out List<TandemPumpEvent> events, out List<TandemPumpEvent> clockChanges) =>
            (events, clockChanges) = (Events, ClockChanges);
    }

    /// <summary>The status of every daily event of <paramref name="events"/>, each with the id a status of it was once stored under.</summary>
    private List<TandemDailyStatus> DailyStatuses(
        TandemPumpKey pump, IEnumerable<TandemPumpEvent> events, TandemPumpClock clock, TandemTimeResolver time)
    {
        var deviceStatus = new TandemDeviceStatusMapper(_logger, clock, pump);
        return [.. events
            .Where(e => TandemEventClasses.ForEvent(e) == TandemEventClass.DeviceStatus)
            .SelectMany(e => deviceStatus.Map([e]).Select(status =>
                new TandemDailyStatus(status, time.ToUtc(e.RawTimestampSeconds), pump.Qualifier is null ? TandemDeviceStatusMapper.IdWithoutPump(e) : null)))];
    }

    /// <summary>
    /// The records <paramref name="events"/> map to, by event class. A class with no events maps to
    /// <c>null</c>, so a sync publishes nothing for it.
    /// </summary>
    private TandemRecords MapEvents(
        TandemPumpKey pump, IReadOnlyCollection<TandemPumpEvent> events, TandemPumpClock clock, DateTime? fetchedThrough,
        TandemConnectorConfiguration config)
    {
        var groups = events
            .Select(e => (Event: e, Class: TandemEventClasses.ForEvent(e)))
            .Where(x => x.Class != null)
            .GroupBy(x => x.Class!.Value, x => x.Event)
            .ToDictionary(g => g.Key, g => g.ToList());

        return new TandemRecords(
            groups.TryGetValue(TandemEventClass.CgmReading, out var cgmEvents)
                ? new TandemCgmMapper(_logger, clock, pump).Map(cgmEvents)
                : null,
            groups.TryGetValue(TandemEventClass.Bolus, out var bolusEvents)
                ? new TandemBolusMapper(_logger, clock, pump).Map(bolusEvents)
                : null,
            groups.TryGetValue(TandemEventClass.Basal, out var basalEvents)
                ? new TandemBasalMapper(_logger, clock, pump).Map(basalEvents, fetchedThrough, config.IgnoreZeroUnitBasal)
                : null,
            new TandemDeviceEventMapper(_logger, clock, pump).Map(Concat(groups, TandemEventClass.Cartridge,
                TandemEventClass.CgmStartJoinStop, TandemEventClass.BasalSuspension, TandemEventClass.BasalResume)),
            new TandemSystemEventMapper(_logger, clock, pump).Map(Concat(groups, TandemEventClass.Alarm, TandemEventClass.CgmAlert)),
            groups.TryGetValue(TandemEventClass.UserMode, out var userModeEvents)
                ? new TandemUserModeMapper(_logger, clock, pump).Map(userModeEvents)
                : null,
            groups.TryGetValue(TandemEventClass.DeviceStatus, out var dailyBasal)
                ? new TandemDeviceStatusMapper(_logger, clock, pump).Map(dailyBasal)
                : null);
    }

    private async Task<TandemPumpKey> PumpKeyAsync(TandemBffPump device, bool remember, CancellationToken cancellationToken) =>
        TandemPumpKey.Of(device, await BareKeyOwnerAsync(device.AssignmentId, remember, cancellationToken));

    private Task<TandemPosition?> PositionAsync(TandemBffPump device, CancellationToken cancellationToken) =>
        ReadStateBestEffortAsync(
            "read the pump position; resuming from stored records",
            null,
            () => VendorStateAsync<TandemPosition>(TandemPosition.StateKey(device.AssignmentId), cancellationToken),
            cancellationToken);

    /// <summary>
    /// Stores the position <paramref name="events"/> take the pump to. It moves only through the last window
    /// answered in order, so the next sync reads the first window left unanswered again. An open-ended run
    /// (<paramref name="openEnded"/>) counts the syncs in a row that left that window unanswered, and a run that
    /// published and makes the window one the read gives up (<see cref="TandemFailedSyncs.GivesUpAt"/>) goes on
    /// past it: its position moves on, and the next sync starts on the day after it
    /// (<see cref="TandemPosition.NotBefore"/>), or at <paramref name="end"/> when the window reached it, since
    /// what the pump logs after the run is still to be read. A run that is not open-ended never moves a position
    /// held before an unanswered window, which is left to the open-ended read.
    /// A run that no position leads back to (<paramref name="holdFrom"/>) holds it at its own start until it published, and at a
    /// window it left unanswered.
    /// </summary>
    /// <returns>
    /// The time up to which the run published the whole log from its start on, less the windows given up, or
    /// <c>null</c> when it left something out.
    /// </returns>
    private async Task<DateTime?> RememberReadAsync(
        TandemBffPump device, TandemPosition? position, FetchedEvents fetched, IEnumerable<TandemPumpEvent> events,
        TandemPumpClock clock, IReadOnlyList<TandemRunningExercise>? running, bool openEnded, DateTime? holdFrom, bool published,
        DateTime fetchFrom, DateTime end, DateTime now, TandemTimeResolver time, CancellationToken cancellationToken)
    {
        var read = fetched;
        var failed = openEnded ? null : position?.Unanswered;
        DateTime? notBefore = null;
        if (openEnded && fetched.Gap is { } gap)
        {
            failed = TandemFailedSyncs.After(position?.Unanswered, WindowId(gap), now);
            if (failed.GivesUpAt(now) && published)
            {
                _logger.LogWarning(
                    "[{Source}] Gave up reading the pump-logs window {From:yyyy-MM-dd} to {Through:yyyy-MM-dd} of device {Device} after {Syncs} failed syncs in a row; the next sync starts after it",
                    ConnectorSource, gap.From, gap.Through, device.AssignmentId, failed.Count);
                notBefore = TimeBounds.Earlier(gap.Through.AddDays(1), end);
                read = fetched.PastGap();
                failed = read.Gap is { } following ? TandemFailedSyncs.After(null, WindowId(following), now) : null;
            }
        }

        var reached = TandemPosition.Of(events.Where(read.InOrder), clock, running);
        var next = position;
        if (holdFrom is { } heldFrom && !published)
            next = TandemPosition.HeldFrom(position, heldFrom);
        else if (holdFrom is { } from && read.Gap is { } before && before.From < position?.At)
            next = TandemPosition.HeldFrom(position, TimeBounds.Later(before.From, from.Date));
        else if (openEnded && read.Gap is { } hold && position is null)
            // The held day of a bolus lies before the run's own first day. Held there, the next run would ask for both in
            // one window, and a day that is never answered would take the days after it along.
            next = TandemPosition.HeldAt(reached, TimeBounds.Later(hold.From, fetchFrom.Date), running);
        else if (published && reached is not null && reached.IsAfter(position) && (openEnded || position?.Unanswered is null))
            next = reached;
        // A position held back is let go although the pump logged nothing after its event.
        else if (openEnded && published && position is not null && reached is not null
            && !position.IsAfter(reached) && reached.At > position.At)
            next = position with { At = reached.At };

        var complete = published && read.Gap is null;
        // Once every type was read past the window given up, the bound only hides history from a type switched on later.
        if (next is not null)
            next = next with
            {
                Unanswered = failed,
                NotBefore = notBefore ?? (openEnded && complete && ReadFrom(next.At, time) >= next.NotBefore ? null : next.NotBefore),
            };
        if (next is not null && (holdFrom is not null || !next.Equals(position)))
            await StorePositionAsync(device, next, cancellationToken);

        return complete ? next?.At : null;
    }

    /// <summary>
    /// Where the sync after one that read a pump to <paramref name="newest"/> starts. The log is asked for by pump dates,
    /// and a pump behind UTC logs its evening under the day before the UTC date.
    /// </summary>
    private static DateTime ReadFrom(DateTime newest, TandemTimeResolver time)
    {
        var from = newest - CatchUpOverlap;
        return TimeBounds.Earlier(from, PumpDate(from, time).AddDays(1).AddTicks(-1));
    }

    private Task StorePositionAsync(TandemBffPump device, TandemPosition position, CancellationToken cancellationToken) =>
        WriteStateBestEffortAsync(
            "record the pump position",
            () => SetVendorStateAsync(TandemPosition.StateKey(device.AssignmentId), position, cancellationToken),
            cancellationToken);

    private static string WindowId((DateTime From, DateTime Through) window) =>
        window.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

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

    /// <param name="records">The records the events map to.</param>
    /// <param name="zone">The records the same events map to in the zone alone (<see cref="TandemClockReads"/>).</param>
    /// <param name="stretchOf">The clock stretch (<see cref="TandemPumpClock.StretchOf(TandemPumpEvent)"/>) of the event a basal span starts at.</param>
    /// <param name="dailyStatuses">Every daily status the fetch holds on a re-correction, so the stored ones move with their clock; empty for an ordinary run.</param>
    /// <param name="activeTypes">The record types the run publishes.</param>
    /// <param name="window">The span of a bounded run's own window, or <c>null</c> for an open-ended run.</param>
    /// <param name="result">The run's result.</param>
    /// <param name="config">The connector's configuration.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What the run has to say about a span it could not close, or <c>null</c>.</returns>
    /// <remarks>
    /// <para>
    /// A publish never overwrites a temp basal or a bolus calculation already stored, so those the pump's
    /// clock changes move are moved first by their stored rows (<see cref="ITreatmentPublisher.RedateTempBasalsAsync"/>).
    /// The other records upsert on their ids and take their new times as they are written.
    /// </para>
    /// <para>
    /// A re-correction (<see cref="SyncRequest.IsRecorrection"/>) moves every fetched temp basal, bolus,
    /// carb intake and bolus calculation, not only those the clock changes read, and before the window
    /// filter, so a record the new zone moves across the window's edge moves with the rest of its dose.
    /// It soft-deletes no span and publishes the exercise spans whole, since they begin at their start
    /// event and a re-correction ends now. The span the fetch bound ends keeps its stored length, as
    /// <c>tandem-redate</c> keeps it, so its end moves with its start.
    /// </para>
    /// <para>
    /// The basal spans are published one batch per clock stretch, because the store reconciles a batch
    /// over the times it spans, soft-deleting the source's spans there that the batch does not carry.
    /// Across a clock change the pump dates fetched do not cover one run of real time: a stretch the pump
    /// logged with its date set wrong lies under other pump dates, so its spans can sit, stored at their
    /// real times, between two stretches the fetch read without them. Each batch's reconcile keeps every
    /// span of the run, so a stretch the clock resolved into another's times deletes none of its spans.
    /// </para>
    /// </remarks>
    private async Task<string?> PublishEventsAsync(
        TandemRecords records, TandemRecords zone, Func<TempBasal, int> stretchOf,
        IReadOnlyList<TandemDailyStatus> dailyStatuses, HashSet<SyncDataType> activeTypes,
        PublishWindow? window, SyncResult result, TandemConnectorConfiguration config, CancellationToken cancellationToken)
    {
        // The records a padded day can only complete, rather than carry whole: a bolus reassembled
        // from messages either side of the edge, a span closed by an event beyond it. The padded
        // day's own are the neighbouring window's to publish.
        List<T> Inside<T>(List<T> list, Func<T, DateTime> at) =>
            window is { } bounds ? list.Where(record => bounds.Holds(at(record))).ToList() : list;

        if (records.SensorGlucose is { } sensorGlucose)
            await PublishRecordTypeAsync(result, activeTypes, sensorGlucose, config, cancellationToken);

        if (records.Boluses is { } decomposed)
        {
            var withoutAmount = Inside(decomposed.WithoutAmount, at => at).Count;
            if (withoutAmount > 0 && activeTypes.Contains(SyncDataType.Boluses))
            {
                result.DosesUnreadable += withoutAmount;
                _logger.LogWarning(
                    "[{Source}] Left out {Count} boluses with no delivered amount in the pump log",
                    ConnectorSource, withoutAmount);
            }

            await RedateAsync(result, activeTypes, SyncDataType.Boluses, Recorrecting ? decomposed.Boluses : [],
                (treatments, moved) => treatments.RedateBolusesAsync(moved, ConnectorSource, cancellationToken));
            await PublishRecordTypeAsync(result, activeTypes,
                await SettledWithStoredAsync(
                    Inside(decomposed.Boluses, record => record.Timestamp), decomposed.InPart, activeTypes, cancellationToken),
                config, cancellationToken);
            await RedateAsync(result, activeTypes, SyncDataType.CarbIntake, Recorrecting ? decomposed.CarbIntakes : [],
                (treatments, moved) => treatments.RedateCarbIntakesAsync(moved, ConnectorSource, cancellationToken));
            await PublishRecordTypeAsync(result, activeTypes,
                Inside(decomposed.CarbIntakes, record => record.Timestamp),
                config, cancellationToken);
            var calculations = Inside(decomposed.BolusCalculations, record => record.Timestamp);
            await RedateAsync(result, activeTypes, SyncDataType.BolusCalculations,
                Recorrecting
                    ? decomposed.BolusCalculations
                    : calculations.Where(TandemClockReads.Of(
                        zone.Boluses?.BolusCalculations, record => record.LegacyId, record => (record.Timestamp, null))),
                (treatments, moved) => treatments.RedateBolusCalculationsAsync(moved, ConnectorSource, cancellationToken));
            await PublishRecordTypeAsync(result, activeTypes, calculations, config, cancellationToken);
        }

        string? unclosed = null;
        if (records.Basals is { } spans)
        {
            // The padded day held no further delivery event, so this span ran longer than the day
            // the fetch reached past the window and is the tenant's to chase, not silently absent.
            if (spans.UnclosedFrom is { } unclosedFrom && window is { } bounds && bounds.Holds(unclosedFrom))
                unclosed =
                    $"The basal span starting {unclosedFrom.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} "
                    + "UTC is not published: the delivery event that ends it is more than a day above the window.";

            var published = Inside(spans.Spans, record => record.StartTimestamp);
            var kept = published.Select(span => span.LegacyId).OfType<string>().ToHashSet();
            DateTime? keepLengthAt = Recorrecting ? spans.Spans.Max(span => (DateTime?)span.StartTimestamp) : null;
            await RedateAsync(result, activeTypes, SyncDataType.TempBasals,
                Recorrecting
                    ? spans.Spans
                    : published.Where(TandemClockReads.Of(
                        zone.Basals?.Spans, span => span.LegacyId, span => (span.StartTimestamp, span.EndTimestamp))),
                (treatments, moved) => treatments.RedateTempBasalsAsync(moved, ConnectorSource, cancellationToken, keepLengthAt));

            List<List<TempBasal>> batches = published.Count == 0
                ? [published]
                : [.. published.GroupBy(stretchOf).Select(batch => batch.ToList())];
            foreach (var batch in batches)
                await PublishRecordTypeAsync(result, activeTypes, batch, config, cancellationToken,
                    publish: (publisher, spans, source, origin, token) =>
                        publisher.Treatments.PublishTempBasalsAsync(
                            spans, source, origin, token, kept, reconcile: !Recorrecting,
                            positionOf: TandemBasalMapper.PositionOf));
        }

        await PublishRecordTypeAsync(result, activeTypes, records.DeviceEvents, config, cancellationToken);

        await PublishRecordTypeAsync(result, activeTypes, records.SystemEvents, config, cancellationToken);

        if (records.ExerciseSpans is { } exercise)
            await PublishRecordTypeAsync(result, activeTypes,
                Recorrecting ? exercise : Inside(exercise, record => record.StartTimestamp),
                config, cancellationToken);

        if (activeTypes.Contains(SyncDataType.DeviceStatus) && Publisher is { IsAvailable: true } publisher
            && !await publisher.Device.RedatePumpSnapshotsAsync(SnapshotsOf(dailyStatuses), ConnectorSource, cancellationToken))
            RecordPublishOutcome(result, SyncDataType.DeviceStatus, 0, success: false);

        if (records.DeviceStatuses is { } deviceStatuses)
            await PublishRecordTypeAsync(result, activeTypes, deviceStatuses, config, cancellationToken);

        return unclosed;
    }

    /// <summary>
    /// The snapshots a status was stored as: under its id, and for a pump that owns the bare keys under
    /// the id it had before its id named the pump.
    /// </summary>
    private static IEnumerable<PumpSnapshot> SnapshotsOf(IEnumerable<TandemDailyStatus> dailyStatuses) =>
        dailyStatuses.SelectMany(daily => new[] { daily.Status.Id, daily.IdWithoutPump }
            .OfType<string>()
            .Select(id => new PumpSnapshot
            {
                LegacyId = id,
                Timestamp = daily.Status.Mills.ToUtcDateTime(),
                UtcOffset = daily.Status.UtcOffset,
                Clock = daily.Status.Pump?.Clock,
            }));

    /// <summary>
    /// Moves the stored rows of <paramref name="moved"/> through <paramref name="redate"/> when their type
    /// is published. A failure fails the run as a failed publish of the type does.
    /// </summary>
    private async Task RedateAsync<T>(
        SyncResult result, HashSet<SyncDataType> activeTypes, SyncDataType type, IEnumerable<T> moved,
        Func<ITreatmentPublisher, List<T>, Task<bool>> redate)
    {
        if (Recorrecting)
            MarkRedated<T>();
        var records = moved.ToList();
        if (records.Count == 0 || !activeTypes.Contains(type) || Publisher is not { IsAvailable: true } publisher)
            return;
        if (!await redate(publisher.Treatments, records))
            RecordPublishOutcome(result, type, 0, success: false);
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
    /// Where a scheduled sync of the pump starts: the earliest point of its <see cref="Families"/>,
    /// so no active data type is missed, never after the pump's <paramref name="position"/> and never before
    /// its <see cref="TandemPosition.NotBefore"/>.
    /// </summary>
    private DateTime ResumePoint(SyncRequest request, TandemConnectorConfiguration config, TandemPosition? position)
    {
        var stored = Families(config).Keys.Min(family => request.Resume.Point(family))
            ?? ConcreteFirstSyncStart(config);
        return TimeBounds.Later(TimeBounds.Earlier(stored, position?.At), position?.NotBefore);
    }

    /// <summary>
    /// Resolves the start of the sync window from the caller's bound and <paramref name="resumePoint"/>. It is
    /// never earlier than <paramref name="first"/>, the pump's first event, which is where
    /// <see cref="ClampNotice"/> reports a caller's bound below.
    /// </summary>
    private DateTime ResolveStart(SyncRequest request, DateTime? first, DateTime resumePoint)
    {
        // The pump's own range is how far back this source goes, so an open start begins at its
        // first event.
        var start = ResumeFrom(request, () => resumePoint) ?? first ?? DefaultInitialSyncFloor();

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
