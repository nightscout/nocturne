using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Services.Devices;

/// <inheritdoc />
/// <remarks>
/// <para>
/// Readings and events are read with every deduplicated copy: the attributed copy of a reading, or a
/// recorded event linked to an inferred one, may be hidden behind another source's primary, and
/// missing either would invent a gap or keep an inferred start a recorded one has superseded.
/// </para>
/// <para>
/// Each inferred start is keyed on its device and the first reading after its gap, so a rerun finds
/// the start it wrote. Withdrawal deletes only the inferred copy, so a recorded event deduplication
/// linked to it is the one that remains, and the recorded events around a withdrawn start are put
/// to the trackers again: see <see cref="WithdrawAsync"/>.
/// </para>
/// <para>
/// A session event the user deleted, from any source, dismisses the gap it stood for, so a later
/// pass must not infer it back: see <see cref="IsDismissed"/>.
/// </para>
/// <para>
/// A CGM with a session event a pass did not write, in the last
/// <see cref="SensorSessionInference.DeferralWindow"/>, gets no new start (<see cref="IsDeferred"/>); the
/// starts already written are still withdrawn when their gap is accounted for.
/// While the tenant has sensor change detection off (<see cref="DetectionEnabledAsync"/>) no pass
/// infers, and the starts already stored are hidden by
/// <see cref="Nocturne.Infrastructure.Data.NocturneDbContext.InferredSensorSessionFilterKey"/>, not withdrawn.
/// Each live pass first repairs the mark and the trackers (<see cref="RepairDetectionSettingAsync"/>).
/// </para>
/// </remarks>
public sealed class SensorSessionInferenceService(
    IPatientDeviceRepository patientDevices,
    ISensorGlucoseRepository sensorGlucose,
    IDeviceEventRepository deviceEvents,
    IDeviceEventReactor reactor,
    IDuplicateGroupReader duplicates,
    ISensorStateReportRepository sensorStates,
    IUISettingsService uiSettings,
    TimeProvider timeProvider,
    ILogger<SensorSessionInferenceService> logger) : ISensorSessionInferenceService
{
    /// <summary>
    /// The recent past the background pass reconciles live. Wide enough that readings a connector
    /// catches up on after an outage still reach a pass, and that a start whose gap later fills in is
    /// still withdrawn.
    /// </summary>
    public static readonly TimeSpan LiveWindow = TimeSpan.FromHours(48);

    /// <summary>
    /// How far back <see cref="InferHistoryAsync"/> looks: far enough to give sensor age a history.
    /// Only readings attributed to the device count, so where registration back-stamps fewer
    /// (<see cref="DeviceReattributionService"/> caps it by record count), the history is shorter.
    /// </summary>
    public static readonly TimeSpan HistoryDepth = TimeSpan.FromDays(180);

    /// <summary>The span of history reconciled at a time, so a long one is never read in one go.</summary>
    private static readonly TimeSpan HistoryWindow = TimeSpan.FromDays(30);

    private static readonly IReadOnlyCollection<DeviceEventType> SessionEventTypes = SensorSessionInference.SessionEventTypes;

    /// <summary>
    /// The longest gap the detector accepts for any catalogued CGM it covers (an implanted sensor is not covered), so a start in the window sees
    /// both ends of its gap whatever the device.
    /// </summary>
    private static readonly TimeSpan Reach =
        TimeSpan.FromMinutes(DeviceCatalog.GetAll().Where(e => e.Cgm is { IsImplanted: false }).Max(e => e.Cgm!.WarmupMinutes))
        + SensorSessionInference.MaxChangeTime;

    /// <inheritdoc />
    public async Task InferAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        var (enabled, onStepOwed) = await RepairDetectionSettingAsync(ct);
        if (!enabled)
            return;

        var cgms = (await patientDevices.GetByDateRangeAsync(from, to, ct))
            .Select(d => (Device: d, Cgm: CgmOf(d)))
            .Where(d => d.Cgm is not null)
            .Select(d => (d.Device, d.Cgm!))
            .ToList();

        await ReconcileAsync(cgms, from, to, WriteOrigin.Live, ct);

        if (onStepOwed)
            await StepAsync(true, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// History older than <see cref="LiveWindow"/> is written as a backfill, so a sensor change from
    /// months ago neither moves a tracker nor reaches clients as news; the live window is reconciled
    /// as the background pass reconciles it.
    /// </remarks>
    public async Task InferHistoryAsync(PatientDevice device, CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var liveFrom = now - LiveWindow;
        var (from, to) = RegisteredRange(device, now - HistoryDepth, now);

        // An edit can narrow the device's dates or make it no CGM at all, leaving starts inferred
        // where it no longer explains the readings.
        var cgm = CgmOf(device);
        await WithdrawOutsideAsync(device, cgm, cgm is null ? null : (from, to), now, ct);
        if (cgm is null || !await DetectionEnabledAsync(ct))
            return;

        var historyTo = TimeBounds.Earlier(to, liveFrom);
        for (var windowFrom = from; windowFrom < historyTo; windowFrom += HistoryWindow)
            await ReconcileAsync([(device, cgm)], windowFrom, TimeBounds.Earlier(windowFrom + HistoryWindow, historyTo), WriteOrigin.Backfill, ct);

        if (to > liveFrom)
            await ReconcileAsync([(device, cgm)], TimeBounds.Later(from, liveFrom), to, WriteOrigin.Live, ct);
    }

    /// <inheritdoc />
    public Task ForgetDeviceAsync(PatientDevice device, CancellationToken ct = default)
        => WithdrawOutsideAsync(device, CgmOf(device), kept: null, timeProvider.GetUtcNow().UtcDateTime, ct);

    /// <summary>
    /// [<paramref name="from"/>, <paramref name="to"/>) narrowed to <paramref name="device"/>'s
    /// registered dates. They are local, so a day either side covers any offset, as attribution allows;
    /// a range they do not overlap comes back empty.
    /// </summary>
    private static (DateTime From, DateTime To) RegisteredRange(PatientDevice device, DateTime from, DateTime to)
    {
        if (device.StartDate is { } start)
            from = TimeBounds.Later(from, start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(-1));
        if (device.EndDate is { } end)
            to = TimeBounds.Earlier(to, end.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc).AddDays(1));
        return (from, to);
    }

    /// <summary>
    /// Withdraws <paramref name="device"/>'s inferred starts of the last <see cref="HistoryDepth"/>
    /// that fall outside <paramref name="kept"/>, or all of them, however old, when nothing is kept.
    /// </summary>
    private async Task WithdrawOutsideAsync(
        PatientDevice device, CgmProperties? cgm, (DateTime From, DateTime To)? kept, DateTime now, CancellationToken ct)
    {
        var from = kept is null ? DateTime.UnixEpoch : now - HistoryDepth - Reach;
        var events = await WithInferredAsync(
            await deviceEvents.GetAllCopiesAsync(from, now, SessionEventTypes, ct), from, now, ct);
        var outside = events
            .Where(e => e.DataSource == DataSources.SensorSessionInference && e.PatientDeviceId == device.Id
                && (kept is not { } range || AnchorOf(e, cgm) < range.From || AnchorOf(e, cgm) >= range.To))
            .ToList();

        await WithdrawAsync(device, outside, events, ct);
    }

    /// <summary>
    /// Withdraws <paramref name="starts"/>, and re-offers the recorded changes around those a tracker
    /// was following (<see cref="ReplayRecordedAsync"/>). One no run followed, a backfill from history
    /// or a start replaced since, undid nothing, and a replay for it would move a tracker on old data.
    /// Withdrawal is always live: a start written by an earlier live pass may still be followed.
    /// </summary>
    private async Task WithdrawAsync(
        PatientDevice device, IReadOnlyList<DeviceEvent> starts, IReadOnlyList<DeviceEvent> events, CancellationToken ct)
    {
        if (starts.Count == 0)
            return;

        var followed = await reactor.GetFollowedAsync(starts.Select(e => e.Id).ToList(), ct);
        var undone = new List<DeviceEvent>();
        try
        {
            foreach (var start in starts)
            {
                ct.ThrowIfCancellationRequested();
                // Not cut off between the delete and what the trackers undo for it.
                await deviceEvents.WithdrawBySyncIdentifierAsync(
                    DataSources.SensorSessionInference, start.SyncIdentifier!, WriteOrigin.Live, CancellationToken.None);
                if (followed.Contains(start.Id))
                    undone.Add(start);
            }
        }
        finally
        {
            // A later run finds neither the withdrawn starts nor the runs they began, so it could not make up for this.
            if (undone.Count > 0)
                await ReplayRecordedAsync(device, events, undone, CancellationToken.None);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Turning detection off undoes the tracker runs the now hidden starts began and re-offers the
    /// recorded changes around them, as a withdrawal does (<see cref="ReplayRecordedAsync"/>), though the
    /// rows stay stored. Turning it on offers each device's newest start to the trackers again, unless
    /// a run already follows it or another record outranks it in its duplicate group
    /// (<see cref="IDeviceEventReactor.OnReplayedAsync"/> leaves alone a run the user ended).
    /// </para>
    /// <para>
    /// The write that turns detection on leaves this step owed
    /// (<see cref="IUISettingsService.GetPendingSensorDetectionStepAsync"/>) until an on step settles it,
    /// so a step lost after that commit is run by the next live pass, once the pass has reconciled
    /// (<see cref="InferAsync"/>, <see cref="CleanUpAsync"/>): a step that keeps failing stays owed and holds up no
    /// detection. An on step reads the owed step before it acts and settles only that one once it
    /// completes, so a newer write's step stays owed. An off step that undid a run, whether it then
    /// completes or fails, may have undone the offer of an on step that ran meanwhile, so it leaves a
    /// new step owed when detection reads on.
    /// </para>
    /// </remarks>
    public async Task ApplyDetectionSettingAsync(CancellationToken ct = default)
        => await StepAsync(await DetectionEnabledAsync(ct), ct);

    /// <summary>
    /// Brings the hidden mark of the inferred starts in line with the setting, and with detection off
    /// the trackers in line with the mark (<see cref="StepAsync"/>). A pass racing the settings write can
    /// store a start unmarked after the write marked the rest, and the step the write runs after its
    /// commit can be lost; the next live pass or the cleanup repairs both
    /// (<see cref="ApplyDetectionSettingAsync"/>). With detection off the tracker step runs every time:
    /// it acts only on a hidden start a run follows, so it costs a read of the inferred starts and of
    /// the runs that follow them. With it on, the caller runs the on step only when the mark changed or
    /// a step is owed, so with nothing owed nothing is offered.
    /// </summary>
    /// <returns>Whether detection is on, and whether the on step is to run.</returns>
    private async Task<(bool Enabled, bool OnStepOwed)> RepairDetectionSettingAsync(CancellationToken ct)
    {
        var enabled = await DetectionEnabledAsync(ct);
        var marked = await deviceEvents.SetInferredSessionStartsHiddenAsync(!enabled, ct) > 0;
        if (!enabled)
        {
            await StepAsync(false, ct);
            return (false, false);
        }

        return (true, marked || await uiSettings.GetPendingSensorDetectionStepAsync(ct) is not null);
    }

    /// <summary>
    /// <see cref="ApplyAsync"/>, settling the owed step as <see cref="ApplyDetectionSettingAsync"/> states.
    /// </summary>
    private async Task StepAsync(bool enabled, CancellationToken ct)
    {
        if (!enabled)
        {
            await ApplyAsync(enabled, ct);
            return;
        }

        var owed = await uiSettings.GetPendingSensorDetectionStepAsync(ct);
        await ApplyAsync(enabled, ct);
        if (owed is { } step)
            await uiSettings.ClearPendingSensorDetectionStepAsync(step, ct);
    }

    /// <summary>
    /// Offers or undoes the runs of the inferred starts; an off step that undid a run leaves a step
    /// owed as <see cref="ApplyDetectionSettingAsync"/> states.
    /// </summary>
    private async Task ApplyAsync(bool enabled, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var from = now - HistoryDepth - Reach;
        var inferred = await deviceEvents.GetInferredSessionStartsAsync(from, now, ct);
        if (inferred.Count == 0)
            return;

        var followed = await reactor.GetFollowedAsync([.. inferred.Select(e => e.Id)], ct);
        if (!enabled && followed.Count == 0)
            return;

        var undid = false;
        try
        {
            var events = Union(await deviceEvents.GetAllCopiesAsync(from, now, SessionEventTypes, ct), inferred);
            foreach (var device in await patientDevices.GetAllAsync(ct))
            {
                var starts = inferred.Where(e => e.PatientDeviceId == device.Id).ToList();
                if (starts.Count == 0)
                    continue;

                if (enabled)
                    await OfferNewestAsync(device, starts, followed, ct);
                else if (starts.Any(e => followed.Contains(e.Id)))
                {
                    undid = true;
                    await UndoAsync(device, starts, events, ct);
                }
            }
        }
        finally
        {
            if (undid)
                await uiSettings.PendSensorDetectionStepIfOnAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Undoes every run <paramref name="hidden"/> began, not only the one still going: undoing that run
    /// reopens the run it replaced, which may be another hidden start's, and the tracker undoes a chain
    /// of them newest first only when it is given the whole chain.
    /// </summary>
    private async Task UndoAsync(
        PatientDevice device, IReadOnlyList<DeviceEvent> hidden, IReadOnlyList<DeviceEvent> events, CancellationToken ct)
    {
        await reactor.OnDeletedAsync(hidden, ct);
        await ReplayRecordedAsync(device, events, hidden, ct);
    }

    private async Task OfferNewestAsync(
        PatientDevice device, IReadOnlyList<DeviceEvent> shown, IReadOnlySet<Guid> followed, CancellationToken ct)
    {
        var newest = shown.MaxBy(e => e.Timestamp)!;
        if (followed.Contains(newest.Id)
            || !(await duplicates.GetSurvivorsAsync(RecordType.DeviceEvent, [newest.Id], ct)).ContainsKey(newest.Id))
            return;

        await OfferAsync(device, [newest], ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A start counts as the person's own, and is kept, when its timestamp is not its anchor
    /// (<see cref="AnchorOf"/>). The rest are weighed against the readings again with no recorded
    /// event, so only the rule of <see cref="SensorSessionInference.Detect"/> decides them.
    /// </remarks>
    public async Task<SensorSessionCleanup> CleanUpAsync(CancellationToken ct = default)
    {
        var (_, onStepOwed) = await RepairDetectionSettingAsync(ct);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var from = DateTime.UnixEpoch;
        var to = now.AddDays(1);
        var events = await WithInferredAsync(await deviceEvents.GetAllCopiesAsync(from, to, SessionEventTypes, ct), from, to, ct);

        var nearRecorded = 0;
        var onlyGap = 0;
        foreach (var device in await patientDevices.GetAllAsync(ct))
        {
            if (CgmOf(device) is not { } cgm)
                continue;

            var starts = events
                .Where(e => e.DataSource == DataSources.SensorSessionInference && e.PatientDeviceId == device.Id
                    && e.Timestamp == AnchorOf(e, cgm))
                .ToList();
            var recorded = events.Where(e => SensorSessionInference.IsDeferredTo(e) && CouldBeFor(device, e)).ToList();

            var near = starts
                .Where(s => recorded.Any(r => (r.Timestamp - s.Timestamp).Duration() <= SensorSessionInference.UploaderRecordSlack))
                .ToList();
            var gapOnly = await GapOnlyAsync(device, cgm, starts.Except(near).ToList(), now, ct);

            nearRecorded += near.Count;
            onlyGap += gapOnly.Count;
            await WithdrawAsync(device, [.. near, .. gapOnly], events, ct);
        }

        if (onStepOwed)
            await StepAsync(true, ct);

        return new SensorSessionCleanup(nearRecorded, onlyGap);
    }

    private async Task<IReadOnlyList<DeviceEvent>> GapOnlyAsync(
        PatientDevice device, CgmProperties cgm, IReadOnlyList<DeviceEvent> starts, DateTime now, CancellationToken ct)
    {
        if (starts.Count == 0)
            return [];

        var from = starts.Min(e => e.Timestamp) - Reach;
        var to = starts.Max(e => e.Timestamp) + TimeSpan.FromMinutes(cgm.WarmupMinutes) + Reach;
        var readings = await sensorGlucose.GetAttributedReadingTimesAsync(device.Id, from, to, ct);
        var warmingUp = await sensorStates.GetWarmingUpReportsAsync(from, to, ct);
        var detected = Detect(readings, cgm, [], warmingUp, now)
            .Select(s => SyncIdentifierFor(device.Id, s))
            .ToHashSet();

        return [.. starts.Where(s => !detected.Contains(s.SyncIdentifier ?? string.Empty))];
    }

    /// <summary>
    /// <paramref name="events"/> with the inferred starts of [<paramref name="from"/>, <paramref name="to"/>)
    /// that detection turned off hides from them, so a withdrawal still finds them.
    /// </summary>
    private async Task<IReadOnlyList<DeviceEvent>> WithInferredAsync(
        IReadOnlyList<DeviceEvent> events, DateTime from, DateTime to, CancellationToken ct)
        => Union(events, await deviceEvents.GetInferredSessionStartsAsync(from, to, ct));

    private static IReadOnlyList<DeviceEvent> Union(IReadOnlyList<DeviceEvent> events, IReadOnlyList<DeviceEvent> inferred)
    {
        var known = events.Select(e => e.Id).ToHashSet();
        return [.. events, .. inferred.Where(e => !known.Contains(e.Id))];
    }

    /// <remarks>
    /// A settings read that fails throws, so a pass that cannot tell detection is off does not write starts
    /// the tenant meant to turn away.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The service does not know the data quality section.</exception>
    private async Task<bool> DetectionEnabledAsync(CancellationToken ct)
        => (await uiSettings.GetSectionAsync<DataQualitySettings>(UISettingsSections.DataQuality, ct)
                ?? throw new InvalidOperationException("The settings service does not know the data quality section."))
            .SensorChangeDetection.Enabled;

    private static IReadOnlyList<InferredSensorStart> Detect(
        IReadOnlyList<SensorGlucose> readings, CgmProperties cgm, IEnumerable<DateTime> recorded,
        IReadOnlyList<WarmingUpReport> warmingUp, DateTime now)
    {
        var byValue = readings.ToLookup(r => GlucoseStatistics.IsReading(r.Mgdl), r => r.Timestamp);
        return SensorSessionInference.Detect(byValue[true], cgm, recorded, ReportsOf(readings, warmingUp), now, byValue[false]);
    }

    /// <summary>
    /// The times of the <paramref name="reports"/> that could be of the sensor behind
    /// <paramref name="readings"/>. The reports table has no patient device, so the source is the key: a
    /// report counts when it names the source of one of the readings, or none. Another source's report
    /// is another device's warm-up, however close; two CGMs uploading through one source cannot be told
    /// apart.
    /// </summary>
    private static IReadOnlyList<DateTime> ReportsOf(IReadOnlyList<SensorGlucose> readings, IReadOnlyList<WarmingUpReport> reports)
    {
        var sources = readings.Select(r => r.DataSource).Where(s => s is not null).ToHashSet();
        return [.. reports.Where(r => r.DataSource is null || sources.Contains(r.DataSource)).Select(r => r.Timestamp)];
    }

    /// <summary>
    /// When an inferred start's gap was read: one warm-up before the first reading after it, which
    /// its sync key records. A user who corrected the start's time moved its timestamp, not its gap,
    /// so which pass owns it is judged by this rather than by the timestamp.
    /// </summary>
    private static DateTime AnchorOf(DeviceEvent start, CgmProperties? cgm)
    {
        var key = start.SyncIdentifier;
        if (key?.LastIndexOf(':') is not { } colon || colon < 0 || !long.TryParse(key[(colon + 1)..], out var firstReadingMills))
            return start.Timestamp;

        return firstReadingMills.ToUtcDateTime()
            - TimeSpan.FromMinutes(cgm?.WarmupMinutes ?? 0);
    }

    private static CgmProperties? CgmOf(PatientDevice device)
    {
        if (device.DeviceCategory != DeviceCategory.CGM || device.CatalogId is not { } catalogId)
            return null;

        var cgm = DeviceCatalog.GetById(catalogId)?.Cgm;
        return cgm is { IsImplanted: false } ? cgm : null;
    }

    private async Task ReconcileAsync(
        IReadOnlyList<(PatientDevice Device, CgmProperties Cgm)> cgms, DateTime from, DateTime to, WriteOrigin origin,
        CancellationToken ct)
    {
        if (cgms.Count == 0)
            return;

        var eventsFrom = from - Reach - SensorSessionInference.RecordedEventSlack;
        var eventsTo = to + Reach + SensorSessionInference.RecordedEventSlack;
        var events = await deviceEvents.GetAllCopiesAsync(eventsFrom, eventsTo, SessionEventTypes, ct);
        var deleted = await deviceEvents.GetUserDeletedAsync(eventsFrom, eventsTo, SessionEventTypes, ct);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var recent = await deviceEvents.GetAllCopiesAsync(now - SensorSessionInference.DeferralWindow, now.AddTicks(1), SessionEventTypes, ct);
        var warmingUp = await sensorStates.GetWarmingUpReportsAsync(from - Reach, to + Reach, ct);

        foreach (var (device, cgm) in cgms)
        {
            // A device explains only the readings of its registered dates, whatever stayed stamped to it.
            var (deviceFrom, deviceTo) = RegisteredRange(device, from, to);
            if (deviceFrom < deviceTo)
            {
                await ReconcileDeviceAsync(
                    device, cgm, events, deleted, warmingUp, IsDeferred(device, recent, now), deviceFrom, deviceTo, origin, ct);
            }
        }
    }

    private async Task ReconcileDeviceAsync(
        PatientDevice device, CgmProperties cgm, IReadOnlyList<DeviceEvent> events,
        IReadOnlyList<DeviceEvent> deleted, IReadOnlyList<WarmingUpReport> warmingUp, bool deferred,
        DateTime from, DateTime to, WriteOrigin origin, CancellationToken ct)
    {
        var readings = await sensorGlucose.GetAttributedReadingTimesAsync(device.Id, from - Reach, to + Reach, ct);

        var inferred = events
            .Where(e => e.DataSource == DataSources.SensorSessionInference && e.PatientDeviceId == device.Id)
            .ToList();
        var recorded = events
            .Where(e => e.DataSource != DataSources.SensorSessionInference && CouldBeFor(device, e))
            .Select(e => e.Timestamp);

        var detected = Detect(readings, cgm, recorded, warmingUp, timeProvider.GetUtcNow().UtcDateTime)
            .Where(s => s.StartedAt >= from && s.StartedAt < to)
            .ToDictionary(s => SyncIdentifierFor(device.Id, s));

        var stale = inferred
            .Where(e => AnchorOf(e, cgm) >= from && AnchorOf(e, cgm) < to && !detected.ContainsKey(e.SyncIdentifier ?? string.Empty))
            .ToList();
        await WithdrawAsync(device, stale, events, ct);

        if (deferred)
            return;

        var written = inferred.Select(e => e.SyncIdentifier).ToHashSet();
        var unwritten = detected.Where(d => !written.Contains(d.Key)).ToList();
        if (unwritten.Count == 0)
            return;

        var dismissals = deleted.Where(e => CouldBeFor(device, e)).ToList();
        var offsets = readings.ToLookup(r => r.Timestamp, r => r.UtcOffset);

        foreach (var (syncIdentifier, start) in unwritten)
        {
            if (dismissals.Any(d => IsDismissed(start, d, cgm)))
                continue;

            try
            {
                await deviceEvents.CreateAsync(new DeviceEvent
                {
                    Timestamp = start.StartedAt,
                    UtcOffset = offsets[start.FirstReadingAfter].First(),
                    EventType = DeviceEventType.SensorStart,
                    PatientDeviceId = device.Id,
                    DeviceId = device.DeviceId,
                    DataSource = DataSources.SensorSessionInference,
                    SyncIdentifier = syncIdentifier,
                    IsInferred = true,
                }, origin, ct);
            }
            catch (RecreationBlockedException)
            {
                logger.LogDebug(
                    "Inferred sensor start {SyncIdentifier} was deleted by the user while being written", syncIdentifier);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                // Another pass over the same device, the background one or a second edit, wrote it first.
                logger.LogDebug("Inferred sensor start {SyncIdentifier} was written by another pass", syncIdentifier);
            }
        }
    }

    /// <summary>
    /// Puts the recorded session events that could have accounted for the undone starts' gaps to
    /// the trackers again (<see cref="IDeviceEventReactor.OnReplayedAsync"/>). Withdrawing a start
    /// undoes the tracker run it began, and a recorded change dated before it was passed over as
    /// history when it arrived, so it would otherwise never start the run it stands for. Each change
    /// is replayed once (<see cref="SensorSessionInference.DistinctSessions"/>), through the survivor of
    /// its duplicate group, the record a tracker follows (<see cref="DeviceEventPrecedence"/>): a later
    /// record would replace the run the first one started, and a copy the survivor outranks moves no
    /// tracker.
    /// </summary>
    private async Task ReplayRecordedAsync(
        PatientDevice device, IReadOnlyList<DeviceEvent> events, IReadOnlyList<DeviceEvent> withdrawn, CancellationToken ct)
    {
        var replayFrom = withdrawn.Min(e => e.Timestamp) - Reach - SensorSessionInference.RecordedEventSlack;
        var replayTo = withdrawn.Max(e => e.Timestamp) + Reach + SensorSessionInference.RecordedEventSlack;

        var recorded = events
            .Where(e => e.DataSource != DataSources.SensorSessionInference && CouldBeFor(device, e)
                && e.Timestamp >= replayFrom && e.Timestamp <= replayTo)
            .ToList();
        if (recorded.Count == 0)
            return;

        var byId = events.ToDictionary(e => e.Id);
        var survivorOf = new Dictionary<Guid, DeviceEvent>();
        foreach (var (survivor, copies) in await duplicates.GetSurvivorsAsync(RecordType.DeviceEvent, [.. byId.Keys], ct))
        {
            foreach (var id in copies.Append(survivor))
                survivorOf.TryAdd(id, byId[survivor]);
        }

        var replay = SensorSessionInference.DistinctSessions(recorded
            .Select(e => survivorOf.GetValueOrDefault(e.Id))
            .OfType<DeviceEvent>()
            .Where(e => e.DataSource != DataSources.SensorSessionInference)
            .DistinctBy(e => e.Id));

        if (replay.Count == 0)
            return;

        await OfferAsync(device, replay, ct);
    }

    /// <summary>
    /// Puts <paramref name="replay"/> to the trackers (<see cref="IDeviceEventReactor.OnReplayedAsync"/>).
    /// A replay that fails is not retried: the next pass finds no withdrawn or newly shown start to
    /// replay for.
    /// </summary>
    private async Task OfferAsync(PatientDevice device, IReadOnlyList<DeviceEvent> replay, CancellationToken ct)
    {
        try
        {
            await reactor.OnReplayedAsync(replay, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Replaying {Count} session event(s) for device {PatientDeviceId} failed",
                replay.Count, device.Id);
        }
    }

    /// <summary>
    /// Whether <paramref name="device"/> has a session event inference defers to
    /// (<see cref="SensorSessionInference.IsDeferred"/>) among <paramref name="recent"/>.
    /// </summary>
    private static bool IsDeferred(PatientDevice device, IReadOnlyList<DeviceEvent> recent, DateTime now)
        => SensorSessionInference.IsDeferred(recent.Where(e => CouldBeFor(device, e)), now);

    /// <summary>
    /// An unattributed event may well be this sensor's, as may one whose device registration was
    /// deleted; one attributed to another device is not.
    /// </summary>
    private static bool CouldBeFor(PatientDevice device, DeviceEvent e)
        => e.PatientDeviceId == device.Id || e.PatientDeviceId is null;

    /// <summary>
    /// Whether the user's deletion of <paramref name="dismissal"/> dismissed the gap behind
    /// <paramref name="start"/>. A deleted recorded event dismisses the gaps it would have accounted
    /// for. A deleted inferred start dismisses any gap overlapping the longest gap it could have been
    /// read from, since backfill landing in a dismissed gap leaves a shorter gap anywhere inside it.
    /// </summary>
    private static bool IsDismissed(InferredSensorStart start, DeviceEvent dismissal, CgmProperties cgm)
    {
        if (dismissal.DataSource != DataSources.SensorSessionInference)
        {
            return dismissal.Timestamp >= start.LastReadingBefore - SensorSessionInference.RecordedEventSlack
                && dismissal.Timestamp <= start.FirstReadingAfter + SensorSessionInference.RecordedEventSlack;
        }

        var earliestGapStart = dismissal.Timestamp - SensorSessionInference.MaxChangeTime;
        var gapEnd = dismissal.Timestamp + TimeSpan.FromMinutes(cgm.WarmupMinutes);
        return start.LastReadingBefore <= gapEnd && start.FirstReadingAfter >= earliestGapStart;
    }

    private static string SyncIdentifierFor(Guid patientDeviceId, InferredSensorStart start)
        => $"{patientDeviceId:N}:{start.FirstReadingAfter.ToMills()}";
}
