using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Constants;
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
using Polly.CircuitBreaker;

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
    ///     what it leaves out above them is recorded as owed (<see cref="TandemOwedHistory"/>). The newest basal is read
    ///     again with the one that ends it (<see cref="FromRunningBasal"/>).
    /// </summary>
    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, TandemConnectorConfiguration config) =>
        [
            .. Families(config).Keys.Select(family => (ResumeKey)family),
            .. EnabledTypes(config).Contains(SyncDataType.TempBasals) ? [ResumeKey.Of(SyncDataType.TempBasals)] : Array.Empty<ResumeKey>(),
        ];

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

            var pumper = await FetchPumperAsync(region, pumperId, session, cancellationToken);
            var pumps = pumper?.Pumps ?? [];
            var device = ChooseDevice(pumps, config.PumpSerialNumber);
            if (device == null)
            {
                if (pumper?.Pumps is null)
                    RecordFetchFailure(
                        result, "Tandem Source answered without the list of pumps", ConnectorSyncReason.AnswerUnreadable);
                else if (pumps.Count == 0)
                    RecordNamedFailure(result, ConnectorSyncReason.TandemNoPump, "The account has no pump");
                else
                    RecordNamedFailure(result, ConnectorSyncReason.TandemPumpUnknown,
                        $"Pump serial '{config.PumpSerialNumber}' not found on account "
                        + $"(available: {string.Join(", ", pumps.Select(m => m.SerialNumber))})");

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
                result.Message = string.Join(" ", new[] { ClampNotice(request, device, time), UnansweredNotice(result), read.Unclosed, unclosedOwed }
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

    /// <summary>
    /// The account's pumps. Every read of the source starts here, so this is where a session that ended early is met:
    /// it is signed in again once, as for the pump log. A list that is down is left to the client's own retries.
    /// </summary>
    private async Task<TandemBffPumper> FetchPumperAsync(
        TandemConstants.RegionUrls region, string pumperId, TokenSession session, CancellationToken cancellationToken) =>
        await ExecuteWithRetryAsync(
            async () => await _apiClient.GetPumperAsync(region, session.Token, pumperId, cancellationToken)
                ?? throw new System.Text.Json.JsonException("The answer holds no list of pumps."),
            session.ReauthenticateAsync,
            maxRetries: 1,
            operationName: "FetchPumper",
            cancellationToken: cancellationToken)
        ?? throw FetchFailed("Tandem pump list");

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
    /// <param name="TellsOfItsWindows">
    /// Whether a window left unanswered says something of that window: not when the source limited the rate or no
    /// request reached it.
    /// </param>
    private readonly record struct EventsRead(string? Unclosed, DateTime? CompleteFrom, bool TellsOfItsWindows = true);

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
            return new EventsRead(null, null, TellsOfItsWindows: false);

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
        // one, the day of its resume point, it reads the held days of exercises and boluses instead,
        // and it starts no later than the basal that was running.
        var window = request.To is null
            ? (PublishWindow?)null
            : new PublishWindow(start.Date, end.Date.AddDays(1).AddTicks(-1));
        var unended = activeTypes.Contains(SyncDataType.TempBasals) && !readsOwed ? await UnendedBasalAsync(device, cancellationToken) : null;
        var fetchFrom = window is null
            ? activeTypes.Contains(SyncDataType.TempBasals) ? FromRunningBasal(start, request, unended, position, first, time) : start
            : TimeBounds.Later(start.Date.AddDays(-1), first);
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
        (_pumpLogAnswered, _pumpLogFaulted, _windowTold, _newestDayAnswered) = (false, false, false, null);
        // The days before an open-ended run are asked for apart, so that one of them left unanswered takes no new day along.
        List<(DateTime Start, DateTime End)> windows = window is null && fetchFrom.Date < start.Date
            ? [.. Chunk(fetchFrom, start.Date.AddDays(-1)), .. Chunk(start, fetchTo)]
            : [.. Chunk(fetchFrom, fetchTo)];
        FetchedEvents fetched;
        try
        {
            fetched = await FetchEventsAsync(
                region, pumperId, device.AssignmentId, windows, eventIdsFilter, config, session, owedReadLimit ?? cancellationToken,
                newestDay: window is null ? fetchTo.Date : null);
        }
        catch (Exception ex) when (readsOwed && !ConnectorFaults.IsFinalRefusal(ex)
            && (ex is HttpRequestException || CallerCancellation.IsTimeout(ex, cancellationToken)))
        {
            _logger.LogWarning(ex, "[{Source}] The owed pump-logs of device {Device} were not answered", ConnectorSource, device.AssignmentId);
            ReportUnanswered(result, windows.Select(day => new TandemUnansweredWindow(day.Start, day.End)), window);
            return new EventsRead(null, null, _windowTold);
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
                region, pumperId, device, time, [.. allEvents, .. fetched.Untimed], position, fetchFrom, activeTypes, config, session, cancellationToken)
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
        ReportUnanswered(result, fetched.Gaps, window);
        // A window of past days can end before a set of the clock that says how far off they were.
        List<TandemPumpEvent> dating = window is null ? allEvents : [.. allEvents, .. TandemPumpClock.AnchorsAfter(allEvents, clockChanges)];
        var clock = TandemPumpClock.Of(time, dating, clockChanges);
        var misread = readsOwed || position is not { SequenceNumber: > 0 }
            ? null
            : TandemPumpClock.MisreadBeforeSet(time, dating, clockChanges, position.SequenceGroup, position.SequenceNumber);
        var held = follows is null
            ? null
            : await ReadHeldExercisesAsync(
                region, pumperId, device, pump, time, follows, position, fetchFrom, now, config, session, cancellationToken);

        var ahead = DropEventsAhead(allEvents, clock, now);
        ReportLeftOut(pump, activeTypes, fetched.Untimed, ahead);
        Unread.Take(UnreadRecordKind.Record, [.. allEvents
            .Where(ev => TypeOf(ev) is { } type && asked.Contains(type) && (window is not { } own || own.Holds(clock.ToUtc(ev))))
            .Select(ev => new FeedRecord(RecordKeyOf(pump, ev), At: null, IsUnread: false))]);
        // What is published starts with the first day of the read.
        completeFrom = fetched.Answered ? completeFrom?.Date : null;

        // A run without an event stores none, so it moves no resume point past what it skipped.
        var skipped = !readsOwed && allEvents.Count > 0 && start.Date > resumePoint
            ? new HistoryStretch(resumePoint, start.Date)
            : null;
        if ((unanswered?.Hull(skipped) ?? skipped) is { } owes)
        {
            await OweHistoryAsync(device, owes, cancellationToken);
            ReportHistoryToCome(owes);
        }

        if (misread is { } wrong && MisreadDays(wrong, first, window is null ? start.Date : null) is { } days)
        {
            _logger.LogInformation(
                "[{Source}] The clock of device {Device} was set after the last sync; the records from {From:yyyy-MM-dd} to {To:yyyy-MM-dd} are read again with the time it had",
                ConnectorSource, device.AssignmentId, days.From, days.To);
            await OweHistoryAsync(device, days, cancellationToken);
        }

        if (allEvents.Count == 0 && fetched.Untimed.Count == 0)
        {
            await RememberAsync(null);
            return new EventsRead(null, completeFrom, _windowTold);
        }

        // What the payload is complete through: the ceiling only when the fetch reached it.
        var fetchedThrough = fetchTo < ceiling ? null : (DateTime?)ceiling;

        var zone = TandemPumpClock.Of(time, [], []);
        var gaps = new TandemReadGaps(fetched.Gaps, fetched.Untimed, clock.Changes);
        List<TandemPumpEvent> bolusEvents = [.. allEvents.Concat(fetched.Untimed).Where(IsBolus)];
        var records = WithHeldBoluses(
            MapEvents(pump, allEvents, fetched.Untimed, clock, gaps, fetchedThrough, config), pump, bolusEvents, heldBoluses,
            heldBoluses is null ? clock : TandemPumpClock.Of(
                time, [.. heldBoluses.Events, .. heldBoluses.Anchors, .. allEvents], clockChanges), now);
        // The store never writes over a calculation it holds, so one whose first message may still be read waits for it.
        if (!fetched.Answered && records.Boluses is { } decomposed)
            decomposed.BolusCalculations.RemoveAll(decomposed.CalculationsInPart.Contains);
        var (exercise, running) = ExercisesOf(
            pump, records.ExerciseSpans, allEvents, clockChanges, held, position?.Running, time, now,
            readToNewest: fetchedThrough is not null && answered, gaps);
        var stretches = allEvents
            .Where(e => TandemEventClasses.ForEvent(e) == TandemEventClass.Basal)
            .ToDictionary(e => TandemBasalMapper.LegacyIdOf(pump, e), clock.StretchOf);
        records = records with { ExerciseSpans = exercise };
        var zoneRecords = WithHeldBoluses(
            MapEvents(pump, allEvents, fetched.Untimed, zone, gaps, fetchedThrough, config), pump, bolusEvents, heldBoluses, zone, now);
        var dailyStatuses = Recorrecting ? DailyStatuses(pump, allEvents, clock, time) : [];

        Task<string?> PublishAsync(TandemRecords published, HashSet<SyncDataType> types) => PublishEventsAsync(
            published, zoneRecords, span => stretches.GetValueOrDefault(span.LegacyId!, -1), dailyStatuses,
            types, window, result, config, cancellationToken);

        // A run that ends between two publishes has stored some types up to now and others not at all.
        if (holdsStart)
            await StorePositionAsync(device, TandemPosition.HeldFrom(position, holdFrom), cancellationToken);

        if (!Recorrecting && activeTypes.Contains(SyncDataType.TempBasals))
        {
            var ended = await EndStoredBasalsAsync(records.Basals, result, cancellationToken);
            // The window left out can hold the basal, or the one that ends it.
            var leftOut = window is null && !fetched.Answered;
            if (!readsOwed && (!ended || leftOut))
                await RememberUnendedBasalAsync(device, unended, RunningBasal(start, request, unended), cancellationToken);
            else if (window is null)
                await RememberUnendedBasalAsync(device, unended, null, cancellationToken);
        }

        var before = others.Count > 0 && start < resumePoint;
        var unclosed = await PublishAsync(records, before ? asked : activeTypes);
        if (before)
            unclosed = await PublishAsync(records.Since(resumePoint.Date), others) ?? unclosed;

        await RememberAsync(running);

        if (result.Success && follows is not null)
            await ReadOpenExercisesAgainAsync(
                region, pumperId, device, pump, time, follows, answered ? fetchFrom.Date : null, activeTypes, ceiling,
                now, result, config, session, cancellationToken);

        return new EventsRead(unclosed, completeFrom, _windowTold);

        async Task RememberAsync(IReadOnlyList<TandemRunningExercise>? exercises)
        {
            if (readsOwed)
                return;

            var (read, readTo) = await RememberReadAsync(
                device, position, fetched, allEvents, clock, exercises, window is null, holdsStart ? holdFrom : null,
                result.Success, fetchFrom, end, now, time, cancellationToken);
            RecordFault(result, read);
            if (window is null && readTo is { } through)
                await RememberReadThroughAsync(
                    device.AssignmentId, Families(config), ReadFrom(through, time), readThrough, cancellationToken);
        }
    }

    /// <summary>
    /// Names in <paramref name="result"/> the pump dates of the run's own <paramref name="window"/>, or of an open-ended
    /// run, of the <paramref name="gaps"/> it read, those the run gives up among them.
    /// </summary>
    private static void ReportUnanswered(SyncResult result, IEnumerable<TandemUnansweredWindow> gaps, PublishWindow? window)
    {
        foreach (var gap in gaps.OrderBy(gap => gap.From))
        {
            var from = DateOnly.FromDateTime(window is { } lower ? TimeBounds.Later(gap.From, lower.From) : gap.From);
            var through = DateOnly.FromDateTime(window is { } upper ? TimeBounds.Earlier(gap.Through, upper.Through) : gap.Through);
            // A day beyond the range that a record at its edge needs: that record can be incomplete, so it is named too.
            if (from > through)
                (from, through) = (DateOnly.FromDateTime(gap.From), DateOnly.FromDateTime(gap.Through));
            if (result.UnansweredDays is [.., var last] && from <= last.Through.AddDays(1))
                result.UnansweredDays[^1] = last with { Through = through > last.Through ? through : last.Through };
            else
                result.UnansweredDays.Add(new UnansweredDays(from, through));
        }
    }

    /// <summary>The <see cref="SyncResult.UnansweredDays"/> of the run for the log, or <c>null</c> when every date was answered.</summary>
    private static string? UnansweredNotice(SyncResult result) =>
        result.UnansweredDays.Count == 0
            ? null
            : "The pump log was not answered for "
              + string.Join(", ", result.UnansweredDays.Select(days => PumpDates(days.From, days.Through))) + ".";

    /// <summary>
    /// Fails the run when a window that the read does not go on past has a <see cref="TandemUnansweredWindow.Fault"/>:
    /// the source can be out, and a person is told so. What the other windows held is stored by then. A piece of the
    /// owed history fails no run (<see cref="ReadOwedHistoryAsync"/>).
    /// </summary>
    private static void RecordFault(SyncResult result, FetchedEvents read)
    {
        if (read.Gaps.Skip(read.Passed).FirstOrDefault(gap => gap.Fault is not null)?.Fault is { } fault)
            RecordFetchFailure(result, UnansweredNotice(result)!, fault);
    }

    private static string PumpDates(DateOnly from, DateOnly through) =>
        string.Create(CultureInfo.InvariantCulture, $"{from:yyyy-MM-dd} to {through:yyyy-MM-dd}");

    /// <summary>
    /// Reports the records left out before they are mapped: those of the <paramref name="untimed"/> events, whose doses
    /// the bolus mapper reports itself (<see cref="TandemBolusResult.Doses"/>), and the boluses among the events of
    /// <paramref name="ahead"/> (<see cref="DropEventsAhead"/>), whose time the pump clock got wrong.
    /// </summary>
    private void ReportLeftOut(
        TandemPumpKey pump, HashSet<SyncDataType> activeTypes, IReadOnlyList<TandemPumpEvent> untimed,
        IReadOnlyList<TandemPumpEvent> ahead)
    {
        if (activeTypes.Contains(SyncDataType.Boluses))
            Unread.Take(UnreadRecordKind.Insulin, [.. ahead.Where(TandemBolusMapper.Completes)
                .Select(ev => new FeedRecord(TandemBolusMapper.DoseKeyOf(pump, ev), At: null, IsUnread: true))]);

        var records = Unread.Take(UnreadRecordKind.Record, [.. untimed
            .Where(ev => TypeOf(ev) is { } type && activeTypes.Contains(type))
            .Select(ev => new FeedRecord(RecordKeyOf(pump, ev), At: null, IsUnread: true))]);
        if (untimed.Count > 0)
            _logger.LogWarning(
                "[{Source}] {Count} pump events have no readable time; {Records} records of them are left out",
                ConnectorSource, untimed.Count, records);
    }

    private static string RecordKeyOf(TandemPumpKey pump, TandemPumpEvent ev) =>
        UnreadRecord.KeyOf("event", TandemMapHelpers.EventKey(pump, ev));

    /// <summary>The type of the record <paramref name="ev"/> makes by itself, or <c>null</c> when it makes none.</summary>
    private static SyncDataType? TypeOf(TandemPumpEvent ev) => TandemEventClasses.ForEvent(ev) switch
    {
        TandemEventClass.CgmReading => SyncDataType.Glucose,
        TandemEventClass.Basal => SyncDataType.TempBasals,
        TandemEventClass.Cartridge or TandemEventClass.CgmStartJoinStop
            or TandemEventClass.BasalSuspension or TandemEventClass.BasalResume
            or TandemEventClass.Alarm or TandemEventClass.CgmAlert => SyncDataType.DeviceEvents,
        TandemEventClass.UserMode => SyncDataType.StateSpans,
        TandemEventClass.DeviceStatus => SyncDataType.DeviceStatus,
        _ => null,
    };

    /// <summary>
    /// Removes the events of <paramref name="events"/> dated after <see cref="DeviceClockSkew.LatestCredible"/>
    /// by <paramref name="clock"/>: a pump clock that ran ahead logged them, and they have not happened yet.
    /// </summary>
    /// <returns>The events removed.</returns>
    private List<TandemPumpEvent> DropEventsAhead(List<TandemPumpEvent> events, TandemPumpClock clock, DateTime now)
    {
        var latestCredible = DeviceClockSkew.LatestCredible(now);
        List<TandemPumpEvent> ahead = [];
        events.RemoveAll(e =>
        {
            if (clock.ToUtc(e) <= latestCredible)
                return false;
            ahead.Add(e);
            return true;
        });
        if (ahead.Count > 0)
            _logger.LogWarning(
                "[{Source}] {Count} pump events are dated after {LatestCredible:yyyy-MM-dd HH:mm} UTC and are not published: the pump clock ran ahead",
                ConnectorSource, ahead.Count, latestCredible);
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
        var pumper = await FetchPumperAsync(region, pumperId, session, cancellationToken);
        if (ChooseDevice(pumper?.Pumps ?? [], config.PumpSerialNumber) is not { } device)
            return null;

        var pump = await PumpKeyAsync(device, remember: false, cancellationToken);
        var time = await ReadTimeAsync(config, cancellationToken);
        var read = await FetchEventsAsync(
            region, pumperId, device.AssignmentId, Windows(pumpDates), eventIdsFilter: null, config, session,
            cancellationToken, windowRead);
        var (events, untimed, clockChanges, unanswered) = (read.Events, read.Untimed, read.ClockChanges, read.Gaps);
        var clock = TandemPumpClock.Of(time, events, clockChanges);

        List<(DateOnly From, DateOnly To)> shifted =
        [
            .. pumpDates.SelectMany(range => clock.ShiftedPumpDates(range.From, range.To)).Distinct()
                .Where(range => !pumpDates.Any(read => read.From <= range.From && range.To <= read.To)),
        ];
        if (shifted.Count > 0)
        {
            var more = await FetchEventsAsync(
                region, pumperId, device.AssignmentId, Windows(shifted), eventIdsFilter: null, config, session,
                cancellationToken, windowRead);
            events = [.. events.Concat(more.Events).DistinctBy(e => (e.SequenceGroup, e.SeqNum))];
            untimed = [.. untimed.Concat(more.Untimed).DistinctBy(e => (e.SequenceGroup, e.SeqNum))];
            clockChanges = [.. clockChanges.Concat(more.ClockChanges).DistinctBy(e => (e.SequenceGroup, e.SeqNum))];
            unanswered = [.. unanswered, .. more.Gaps];
            clock = TandemPumpClock.Of(time, events, clockChanges);
        }

        var ceiling = TimeBounds.Earlier(Clock.GetUtcNow().UtcDateTime, ParseWallClockUtc(device.MaxDateOfEvents, time));
        var fetchedThrough = pumpDates.Count > 0 && pumpDates.Max(range => range.To).ToDateTime(TimeOnly.MinValue) >= ceiling.Date
            ? (DateTime?)ceiling
            : null;

        var dailyStatuses = DailyStatuses(pump, events, clock, time);
        var gaps = new TandemReadGaps(unanswered, untimed, clock.Changes);

        return new TandemPumpHistory(
            device, clock, [.. pumpDates, .. shifted], events,
            MapEvents(pump, events, untimed, clock, gaps, fetchedThrough, config),
            MapEvents(pump, events, untimed, TandemPumpClock.Of(time, [], []), gaps, fetchedThrough, config),
            dailyStatuses, unanswered);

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
        Action<TandemWindowRead>? windowRead = null, bool filterOnClient = false, DateTime? newestDay = null)
    {
        HashSet<int>? decoded = filterOnClient && eventIdsFilter is not null
            ? [.. eventIdsFilter, .. TandemPumpClock.ClockChangeIds]
            : null;
        var events = new List<TandemPumpEvent>();
        var untimed = new List<TandemPumpEvent>();
        var clockChanges = new List<TandemPumpEvent>();
        var anchors = new List<TandemPumpEvent>();
        var seenEvents = new HashSet<(long, uint)>();
        var seenChanges = new HashSet<(long, uint)>();
        var gapsBefore = new Dictionary<(long, uint), int>();
        var gaps = new List<TandemUnansweredWindow>();
        var asked = windows.ToList();
        var answers = await AskAsync(
            asked, newestDay, config,
            window => FetchWindowAsync(
                region, pumperId, deviceAssignmentId, window.Start, window.End, eventIdsFilter, session, cancellationToken),
            (window, answer) => windowRead?.Invoke(new TandemWindowRead(
                DateOnly.FromDateTime(window.Start), DateOnly.FromDateTime(window.End), answer.Response?.Events.Count ?? 0,
                Answered: answer.Response is not null)),
            cancellationToken);
        foreach (var ((windowStart, windowEnd), answer) in asked.Zip(answers))
        {
            var response = answer.Response;
            if (response is null)
                gaps.Add(new TandemUnansweredWindow(windowStart, windowEnd, answer.Fault, answer.Asked));
            foreach (var logEvent in response?.Events ?? [])
                if ((decoded is null || decoded.Contains(logEvent.EventCode))
                    && seenEvents.Add((logEvent.SequenceGroup, logEvent.SequenceNumber)))
                {
                    var ev = TandemEventDecoder.Decode(logEvent, _logger);
                    if (!ev.HasTime && TandemPumpClock.ClockChangeIds.Contains(ev.Id))
                    {
                        // The clock reads how far a set moved it, which needs no time of the set.
                        if (seenChanges.Add((ev.SequenceGroup, ev.SeqNum)))
                            clockChanges.Add(ev);
                        continue;
                    }

                    if (!ev.HasTime)
                    {
                        untimed.Add(ev);
                        continue;
                    }

                    events.Add(ev);
                    gapsBefore[(logEvent.SequenceGroup, logEvent.SequenceNumber)] = gaps.Count;
                }

            if (decoded is not null && response is not null)
                anchors.AddRange(AnchorsOf(response, decoded).Select(anchor => TandemEventDecoder.Decode(new TandemPumpLogEvent
                {
                    EventCode = anchor.EventCode,
                    SequenceGroup = anchor.SequenceGroup,
                    SequenceNumber = anchor.SequenceNumber,
                    PumpDateTime = anchor.PumpDateTime,
                }, _logger)).Where(anchor => anchor.HasTime));

            foreach (var logEvent in response?.ClockChanges ?? [])
                if (seenChanges.Add((logEvent.SequenceGroup, logEvent.SequenceNumber)))
                    clockChanges.Add(TandemEventDecoder.Decode(logEvent, _logger));
        }

        return new FetchedEvents(events, untimed, clockChanges, anchors, gaps, gapsBefore);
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
    /// <param name="Events">The events of every window answered that name a time.</param>
    /// <param name="Untimed">The rest of them (<see cref="TandemPumpEvent.HasTime"/>), which no record or position is dated by.</param>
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
        List<TandemPumpEvent> Events, List<TandemPumpEvent> Untimed, List<TandemPumpEvent> ClockChanges,
        List<TandemPumpEvent> Anchors, IReadOnlyList<TandemUnansweredWindow> Gaps, IReadOnlyDictionary<(long, uint), int> GapsBefore,
        int Passed = 0)
    {
        /// <summary>The first window not answered that the read does not go on past, or <c>null</c> when there is none.</summary>
        internal TandemUnansweredWindow? Gap => Gaps.Count > Passed ? Gaps[Passed] : null;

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
    /// <c>null</c>, so a sync publishes nothing for it. Of the <paramref name="untimed"/> events only those of a
    /// bolus are mapped: a request holds what the bolus is made of, and the bolus has its time from its completion.
    /// </summary>
    private TandemRecords MapEvents(
        TandemPumpKey pump, IReadOnlyCollection<TandemPumpEvent> events, IReadOnlyCollection<TandemPumpEvent> untimed,
        TandemPumpClock clock, TandemReadGaps gaps, DateTime? fetchedThrough, TandemConnectorConfiguration config)
    {
        var groups = events.Concat(untimed.Where(IsBolus))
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
                ? new TandemBasalMapper(_logger, clock, pump).Map(basalEvents, fetchedThrough, config.IgnoreZeroUnitBasal, gaps)
                : null,
            new TandemDeviceEventMapper(_logger, clock, pump).Map(Concat(groups, TandemEventClass.Cartridge,
                TandemEventClass.CgmStartJoinStop, TandemEventClass.BasalSuspension, TandemEventClass.BasalResume)),
            new TandemSystemEventMapper(_logger, clock, pump).Map(Concat(groups, TandemEventClass.Alarm, TandemEventClass.CgmAlert)),
            groups.TryGetValue(TandemEventClass.UserMode, out var userModeEvents)
                ? new TandemUserModeMapper(_logger, clock, pump).Map(userModeEvents, gaps)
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
    /// (<see cref="TandemPosition.NotBefore"/>), or, when the window reached the end of the run, on
    /// <see cref="_newestDayAnswered"/> or at <paramref name="end"/>, since what the pump logs after the run is still to be
    /// read. A run that is not open-ended never moves a position held before an unanswered window, which is left to the
    /// open-ended read. With no position it stores the hold of one that met a fault, or the records it stored after that
    /// window would start the next sync past it. A run that no position leads back to holds it at
    /// <paramref name="holdFrom"/> until it published, and at a window it left unanswered.
    /// </summary>
    /// <returns>
    /// <paramref name="fetched"/> past the window it gave up, if it did, and the time up to which the run published the
    /// whole log from its start on, less the windows given up, or <c>null</c> when it left something out.
    /// </returns>
    private async Task<(FetchedEvents Read, DateTime? Through)> RememberReadAsync(
        TandemBffPump device, TandemPosition? position, FetchedEvents fetched, IEnumerable<TandemPumpEvent> events,
        TandemPumpClock clock, IReadOnlyList<TandemRunningExercise>? running, bool openEnded, DateTime? holdFrom, bool published,
        DateTime fetchFrom, DateTime end, DateTime now, TandemTimeResolver time, CancellationToken cancellationToken)
    {
        var read = fetched;
        var failed = openEnded ? null : position?.Unanswered;
        DateTime? notBefore = null;
        if (openEnded && fetched.Gap is { } gap)
        {
            failed = Counted(position?.Unanswered, gap);
            if (Tells(gap) && failed!.GivesUpAt(now) && published)
            {
                _logger.LogWarning(
                    "[{Source}] Gave up reading the pump-logs window {From:yyyy-MM-dd} to {Through:yyyy-MM-dd} of device {Device} after {Syncs} failed syncs in a row; the next sync starts after it",
                    ConnectorSource, gap.From, gap.Through, device.AssignmentId, failed.Count);
                notBefore = TimeBounds.Earlier(gap.Through.AddDays(1), _newestDayAnswered ?? end);
                read = fetched.PastGap();
                failed = read.Gap is { } following ? Counted(null, following) : null;
            }
        }

        var reached = TandemPosition.Of(events.Where(read.InOrder), clock, running);
        var next = position;
        if (holdFrom is { } heldFrom && !published)
            next = TandemPosition.HeldFrom(position, heldFrom);
        else if (holdFrom is { } from && read.Gap is { } before && before.From < position?.At)
            next = TandemPosition.HeldFrom(position, TimeBounds.Later(before.From, from.Date));
        else if (read.Gap is { } hold && position is null && (openEnded || hold.Fault is not null))
            // The held day of a bolus lies before the run's own first day. Held there, the next run would ask for both in
            // one window, and a day that is never answered would take the days after it along.
            next = TandemPosition.HeldAt(published ? reached : null, TimeBounds.Later(hold.From, fetchFrom.Date), running);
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
                NotBefore = notBefore ?? (openEnded && complete && ReadFrom(next.At, time) >= position?.NotBefore ? null : position?.NotBefore),
            };
        // A run that holds its start has stored that hold, so it stores what takes its place, also when that is no position.
        if (holdFrom is not null || (next is not null && !next.Equals(position)))
            await StorePositionAsync(device, next, cancellationToken);

        return (read, complete ? next?.At : null);

        // A fault can be an outage, which says nothing about the window it met. It tells of the window only when the
        // window was asked for and the log answered another.
        bool Tells(TandemUnansweredWindow window) => window.Fault is null || (window.Asked && _pumpLogAnswered);

        TandemFailedSyncs? Counted(TandemFailedSyncs? earlier, TandemUnansweredWindow window) =>
            Tells(window) ? TandemFailedSyncs.After(earlier, WindowId(window.From), now) : earlier;
    }

    /// <summary>
    /// Where the sync after one that read a pump to <paramref name="newest"/> starts. The log is asked for by pump dates,
    /// and a pump behind UTC logs its evening under the day before the UTC date.
    /// </summary>
    private static DateTime ReadFrom(DateTime newest, TandemTimeResolver time) =>
        OnPumpDate(newest - CatchUpOverlap, time);

    private static DateTime OnPumpDate(DateTime from, TandemTimeResolver time) =>
        TimeBounds.Earlier(from, PumpDate(from, time).AddDays(1).AddTicks(-1));

    /// <summary>
    /// <paramref name="start"/>, or where the <see cref="RunningBasal"/> started, so the run reads it together with the one
    /// that ends it.
    /// </summary>
    private static DateTime FromRunningBasal(
        DateTime start, SyncRequest request, UnendedBasal? unended, TandemPosition? position, DateTime? first,
        TandemTimeResolver time) =>
        RunningBasal(start, request, unended) is { } basal
            ? TimeBounds.Earlier(start, TimeBounds.Later(TimeBounds.Later(OnPumpDate(basal, time), position?.NotBefore), first))
            : start;

    /// <summary>
    /// The start of the newest stored basal, or of an earlier one that a run could not give its end. One that ran for more
    /// than <see cref="TempBasal.MaxDuration"/> by <paramref name="start"/> is left, or a pump that logs no basal would
    /// have each run read more days.
    /// </summary>
    private static DateTime? RunningBasal(DateTime start, SyncRequest request, UnendedBasal? unended) =>
        new[] { request.Resume.Point(SyncDataType.TempBasals), unended?.From }
            .Where(basal => start - basal <= TempBasal.MaxDuration)
            .Min();

    /// <summary>
    /// A stored basal that still has the end of an earlier read, although a run went on to store the next one: a window of
    /// the read was not answered, or the store did not take its end.
    /// </summary>
    private sealed record UnendedBasal(DateTime From);

    private static string UnendedBasalKey(TandemBffPump device) => $"unended-basal:{device.AssignmentId}";

    private Task<UnendedBasal?> UnendedBasalAsync(TandemBffPump device, CancellationToken cancellationToken) =>
        ReadStateBestEffortAsync(
            "read which basal has no end yet",
            null,
            () => VendorStateAsync<UnendedBasal>(UnendedBasalKey(device), cancellationToken),
            cancellationToken);

    private async Task RememberUnendedBasalAsync(
        TandemBffPump device, UnendedBasal? stored, DateTime? from, CancellationToken cancellationToken)
    {
        var next = from is { } at ? new UnendedBasal(at) : null;
        if (next != stored)
            await WriteStateBestEffortAsync(
                "record which basal has no end yet",
                () => SetVendorStateAsync(UnendedBasalKey(device), next, cancellationToken),
                cancellationToken);
    }

    private Task StorePositionAsync(TandemBffPump device, TandemPosition? position, CancellationToken cancellationToken) =>
        WriteStateBestEffortAsync(
            "record the pump position",
            () => SetVendorStateAsync(TandemPosition.StateKey(device.AssignmentId), position, cancellationToken),
            cancellationToken);

    private static string WindowId(DateTime from) =>
        from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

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
    /// event and a re-correction ends now.
    /// </para>
    /// <para>
    /// The basal spans are published one batch per clock stretch and per run of the log between two gaps
    /// (<see cref="TandemBasalSpans.Runs"/>), because the store reconciles a batch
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
            // One with no time is counted by every run that reads it, since no run can tell whose window it is in.
            List<FeedRecord> doses =
                [.. decomposed.Doses.Where(dose => dose.At is not { } at || window is not { } bounds || bounds.Holds(at))];
            if (activeTypes.Contains(SyncDataType.Boluses)
                && Unread.Take(
                    UnreadRecordKind.Insulin, await WithoutStoredEndsAsync(doses, decomposed.EndsAlone, cancellationToken)) is > 0 and var leftOut)
                _logger.LogWarning(
                    "[{Source}] Left out {Count} doses with no delivered amount, no readable time or no bolus in the pump log",
                    ConnectorSource, leftOut);

            List<Bolus> named = Recorrecting ? [.. decomposed.Boluses, .. decomposed.WithoutAmount] : [];
            if (await RedateAsync(result, activeTypes, SyncDataType.Boluses, named,
                    (treatments, moved) => treatments.RedateBolusesAsync(moved, ConnectorSource, cancellationToken)))
                named.ForEach(bolus => Unread.AddRedated(bolus.LegacyId!));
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
            // What ends these is not read, so a stored row keeps the length an earlier read gave it.
            var keepLengthOf = spans.EndUnknown.ToHashSet();
            if (spans.Newest is { } newest)
                keepLengthOf.Add(newest);
            await RedateAsync(result, activeTypes, SyncDataType.TempBasals,
                Recorrecting
                    ? spans.Spans
                    : published.Where(TandemClockReads.Of(
                        zone.Basals?.Spans, span => span.LegacyId, span => (span.StartTimestamp, span.EndTimestamp))),
                (treatments, moved) => treatments.RedateTempBasalsAsync(moved, ConnectorSource, cancellationToken, keepLengthOf));

            List<List<TempBasal>> batches = published.Count == 0
                ? [published]
                : [.. published.GroupBy(span => (stretchOf(span), spans.Runs[span.LegacyId!])).Select(batch => batch.ToList())];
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
    /// Gives each stored span of <paramref name="read"/> the length this read holds for it, unless a person set its own:
    /// a sync that read it as the pump's newest ended it at the point it had read to. It covers every span read, those the
    /// run publishes nothing of included, since once a run stored the next basal the newest one leads no run back to them
    /// (<see cref="FromRunningBasal"/>).
    /// </summary>
    /// <returns>Whether the store took them.</returns>
    private async Task<bool> EndStoredBasalsAsync(TandemBasalSpans? read, SyncResult result, CancellationToken cancellationToken)
    {
        if (read is not { } basals)
            return true;

        var ended = basals.Spans
            .Where(span => span.LegacyId is { } id && id != basals.Newest && !basals.EndUnknown.Contains(id) && !basals.OverDateSet.Contains(id))
            .Select(LengthOf)
            .ToList();
        if (ended.Count == 0 || Publisher is not { IsAvailable: true } publisher
            || await CorrectTempBasalsAsync(publisher, ended, await TreatmentPublishOriginAsync(), cancellationToken))
            return true;

        RecordPublishOutcome(result, SyncDataType.TempBasals, 0, success: false);
        return false;
    }

    /// <summary>
    /// The length of <paramref name="span"/> and no rate: the pump logs the rate once, so a stored row with another one
    /// was given it by someone else.
    /// </summary>
    private static TempBasal LengthOf(TempBasal span) =>
        new() { LegacyId = span.LegacyId, StartTimestamp = span.StartTimestamp, EndTimestamp = span.EndTimestamp };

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
    /// <returns>Whether there were rows to move and the store took the moves.</returns>
    private async Task<bool> RedateAsync<T>(
        SyncResult result, HashSet<SyncDataType> activeTypes, SyncDataType type, IEnumerable<T> moved,
        Func<ITreatmentPublisher, List<T>, Task<bool>> redate)
    {
        if (Recorrecting)
            MarkRedated<T>();
        var records = moved.ToList();
        if (records.Count == 0 || !activeTypes.Contains(type) || Publisher is not { IsAvailable: true } publisher)
            return false;
        if (await redate(publisher.Treatments, records))
            return true;

        RecordPublishOutcome(result, type, 0, success: false);
        return false;
    }

    /// <summary>How many windows in a row may meet a fault of the source before a round of a read asks for no more.</summary>
    private const int FaultsThatStopARound = 2;

    /// <summary>
    /// The longest one window may take in a scheduled run, which is stopped after
    /// <see cref="ConnectorRunLimits.PerTenantSyncTimeout"/> and then stores nothing. Two that hang and a hanging
    /// newest day end before that, and so do two that hang one after the other when the second started within the
    /// <see cref="BaseConnectorService{TConfig}.BackfillBudget"/>.
    /// </summary>
    private static readonly TimeSpan ScheduledWindowLimit = TimeSpan.FromSeconds(55);

    /// <summary>Whether the pump log answered any window of this run, which tells a bad window from a source that is out.</summary>
    private bool _pumpLogAnswered;

    /// <summary>Whether a window of this run met a fault of the source.</summary>
    private bool _pumpLogFaulted;

    /// <summary>Whether a request of this read reached the source and was not held off by a rate limit.</summary>
    private bool _windowTold;

    /// <summary>
    /// The newest day of an open-ended run, when no window of its first round was answered and the pump log answered for
    /// that day alone. Then the source is not out, and the windows are bad.
    /// </summary>
    private DateTime? _newestDayAnswered;

    /// <summary>What asking for one window gave.</summary>
    /// <param name="Response">The answer, or <c>null</c>.</param>
    /// <param name="Fault">The <see cref="TandemUnansweredWindow.Fault"/>.</param>
    /// <param name="Asked">Whether a request reached the source.</param>
    /// <param name="Limited">The refusal of a source that limits the rate.</param>
    private sealed record WindowAnswer(
        TandemPumpLogsResponse? Response, ConnectorSyncReason? Fault, bool Asked, Exception? Limited = null)
    {
        internal bool Settled => Fault is null && Limited is null;
    }

    /// <summary>
    /// Asks for each of <paramref name="windows"/> once, and then in further rounds for those that met a fault, up to
    /// the connector's retry attempts.
    /// </summary>
    /// <remarks>
    /// A window is not tried again before the others had their turn, also not in a later round: its retries would use up the time of a scheduled run,
    /// and open the circuit of the client all tenants share, which then refuses the good windows too. Once
    /// <see cref="FaultsThatStopARound"/> windows in a row met a fault the source looks out, and the round ends. After a
    /// fault nothing more is asked for once a scheduled run has spent its
    /// <see cref="BaseConnectorService{TConfig}.BackfillBudget"/>. A source that limits the rate says nothing about a
    /// window, so when it still does in the last round the run ends, and no window is counted.
    /// <para>
    /// An ordinary run asks for one window, and a first one can meet two bad windows in a row, so a run with a
    /// <paramref name="newestDay"/> asks for that day alone when nothing answered its first round. Without it a bad window
    /// and an outage look the same, and the bad one would hold back everything after it for good. It is asked before the
    /// delay between rounds, which can spend the time of a scheduled run.
    /// </para>
    /// </remarks>
    private async Task<IReadOnlyList<WindowAnswer>> AskAsync(
        IReadOnlyList<(DateTime Start, DateTime End)> windows, DateTime? newestDay, TandemConnectorConfiguration config,
        Func<(DateTime Start, DateTime End), Task<WindowAnswer>> ask, Action<(DateTime Start, DateTime End), WindowAnswer> told,
        CancellationToken cancellationToken)
    {
        var answers = new WindowAnswer?[windows.Count];
        for (var round = 0; ; round++)
        {
            var faults = 0;
            Exception? limited = null;
            foreach (var i in Enumerable.Range(0, windows.Count).OrderBy(i => answers[i] is not null).ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (answers[i] is { Settled: true })
                {
                    faults = 0;
                    continue;
                }

                if (faults >= FaultsThatStopARound || (_pumpLogFaulted && BackfillBudgetSpent))
                    break;

                var answer = await ask(windows[i]);
                answers[i] = answer with { Asked = answer.Asked || answers[i] is { Asked: true } };
                faults = answer.Fault is null ? 0 : faults + 1;
                _pumpLogFaulted |= answer.Fault is not null;
                if (answer.Settled)
                    told(windows[i], answer);
                limited = answer.Limited;
                if (limited is not null)
                    break;
            }

            if (Array.TrueForAll(answers, answer => answer is { Settled: true }))
                break;
            if (round == 0 && limited is null && !_pumpLogAnswered && newestDay is { } day && windows[0].Start < day
                && (await ask((day, day))).Response is not null)
                _newestDayAnswered = day;
            if (round + 1 >= config.MaxRetryAttempts || BackfillBudgetSpent)
                break;

            await RetryDelayStrategy.ApplyRetryDelayAsync(round, cancellationToken);
        }

        if (Array.Find(answers, answer => answer is { Limited: not null }) is { Limited: { } refusal })
            ExceptionDispatchInfo.Throw(refusal);

        var last = answers.LastOrDefault(answer => answer?.Fault is not null)?.Fault;
        for (var i = 0; i < answers.Length; i++)
        {
            if (answers[i] is { Settled: true })
                continue;
            answers[i] = new WindowAnswer(
                null, answers[i]?.Fault ?? last ?? ConnectorSyncReason.SourceUnavailable, answers[i] is { Asked: true });
            told(windows[i], answers[i]!);
        }

        return answers!;
    }

    private async Task<WindowAnswer> FetchWindowAsync(
        TandemConstants.RegionUrls region, string pumperId, string deviceAssignmentId,
        DateTime windowStart, DateTime windowEnd, int[]? eventIdsFilter,
        TokenSession session, CancellationToken cancellationToken)
    {
        using var limit = BackfillBudgetArmed ? new CancellationTokenSource(ScheduledWindowLimit, Clock) : new CancellationTokenSource();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        var asked = true;
        var limited = false;
        try
        {
            NoteRequestFailure(null);
            var response = await ExecuteWithRetryAsync(
                async () =>
                {
                    try
                    {
                        return await _apiClient.GetPumpLogsAsync(
                            region, session.Token, pumperId, deviceAssignmentId, windowStart, windowEnd, eventIdsFilter, request.Token);
                    }
                    catch (BrokenCircuitException)
                    {
                        asked = false;
                        throw;
                    }
                },
                session.ReauthenticateAsync,
                maxRetries: 1,
                operationName: "FetchPumpEvents",
                cancellationToken: cancellationToken);
            _pumpLogAnswered |= response is not null;
            return new WindowAnswer(response, response is null && IsFault(RequestFailure.Reason) ? RequestFailure.Reason : null, asked);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            limited = ConnectorFaults.ReasonOf(ex) is ConnectorSyncReason.RateLimited;
            return limited
                ? new WindowAnswer(null, null, asked, ex)
                : new WindowAnswer(null, ConnectorFaults.ReasonOf(ex) ?? ConnectorSyncReason.SourceUnreachable, asked);
        }
        finally
        {
            _windowTold |= asked && !limited;
        }

        static bool IsFault(ConnectorSyncReason reason) =>
            reason is ConnectorSyncReason.SourceUnavailable or ConnectorSyncReason.SourceUnreachable;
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
