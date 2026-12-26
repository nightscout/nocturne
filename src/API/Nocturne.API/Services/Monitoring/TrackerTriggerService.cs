using Nocturne.API.Services.Realtime;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Repositories;

namespace Nocturne.API.Services.Monitoring;

/// <summary>
/// Advances tracker instances when a matching <see cref="DeviceEvent"/> is written: a site change
/// completes the running infusion-site instance and starts a new one, a sensor change does the same
/// for the sensor tracker, and so on for whatever a definition lists in its trigger event types. An
/// event in its end event types (a pod deactivated, say) completes the running instance and starts
/// nothing. Deleting the event undoes either (<see cref="OnDeletedAsync"/>).
/// </summary>
/// <remarks>
/// Registered as the <see cref="IDeviceEventReactor"/> adapter, so it runs from the device-event write
/// chokepoint and therefore fires for connector ingest and direct V4 writes alike. It passes over the
/// events <see cref="TrackerDeviceEventWriter"/> records.
/// <para>
/// One physical change advances a tracker once: only the survivor of a duplicate group
/// (<see cref="DeviceEventPrecedence"/>) moves it, and a copy the survivor outranks does nothing.
/// A survivor that arrives after one of its copies advanced a tracker first undoes what the copy did
/// to each tracker the survivor advances, as deleting the copy would (<see cref="OnDeletedAsync"/>),
/// then advances it itself. A tracker the survivor does not advance keeps the copy's run.
/// </para>
/// </remarks>
/// <seealso cref="IDeviceEventReactor"/>
/// <seealso cref="TrackerDefinition.TriggerEventTypes"/>
public class TrackerTriggerService : IDeviceEventReactor
{
    private readonly ITrackerRepository _trackerRepository;
    private readonly IDuplicateGroupReader _duplicates;
    private readonly ISignalRBroadcastService _broadcast;
    private readonly TimeProvider _time;
    private readonly ILogger<TrackerTriggerService> _logger;

    public TrackerTriggerService(
        ITrackerRepository trackerRepository,
        IDuplicateGroupReader duplicates,
        ISignalRBroadcastService broadcast,
        TimeProvider timeProvider,
        ILogger<TrackerTriggerService> logger
    )
    {
        _trackerRepository = trackerRepository;
        _duplicates = duplicates;
        _broadcast = broadcast;
        _time = timeProvider;
        _logger = logger;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <inheritdoc />
    public Task OnCreatedAsync(IReadOnlyList<DeviceEvent> created, CancellationToken ct = default)
        => AdvanceAllAsync(created, replay: false, ct);

    private async Task AdvanceAllAsync(IReadOnlyList<DeviceEvent> created, bool replay, CancellationToken ct)
    {
        if (created.Count == 0)
            return;

        // Every tracker configured to follow the event advances: a device event is a fact about the
        // tenant's hardware, and trackers are the tenant's. The new instance records the definition's
        // creator, since a connector-ingested event carries no user.
        var definitions = await _trackerRepository.GetAllDefinitionsAsync(ct);

        var triggers = definitions
            .Select(definition => (
                Definition: definition,
                Starts: ParseTriggerEventTypes(definition.TriggerEventTypes),
                Ends: ParseEndEventTypes(definition.EndEventTypes)))
            // Event-mode trackers are scheduled against a calendar date and StartInstanceAsync needs a
            // ScheduledAt no device event can supply, so only Duration trackers are triggerable.
            .Where(t => (t.Starts.Count > 0 || t.Ends.Count > 0) && t.Definition.Mode == TrackerMode.Duration)
            .ToList();

        if (triggers.Count == 0)
            return;

        var candidates = created.Where(e => e.DataSource != DataSources.Tracker).ToList();
        var survivors = await _duplicates.GetSurvivorsAsync(RecordType.DeviceEvent, [.. candidates.Select(e => e.Id)], ct);

        // What a person noted on a run is about the change, so the run that takes its place keeps it: the nearest one
        // that can be the change of the event deleted.
        var notesOfDeleted = new Dictionary<(Guid Event, Guid Definition), DeletedRun>();
        foreach (var deleted in _deletedRuns)
        {
            var starts = triggers.Where(t => t.Definition.Id == deleted.Run.DefinitionId).Select(t => t.Starts).FirstOrDefault() ?? [];
            var successor = candidates
                .Where(e => survivors.ContainsKey(e.Id) && starts.Contains(e.EventType)
                    && MatchesNotesFilter(deleted.Run.Definition, e) && deleted.CanBeOf(e))
                .MinBy(deleted.ApartFrom);
            if (successor is not null)
                notesOfDeleted.TryAdd((successor.Id, deleted.Run.DefinitionId), deleted);
        }

        // Oldest first: one batch can carry several changes for the same tracker, and each is what
        // completes the instance the previous one started.
        foreach (var deviceEvent in candidates.OrderBy(e => e.Timestamp))
        {
            if (!survivors.TryGetValue(deviceEvent.Id, out var copies))
                continue;

            var copyIds = copies.Select(id => id.ToString()).ToHashSet();
            foreach (var (definition, starts, ends) in triggers)
            {
                var starting = starts.Contains(deviceEvent.EventType);
                if (!starting && !ends.Contains(deviceEvent.EventType))
                    continue;

                if (!MatchesNotesFilter(definition, deviceEvent))
                    continue;

                var undone = await UndoAsync(copyIds, definition.Id, ct);
                if (!starting)
                {
                    await EndAsync(definition, deviceEvent, ct);
                    continue;
                }

                var deletedRun = notesOfDeleted.GetValueOrDefault((deviceEvent.Id, definition.Id));
                var startNotes = NotesOf(undone) ?? deletedRun?.Run.StartNotes;
                TrackerSuccessionOutcome outcome;
                for (var attempt = 1;
                     (outcome = await AdvanceAsync(definition, deviceEvent, startNotes, replay, ct)) == TrackerSuccessionOutcome.CopyRunning
                         && attempt < MaxAttempts;
                     attempt++)
                    startNotes = NotesOf(await UndoAsync(
                        await CopiesOfAsync(_trackerRepository, deviceEvent, ct) ?? copyIds, definition.Id, ct)) ?? startNotes;
                if (deletedRun is not null && outcome == TrackerSuccessionOutcome.Started)
                    _deletedRuns.Remove(deletedRun);
            }
        }
    }

    /// <summary>
    /// How often a start is tried while copies of its change start runs beside it. Each copy starts one run, so this
    /// is more than any change has copies written at once.
    /// </summary>
    private const int MaxAttempts = 5;

    /// <summary>The other records of the change <paramref name="deviceEvent"/> stands for, or null when another record does.</summary>
    private static async Task<IReadOnlySet<string>?> CopiesOfAsync(
        ITrackerRepository trackers, DeviceEvent deviceEvent, CancellationToken ct) =>
        (await trackers.GetDeviceEventCopiesAsync(deviceEvent.Id, ct))?.Select(id => id.ToString()).ToHashSet();

    /// <summary>
    /// Completes whatever is running for the definition at the event's timestamp and starts nothing.
    /// A run started at or after that moment is newer than the end, so it is left running; that also
    /// makes a re-published or backfilled end a no-op once the next run has started.
    /// </summary>
    /// <remarks>
    /// The duplicate group is read again under the lock, for the reason <see cref="AdvanceAsync"/> gives: a copy that
    /// ended the run since the caller undid the copies' ends has its end undone here first.
    /// <para>
    /// An end a copy gave a run that a later one has followed is not undone. The change has then ended that run, so
    /// its end moves to the event and no other run ends.
    /// </para>
    /// </remarks>
    private async Task EndAsync(TrackerDefinition definition, DeviceEvent deviceEvent, CancellationToken ct)
    {
        var endedBy = deviceEvent.Id.ToString();
        var (reopened, moved, ended) = await _trackerRepository.ExecuteUnderDefinitionLockAsync(
            definition.Id,
            async (tx, token) =>
            {
                List<TrackerInstance> completed = [];
                List<TrackerInstance> movedRuns = [];
                if (await CopiesOfAsync(tx, deviceEvent, token) is not { } copies)
                    return (Reopened: (IReadOnlyList<TrackerInstance>)[], Moved: movedRuns, Completed: completed);

                var resumed = await tx.ReopenCompletedByAsync(definition.Id, copies, token);
                if (await MoveCopiesEndsAsync(tx, definition.Id, deviceEvent, copies, movedRuns, token))
                    return (Reopened: resumed, Moved: movedRuns, Completed: completed);

                foreach (var run in await tx.GetActiveInstancesForDefinitionAsync(definition.Id, token))
                {
                    if (run.StartedAt >= deviceEvent.Timestamp)
                        continue;

                    var won = await tx.CompleteInstanceAsync(
                        run.Id,
                        TrackerSchedule.ReasonForReplacement(definition.LifespanHours, run.StartedAt, deviceEvent.Timestamp),
                        $"Auto-completed by {deviceEvent.EventType}",
                        endedBy,
                        deviceEvent.Timestamp,
                        token);
                    if (won is not null)
                        completed.Add(won);
                }
                return (Reopened: resumed, Moved: movedRuns, Completed: completed);
            },
            standsWithoutCheck: attempt => attempt.Reopened.Count == 0 && attempt.Moved.Count == 0 && attempt.Completed.Count == 0,
            ct);

        await ReportReopenedAsync(reopened);
        await ReportMovedAsync(moved);
        foreach (var instance in ended)
        {
            _logger.LogInformation(
                "Ended tracker instance {InstanceId} for {DefinitionName} on {EventType}",
                instance.Id,
                definition.Name,
                deviceEvent.EventType);
            await _broadcast.BroadcastTrackerUpdateAsync(
                TrackerRealtimeAction.Complete, TrackerInstanceDto.From(instance, UtcNow));
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// A deleted change never happened, so the run it started is undone and the run it replaced
    /// resumes (<see cref="ITrackerRepository.RevertStartAsync"/>). Only a run still going is undone:
    /// once a later change has replaced it, it is the tracker's history, unless that change is
    /// deleted too. The run is found by the event's id alone, so it is undone even when its
    /// definition no longer follows that kind of event.
    /// </remarks>
    public async Task OnDeletedAsync(IReadOnlyList<DeviceEvent> deleted, CancellationToken ct = default)
    {
        var undone = await UndoAsync(deleted.Select(e => e.Id.ToString()).ToHashSet(), definitionId: null, ct);
        _deletedRuns.AddRange(undone.Where(run => run.StartNotes is not null).Select(run => new DeletedRun(
            run, deleted.Any(e => e.IsInferred && e.Id.ToString() == run.StartTreatmentId))));
    }

    /// <summary>A run undone for a deleted event, and whether that event was inferred.</summary>
    private sealed record DeletedRun(TrackerInstance Run, bool Inferred)
    {
        public TimeSpan ApartFrom(DeviceEvent other) => (Run.StartedAt - other.Timestamp).Duration();

        /// <summary>Whether <paramref name="other"/> is near enough to record the same change.</summary>
        public bool CanBeOf(DeviceEvent other) =>
            ApartFrom(other) <= (Inferred || other.IsInferred ? InferredDeviceChanges.Reach : DuplicateMatchingWindow.Drifted);
    }

    /// <summary>
    /// The noted runs undone for a deleted event. A write that replaces an event, and a delete that promotes its copy,
    /// tell of the delete first and then, in the same scope, of the record that stands for the change now.
    /// </summary>
    private readonly List<DeletedRun> _deletedRuns = [];

    private static string? NotesOf(IEnumerable<TrackerInstance> runs) =>
        runs.Select(run => run.StartNotes).FirstOrDefault(notes => notes is not null);

    /// <summary>
    /// Undoes what the events <paramref name="deletedIds"/> did to the trackers, as <see cref="OnDeletedAsync"/>
    /// describes: to every tracker, or to the tracker <paramref name="definitionId"/> alone.
    /// </summary>
    /// <returns>The runs undone, newest first.</returns>
    private async Task<IReadOnlyList<TrackerInstance>> UndoAsync(IReadOnlySet<string> deletedIds, Guid? definitionId, CancellationToken ct)
    {
        if (deletedIds.Count == 0)
            return [];

        List<TrackerInstance> undone = [];

        // Newest first, so of a chain of deleted changes each undo exposes the run the next one started.
        var pending = new Stack<TrackerInstance>(
            (await _trackerRepository.GetRunningStartedByAsync(deletedIds, ct))
                .Where(i => definitionId is not { } only || i.DefinitionId == only)
                .OrderBy(i => i.StartedAt));

        while (pending.TryPop(out var run))
        {
            var revert = await _trackerRepository.ExecuteUnderDefinitionLockAsync(
                run.DefinitionId,
                (tx, token) => tx.RevertStartAsync(run.DefinitionId, run.StartTreatmentId!, cancellationToken: token),
                standsWithoutCheck: attempt => attempt is null,
                ct);
            if (revert is null)
                continue;

            undone.Add(revert.Removed);

            _logger.LogInformation(
                "Undid tracker instance {InstanceId} for {DefinitionName}: the change that started it was deleted or outranked",
                revert.Removed.Id,
                run.Definition.Name);

            await _broadcast.BroadcastTrackerUpdateAsync(
                TrackerRealtimeAction.Delete, TrackerInstanceDto.From(revert.Removed, UtcNow));
            foreach (var reopened in revert.Reopened)
            {
                await _broadcast.BroadcastTrackerUpdateAsync(
                    TrackerRealtimeAction.Reopen, TrackerInstanceDto.From(reopened, UtcNow));
                if (reopened.StartTreatmentId is { } startedBy && deletedIds.Contains(startedBy))
                    pending.Push(reopened);
            }
        }

        await ReopenEndedAsync(deletedIds, definitionId, ct);
        return undone;
    }

    /// <summary>
    /// A deleted end never happened either, so the run it completed resumes, unless a later run has
    /// started since (<see cref="ITrackerRepository.ReopenCompletedByAsync"/>). Runs after the start
    /// reverts, which have already reopened what a deleted start had replaced.
    /// </summary>
    private async Task ReopenEndedAsync(IReadOnlyCollection<string> deletedIds, Guid? onlyDefinitionId, CancellationToken ct)
    {
        foreach (var definitionId in await _trackerRepository.GetDefinitionsCompletedByAsync(deletedIds, ct))
        {
            if (onlyDefinitionId is { } only && definitionId != only)
                continue;

            var reopened = await _trackerRepository.ExecuteUnderDefinitionLockAsync(
                definitionId,
                (tx, token) => tx.ReopenCompletedByAsync(definitionId, deletedIds, token),
                standsWithoutCheck: attempt => attempt.Count == 0,
                ct);

            await ReportReopenedAsync(reopened);
        }
    }

    private async Task ReportReopenedAsync(IReadOnlyList<TrackerInstance> reopened)
    {
        foreach (var instance in reopened)
        {
            _logger.LogInformation(
                "Reopened tracker instance {InstanceId} for {DefinitionName}: the event that ended it was deleted or outranked",
                instance.Id,
                instance.Definition.Name);
            await _broadcast.BroadcastTrackerUpdateAsync(
                TrackerRealtimeAction.Reopen, TrackerInstanceDto.From(instance, UtcNow));
        }
    }

    /// <inheritdoc />
    public Task OnReplayedAsync(IReadOnlyList<DeviceEvent> events, CancellationToken ct = default)
        => AdvanceAllAsync(events, replay: true, ct);

    /// <inheritdoc />
    /// <remarks>
    /// The run of a copy is one of two things. Still going, it is undone and the survivor advances the tracker, or
    /// the run of the manual start the survivor records resumes. Ended by the survivor's own run, which started
    /// while the two records were not yet known to be one change, it is taken back out of the history. Any other
    /// ended run stays: the change after it ended it, or a person has moved it to a tracker the survivor started
    /// no run of (<see cref="ITrackerRepository.CorrectInstanceAsync"/>).
    /// <para>
    /// A run that a copy ended without starting another ends at the survivor instead (<see cref="MoveEndsAsync"/>).
    /// </para>
    /// </remarks>
    public async Task OnRepickedAsync(IReadOnlyList<DeviceEvent> survivors, CancellationToken ct = default)
    {
        List<DeviceEvent> replayed = [];
        foreach (var survivor in survivors)
        {
            if (await CopiesOfAsync(_trackerRepository, survivor, ct) is not { Count: > 0 } copies)
                continue;

            await MoveEndsAsync(survivor, copies, ct);

            var manual = TrackerDeviceEventWriter.RunStartedBy(survivor) is { } runId
                ? await _trackerRepository.FindRunAsync(runId, ct)
                : null;
            var runs = await _trackerRepository.GetStartedByAsync(copies, ct);
            var startedOn = manual is null
                ? (await _trackerRepository.GetStartedByAsync([survivor.Id.ToString()], ct)).Select(run => run.DefinitionId).ToHashSet()
                : [];
            bool ReplacedBySurvivor(TrackerInstance run) =>
                run.CompletedAt is not null
                && (manual is null
                    ? run.CompleteTreatmentId == survivor.Id.ToString() && startedOn.Contains(run.DefinitionId)
                    : run.DefinitionId == manual.DefinitionId && run.CompletedAt == manual.StartedAt);

            // A withdrawal ends the run before it at the survivor, and that one can be another copy's.
            while (runs.FirstOrDefault(ReplacedBySurvivor) is { } run && await WithdrawAsync(run, ct))
                runs = await _trackerRepository.GetStartedByAsync(copies, ct);

            if (runs.All(run => run.CompletedAt is not null))
                continue;
            if (manual is not null)
                await UndoAsync(copies, manual.DefinitionId, ct);
            else
                replayed.Add(survivor);
        }

        await OnReplayedAsync(replayed, ct);
    }

    /// <summary>
    /// Moves the ends that <paramref name="copies"/> gave the runs of the trackers <paramref name="survivor"/> ends to
    /// the survivor. A run that a later one has followed stays history, so its end moves in place: it is not reopened.
    /// </summary>
    private async Task MoveEndsAsync(DeviceEvent survivor, IReadOnlySet<string> copies, CancellationToken ct)
    {
        if (survivor.DataSource == DataSources.Tracker)
            return;

        foreach (var definitionId in await _trackerRepository.GetDefinitionsCompletedByAsync(copies, ct))
        {
            if (await _trackerRepository.GetDefinitionByIdAsync(definitionId, ct) is not { Mode: TrackerMode.Duration } definition
                || ParseTriggerEventTypes(definition.TriggerEventTypes).Contains(survivor.EventType)
                || !ParseEndEventTypes(definition.EndEventTypes).Contains(survivor.EventType)
                || !MatchesNotesFilter(definition, survivor))
                continue;

            var moved = await _trackerRepository.ExecuteUnderDefinitionLockAsync(
                definitionId,
                async (tx, token) =>
                {
                    List<TrackerInstance> movedRuns = [];
                    if (await CopiesOfAsync(tx, survivor, token) is { } now)
                        await MoveCopiesEndsAsync(tx, definitionId, survivor, now, movedRuns, token);
                    return movedRuns;
                },
                standsWithoutCheck: attempt => attempt.Count == 0,
                ct);

            await ReportMovedAsync(moved);
        }
    }

    /// <summary>
    /// Moves the ends that <paramref name="copies"/> gave runs of <paramref name="definitionId"/> to
    /// <paramref name="survivor"/> in the caller's unit, and adds each run moved to <paramref name="moved"/>. An end the
    /// survivor's time cannot be (<see cref="ITrackerRepository.MoveEndAsync"/>) stays.
    /// </summary>
    /// <returns>Whether a copy had ended a run, moved or not.</returns>
    private static async Task<bool> MoveCopiesEndsAsync(
        ITrackerRepository tx, Guid definitionId, DeviceEvent survivor, IReadOnlySet<string> copies,
        List<TrackerInstance> moved, CancellationToken ct)
    {
        var found = false;
        foreach (var copy in copies)
            foreach (var run in await tx.GetCompletedByAsync(definitionId, copy, ct))
            {
                found = true;
                if (await tx.MoveEndAsync(
                        run, survivor.Timestamp, TrackerSuccession.ReasonAt(run, survivor.Timestamp), survivor.Id.ToString(), ct) is { } at)
                    moved.Add(at);
            }
        return found;
    }

    private async Task ReportMovedAsync(IReadOnlyList<TrackerInstance> moved)
    {
        foreach (var run in moved)
        {
            _logger.LogInformation(
                "Moved the end of tracker instance {InstanceId} for {DefinitionName} to the record that stands for it",
                run.Id,
                run.Definition.Name);
            await _broadcast.BroadcastTrackerUpdateAsync(TrackerRealtimeAction.Complete, TrackerInstanceDto.From(run, UtcNow));
        }
    }

    private async Task<bool> WithdrawAsync(TrackerInstance run, CancellationToken ct)
    {
        if (await TrackerSuccession.WithdrawAsync(_trackerRepository, run, ct) is not { } endedInstead)
            return false;

        _logger.LogInformation(
            "Withdrew tracker instance {InstanceId} for {DefinitionName}: the run after it stands for the same change",
            run.Id,
            run.Definition.Name);
        await _broadcast.BroadcastTrackerUpdateAsync(TrackerRealtimeAction.Delete, TrackerInstanceDto.From(run, UtcNow));
        foreach (var instance in endedInstead)
            await _broadcast.BroadcastTrackerUpdateAsync(
                TrackerRealtimeAction.Complete, TrackerInstanceDto.From(instance, UtcNow));
        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetReactedAsync(IReadOnlyCollection<Guid> eventIds, CancellationToken ct = default)
    {
        var ids = eventIds.Select(id => id.ToString()).ToList();
        return IdsOf([
            .. (await _trackerRepository.GetStartedByAsync(ids, ct)).Select(run => run.StartTreatmentId),
            .. await _trackerRepository.GetCompletersAsync(ids, ct),
        ]);
    }

    private static HashSet<Guid> IdsOf(IEnumerable<string?> treatmentIds) =>
        treatmentIds.Select(i => Guid.TryParse(i, out var id) ? id : (Guid?)null).OfType<Guid>().ToHashSet();

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetFollowedAsync(IReadOnlyCollection<Guid> eventIds, CancellationToken ct = default)
    {
        if (eventIds.Count == 0)
            return new HashSet<Guid>();

        return IdsOf((await _trackerRepository.GetRunningStartedByAsync(eventIds.Select(id => id.ToString()).ToList(), ct))
            .Select(run => run.StartTreatmentId));
    }

    /// <summary>
    /// Completes whatever is running for the definition and starts a fresh instance at the event's
    /// timestamp, unless a guard says this event does not represent a new change.
    /// </summary>
    /// <remarks>
    /// Two records of one change can be written at once, and each can read itself as the survivor before the other
    /// is linked to it. So the group is read again under the definition's lock: whichever of the two starts comes
    /// second sees the other, and leaves the change to it or takes its run back first. A run a person started by hand
    /// for the change stays, also when this event stands for the change in its group.
    /// </remarks>
    private async Task<TrackerSuccessionOutcome> AdvanceAsync(
        TrackerDefinition definition,
        DeviceEvent deviceEvent,
        string? startNotes,
        bool replay,
        CancellationToken ct
    )
    {
        var startTreatmentId = deviceEvent.Id.ToString();

        // Connectors re-publish a moving window, so the same change can reach the chokepoint more than
        // once. An instance already started from this event means it has been handled. Connectors also
        // backfill older events into that window, and one dated at or before the running instance is
        // history rather than a new change.
        var succession = await TrackerSuccession.StartAsync(
            _trackerRepository,
            _broadcast,
            _time,
            _logger,
            definition,
            deviceEvent.Timestamp,
            completionNotes: $"Auto-completed by {deviceEvent.EventType}",
            completeTreatmentId: startTreatmentId,
            (tx, _, token) => tx.StartInstanceAsync(
                definition.Id,
                definition.CreatedBy,
                startNotes: startNotes,
                startTreatmentId: startTreatmentId,
                startedAt: deviceEvent.Timestamp,
                cancellationToken: token
            ),
            ct,
            alreadyStarted: (running, _) => running.Any(i => i.StartTreatmentId == startTreatmentId),
            replay,
            stop: async (tx, running, token) =>
            {
                if (await tx.GetDeviceEventCopiesAsync(deviceEvent.Id, token) is not { } copies)
                    return TrackerSuccessionOutcome.Outranked;
                if (running.Any(i => copies.Any(copy => i.StartTreatmentId == copy.ToString())))
                    return TrackerSuccessionOutcome.CopyRunning;
                foreach (var manual in copies.Count == 0 ? [] : running.Where(i => i.StartTreatmentId is null))
                    if (await tx.HasDeviceEventAsync(copies, DataSources.Tracker, TrackerDeviceEventWriter.StartKey(manual.Id), token))
                        return TrackerSuccessionOutcome.AlreadyStarted;
                return null;
            }
        );
        if (succession.Started is not { } newInstance)
        {
            _logger.LogDebug(
                "Skipping tracker {DefinitionName} for device event at {EventTime}: {Outcome}",
                definition.Name,
                deviceEvent.Timestamp,
                succession.Outcome
            );
            return succession.Outcome;
        }

        _logger.LogInformation(
            "Auto-started tracker instance {InstanceId} for {DefinitionName} on {EventType}",
            newInstance.Id,
            definition.Name,
            deviceEvent.EventType
        );
        return succession.Outcome;
    }

    /// <summary>
    /// Applies the definition's optional notes substring filter, which distinguishes trackers that share
    /// an event type (two pump sites logged as "Site Change" with different notes, say).
    /// </summary>
    private static bool MatchesNotesFilter(TrackerDefinition definition, DeviceEvent deviceEvent)
    {
        if (string.IsNullOrWhiteSpace(definition.TriggerNotesContains))
            return true;

        return deviceEvent.Notes is not null
            && deviceEvent.Notes.Contains(definition.TriggerNotesContains, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves a definition's trigger list, which holds Nightscout event-type names, to device event
    /// types: the names in <see cref="TrackerEventTypes.TriggerableEventTypes"/>, through
    /// <see cref="TrackerEventTypes.CanonicalTrigger"/> as the definition DTO reads them. Any other
    /// name is ignored.
    /// </summary>
    internal static HashSet<DeviceEventType> ParseTriggerEventTypes(IEnumerable<string> eventTypes) =>
        ParseEventTypes(eventTypes, TrackerEventTypes.CanonicalTrigger);

    /// <summary>
    /// As <see cref="ParseTriggerEventTypes"/>, for a definition's end list against
    /// <see cref="TrackerEventTypes.EndingEventTypes"/>.
    /// </summary>
    internal static HashSet<DeviceEventType> ParseEndEventTypes(IEnumerable<string> eventTypes) =>
        ParseEventTypes(eventTypes, TrackerEventTypes.CanonicalEnd);

    private static HashSet<DeviceEventType> ParseEventTypes(IEnumerable<string> eventTypes, Func<string, string?> canonicalise) =>
        [.. eventTypes
            .Select(canonicalise)
            .OfType<string>()
            .Select(name => TreatmentTypeMaps.DeviceEventTypeMap.TryGetValue(name, out var parsed)
                ? parsed
                : (DeviceEventType?)null)
            .OfType<DeviceEventType>()];
}
