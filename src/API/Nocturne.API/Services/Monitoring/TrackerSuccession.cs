using Nocturne.API.Services.Realtime;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Monitoring;

/// <summary>
/// A new run of a Duration tracker replaces the one before it, whether a person started it or a
/// device event did: two runs of one sensor tracker would each fire the same threshold ladder.
/// Event trackers are exempt, because two booked appointments of one kind are both real.
/// </summary>
/// <remarks>
/// Every start goes through <see cref="StartAsync"/>, which reads the running instances, completes
/// them and starts the new run under the definition's lock
/// (<see cref="ITrackerRepository.ExecuteUnderDefinitionLockAsync{T}"/>). Two writers advancing one
/// tracker at once, a connector batch and a phone upload of the same site change say, would
/// otherwise both read the same run and both start a successor.
/// </remarks>
public static class TrackerSuccession
{
    /// <summary>
    /// Completes every running instance of a Duration <paramref name="definition"/> at
    /// <paramref name="startedAt"/> and starts the new run with <paramref name="start"/>, which is handed the start
    /// notes of a run taken back below, in one
    /// transaction. Starts nothing, completing nothing, when a running instance started at or after
    /// that moment: the start is then history rather than a replacement, and completing the newer
    /// run would rewind the tracker. A run that a copy of the start's own change began is no such instance:
    /// it is taken back first (<see cref="SucceededAsync"/>), and broadcast as <see cref="TrackerRealtimeAction.Delete"/>. Starts nothing when <paramref name="alreadyStarted"/> says a
    /// running instance already stands for this start, or when another writer completes a running
    /// instance first. With <paramref name="replay"/> it also starts nothing when nothing is running
    /// and a run of the definition, or one <paramref name="completeTreatmentId"/> started, ended after
    /// <paramref name="startedAt"/>: someone has already
    /// moved the tracker past the start being re-offered. Each run it completes is broadcast as
    /// <see cref="TrackerRealtimeAction.Complete"/>, then the new run as
    /// <see cref="TrackerRealtimeAction.Create"/>; with no <paramref name="broadcast"/> nothing is,
    /// for a caller inside a transaction it has yet to commit, which broadcasts after.
    /// The reason of each run it completes is inferred (<see cref="ReasonFor"/>) unless
    /// <paramref name="replaced"/> gives the reason of that very run.
    /// <paramref name="afterCommit"/> runs with the result of a start once the repository's work returns and
    /// before any broadcast, for a caller that owns no outer transaction, as the broadcasts are (see
    /// <see cref="TrackerDeviceEventWriter"/>), and gives the result to broadcast and return.
    /// <paramref name="stop"/> is asked under the lock, with the running runs, whether the start still stands,
    /// and names the outcome when it does not; nothing is then completed or started.
    /// <paramref name="records"/> is the device event that will record a manual start, null when none will.
    /// </summary>
    /// <remarks>
    /// Every start is a compare-and-set write. A replay of a start that committed, inside this call,
    /// finds the run an earlier attempt started by its id and answers it as
    /// <see cref="TrackerSuccessionOutcome.StartedEarlier"/>, with the runs that attempt completed, so
    /// the caller reports it as it does a fresh start. A run this call did not start is found by what
    /// runs at all for a Duration start, and for an Event start, which never replaces a run, only
    /// through <paramref name="alreadyStarted"/>, so a second distinct start of an Event definition
    /// is never refused; either starts nothing. It cuts
    /// <paramref name="startedAt"/> to the precision the store keeps
    /// (<see cref="NocturneDbContext.AtStoredPrecision"/>), because the run it reads back holds the
    /// time truncated to the microsecond, and hands that cut time to <paramref name="alreadyStarted"/>
    /// beside the running runs, so a check compares against the stored form and never truncates itself.
    /// </remarks>
    public static async Task<TrackerSuccessionResult> StartAsync(
        ITrackerRepository repository,
        ISignalRBroadcastService? broadcast,
        TimeProvider time,
        ILogger logger,
        TrackerDefinition definition,
        DateTime startedAt,
        string? completionNotes,
        string? completeTreatmentId,
        Func<ITrackerRepository, string?, CancellationToken, Task<TrackerInstance>> start,
        CancellationToken ct,
        Func<IReadOnlyList<TrackerInstance>, DateTime, bool>? alreadyStarted = null,
        bool replay = false,
        Func<TrackerSuccessionResult, Task<TrackerSuccessionResult>>? afterCommit = null,
        Func<ITrackerRepository, IReadOnlyList<TrackerInstance>, CancellationToken, Task<TrackerSuccessionOutcome?>>? stop = null,
        ReplacedRunReason? replaced = null,
        DeviceEvent? records = null)
    {
        startedAt = NocturneDbContext.AtStoredPrecision(startedAt);
        TrackerSuccessionResult? attempted = null;
        var result = await repository.ExecuteUnderDefinitionLockAsync(
            definition.Id,
            async (tx, token) =>
            {
                List<TrackerInstance> completed = [];
                List<TrackerInstance> takenBack = [];
                var running = await tx.GetActiveInstancesForDefinitionAsync(definition.Id, token);
                if (attempted?.Started is { } earlier && running.FirstOrDefault(i => i.Id == earlier.Id) is { } found)
                    return attempted with { Outcome = TrackerSuccessionOutcome.StartedEarlier, Started = found };
                if (alreadyStarted?.Invoke(running, startedAt) == true)
                    return new TrackerSuccessionResult(TrackerSuccessionOutcome.AlreadyStarted, null, completed);
                if (stop is not null && await stop(tx, running, token) is { } stopped)
                    return new TrackerSuccessionResult(stopped, null, completed);
                if (definition.Mode == TrackerMode.Duration)
                {
                    if (replay && running.Count == 0
                        && await tx.HasRunEndedAfterAsync(definition.Id, startedAt, completeTreatmentId, token))
                        return new TrackerSuccessionResult(TrackerSuccessionOutcome.EndedSince, null, completed);
                    var (succeeded, copies) = await SucceededAsync(tx, definition, running, startedAt, records, token);
                    if (AnyStartedSince(succeeded, startedAt))
                        return new TrackerSuccessionResult(TrackerSuccessionOutcome.NewerRunning, null, completed);

                    foreach (var copy in copies)
                    {
                        // Null when a person ended or deleted it meanwhile, which then stands.
                        if (await tx.RevertStartAsync(definition.Id, copy.StartTreatmentId!, cancellationToken: token) is { } revert)
                            takenBack.Add(revert.Removed);
                    }
                    if (copies.Count > 0)
                        running = await tx.GetActiveInstancesForDefinitionAsync(definition.Id, token);

                    foreach (var instance in running)
                    {
                        var won = await tx.CompleteInstanceAsync(
                            instance.Id,
                            replaced?.InstanceId == instance.Id ? replaced.Reason : ReasonFor(definition, instance, startedAt),
                            completionNotes,
                            completeTreatmentId,
                            startedAt,
                            token
                        );
                        if (won is null)
                            return new TrackerSuccessionResult(TrackerSuccessionOutcome.CompletedElsewhere, null, completed)
                            {
                                TakenBack = takenBack,
                            };
                        completed.Add(won);
                    }
                }

                var copysNotes = takenBack.Select(run => run.StartNotes).FirstOrDefault(notes => notes is not null);
                return attempted = new TrackerSuccessionResult(
                    TrackerSuccessionOutcome.Started, await start(tx, copysNotes, token), completed)
                {
                    TakenBack = takenBack,
                };
            },
            standsWithoutCheck: attempt =>
                attempt.Started is null && attempt.Completed.Count == 0 && attempt.TakenBack.Count == 0,
            ct
        );

        if (afterCommit is not null && result.Started is not null)
            result = await afterCommit(result);

        foreach (var instance in result.TakenBack)
        {
            logger.LogInformation(
                "Took back tracker instance {InstanceId} of {DefinitionName}: the run starting {StartedAt} stands for the same change",
                instance.Id,
                definition.Name,
                startedAt
            );
            if (broadcast is not null)
                await broadcast.BroadcastTrackerUpdateAsync(
                    TrackerRealtimeAction.Delete,
                    TrackerInstanceDto.From(instance, time.GetUtcNow().UtcDateTime)
                );
        }

        foreach (var instance in result.Completed)
        {
            logger.LogInformation(
                "Completed tracker instance {InstanceId} for {DefinitionName}, replaced by a run starting {StartedAt}",
                instance.Id,
                definition.Name,
                startedAt
            );
            if (broadcast is not null)
                await broadcast.BroadcastTrackerUpdateAsync(
                    TrackerRealtimeAction.Complete,
                    TrackerInstanceDto.From(instance, time.GetUtcNow().UtcDateTime)
                );
        }

        if (broadcast is not null && result.Started is { } started)
            await broadcast.BroadcastTrackerUpdateAsync(
                TrackerRealtimeAction.Create,
                TrackerInstanceDto.From(started, time.GetUtcNow().UtcDateTime)
            );

        return result;
    }

    /// <summary>
    /// The newest run a start of <paramref name="definition"/> at <paramref name="startedAt"/>, which
    /// <paramref name="records"/> will record, would complete, with the reason <see cref="StartAsync"/> infers for it.
    /// Null when it would complete none.
    /// </summary>
    public static async Task<ReplacedRun?> ReplacesAsync(
        ITrackerRepository repository, TrackerDefinition definition, DateTime startedAt, DeviceEvent? records, CancellationToken ct)
    {
        if (definition.Mode != TrackerMode.Duration)
            return null;

        startedAt = NocturneDbContext.AtStoredPrecision(startedAt);
        var running = await repository.GetActiveInstancesForDefinitionAsync(definition.Id, ct);
        var (succeeded, _) = await SucceededAsync(repository, definition, running, startedAt, records, ct);
        if (succeeded.Count == 0 || AnyStartedSince(succeeded, startedAt))
            return null;

        // The run a copy had replaced can be one the reader's history clamp hides, which the start still completes.
        return succeeded[0].IsActive || await repository.GetInstanceByIdAsync(succeeded[0].Id, ct) is not null
            ? new ReplacedRun(succeeded[0], ReasonFor(definition, succeeded[0], startedAt))
            : null;
    }

    /// <summary>
    /// The runs a start at <paramref name="startedAt"/> meets, newest first. They are the <paramref name="running"/>
    /// ones, unless one of them started at or after it. Then each run that a copy of the change
    /// <paramref name="records"/> describes had started counts as never begun, and what it replaced as running, since
    /// one change advances a tracker once (<see cref="TrackerTriggerService"/>).
    /// </summary>
    /// <remarks>
    /// Only that case is settled before the start: a run a copy began earlier is completed like any other and taken back
    /// once the start's event is stored and linked (<see cref="WithdrawAsync"/>).
    /// </remarks>
    /// <returns>The runs, and the copies' runs to take back, in the order to take them back.</returns>
    private static async Task<(IReadOnlyList<TrackerInstance> Succeeded, IReadOnlyList<TrackerInstance> Copies)> SucceededAsync(
        ITrackerRepository repository,
        TrackerDefinition definition,
        IReadOnlyList<TrackerInstance> running,
        DateTime startedAt,
        DeviceEvent? records,
        CancellationToken ct)
    {
        if (records is null || !AnyStartedSince(running, startedAt) || running.All(run => run.StartTreatmentId is null))
            return (running, []);

        var copyIds = (await repository.GetCopiesOfUnstoredAsync(records, ct)).Select(id => id.ToString()).ToHashSet();
        List<TrackerInstance> succeeded = [.. running];
        List<TrackerInstance> copies = [];
        while (succeeded.Find(run => run.StartTreatmentId is { } by && copyIds.Contains(by)) is { } copy)
        {
            succeeded.Remove(copy);
            copies.Add(copy);
            succeeded.AddRange(await repository.GetCompletedByAsync(definition.Id, copy.StartTreatmentId!, ct));
        }
        return ([.. succeeded.OrderByDescending(run => run.StartedAt)], copies);
    }

    private static bool AnyStartedSince(IReadOnlyList<TrackerInstance> running, DateTime startedAt) =>
        running.Any(i => i.StartedAt >= startedAt);

    private static CompletionReason ReasonFor(TrackerDefinition definition, TrackerInstance run, DateTime startedAt) =>
        TrackerSchedule.ReasonForReplacement(definition.LifespanHours, run.StartedAt, startedAt);

    /// <summary>
    /// The reason a person gave for the end of <paramref name="run"/> at <paramref name="endedAt"/>, or null. Nothing
    /// records whether a person chose it, so one that is not the inferred one counts as chosen.
    /// </summary>
    private static CompletionReason? GivenReason(TrackerInstance run, DateTime endedAt) =>
        run.CompletionReason == ReasonFor(run.Definition, run, endedAt) ? null : run.CompletionReason;

    /// <summary>The reason of the ended <paramref name="run"/> when its end moves to <paramref name="endsAt"/>.</summary>
    public static CompletionReason ReasonAt(TrackerInstance run, DateTime endsAt) =>
        (run.CompletedAt is { } endedAt ? GivenReason(run, endedAt) : null) ?? ReasonFor(run.Definition, run, endsAt);

    /// <summary>
    /// Takes back <paramref name="run"/>, which another start of the same change replaced, and ends what it had
    /// replaced where it ended itself, by the same record. A reason a person gave for the end of
    /// <paramref name="run"/> goes to those runs, since theirs is the end that stands. The caller broadcasts.
    /// </summary>
    /// <returns>The runs that end there now, or null when <paramref name="run"/> is running or no longer there.</returns>
    public static Task<List<TrackerInstance>?> WithdrawAsync(
        ITrackerRepository repository, TrackerInstance run, CancellationToken ct) =>
        repository.ExecuteUnderDefinitionLockAsync(
            run.DefinitionId,
            async (tx, token) =>
            {
                if (run is not { CompletedAt: { } endedAt, StartTreatmentId: { } startedBy }
                    || await tx.RevertStartAsync(run.DefinitionId, startedBy, endedAt, token) is not { } revert)
                    return null;

                var given = GivenReason(run, endedAt);
                List<TrackerInstance> ended = [];
                foreach (var replaced in revert.Reopened)
                    if (await tx.CompleteInstanceAsync(
                            replaced.Id,
                            given ?? ReasonFor(replaced.Definition, replaced, endedAt),
                            run.CompletionNotes,
                            run.CompleteTreatmentId,
                            endedAt,
                            token) is { } won)
                        ended.Add(won);
                return ended;
            },
            standsWithoutCheck: ended => ended is null,
            ct);
}

/// <summary>The run a start completes, and the reason inferred for it.</summary>
public sealed record ReplacedRun(TrackerInstance Run, CompletionReason Reason);

/// <summary>
/// The reason a person gave for the end of run <paramref name="InstanceId"/>. It names the run they were
/// asked about, so it is not stored on another that took its place before the start arrived.
/// </summary>
public sealed record ReplacedRunReason(Guid InstanceId, CompletionReason Reason);

/// <summary>How a <see cref="TrackerSuccession.StartAsync"/> call ended.</summary>
public enum TrackerSuccessionOutcome
{
    Started,
    StartedEarlier,
    NewerRunning,
    AlreadyStarted,
    CompletedElsewhere,
    EndedSince,

    /// <summary>Another record of the same change stands for it now.</summary>
    Outranked,

    /// <summary>A copy of the same change started a run since the caller undid what its copies had started.</summary>
    CopyRunning,
}

/// <param name="Outcome">How the call ended.</param>
/// <param name="Started">The new run, when <paramref name="Outcome"/> is Started or StartedEarlier.</param>
/// <param name="Completed">The runs this call completed, which a CompletedElsewhere call keeps.</param>
public sealed record TrackerSuccessionResult(
    TrackerSuccessionOutcome Outcome,
    TrackerInstance? Started,
    IReadOnlyList<TrackerInstance> Completed)
{
    /// <summary>The runs of copies of the same change that this call took back, as they were.</summary>
    public IReadOnlyList<TrackerInstance> TakenBack { get; init; } = [];
}
