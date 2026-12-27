using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Abstractions;

namespace Nocturne.API.Services.Monitoring;

/// <summary>
/// Reads and writes a tenant's trackers. A write is held to the rules a definition keeps
/// (<see cref="TrackerDefinition"/>) and stored, a definition together with its managed alert rules. It is
/// then followed by what a tracker write owes the rest of the system: the realtime broadcast, the
/// device event a start or completion records, and the alert acknowledgement a tracker acknowledgement
/// stands for.
/// </summary>
/// <remarks>
/// Every step after the store runs on <see cref="CancellationToken.None"/>, except the alert
/// acknowledgement: what it follows is committed, and a client that has gone must not leave
/// a run without its event.
/// </remarks>
public interface ITrackerService
{
    /// <summary>The tenant's definitions, all of them or those in <paramref name="category"/>.</summary>
    Task<IReadOnlyList<TrackerDefinition>> GetDefinitionsAsync(TrackerCategory? category, CancellationToken ct);

    Task<TrackerDefinition?> GetDefinitionAsync(Guid id, CancellationToken ct);

    /// <summary>The managed alerts of <paramref name="definitions"/> that are off, and so never sound.</summary>
    Task<TrackerAlertsOff> GetAlertsOffAsync(IReadOnlyList<TrackerDefinition> definitions, CancellationToken ct);

    /// <summary>The running instances, newest first.</summary>
    Task<IReadOnlyList<TrackerInstance>> GetActiveInstancesAsync(CancellationToken ct);

    /// <summary>The most recently completed instances, up to <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<TrackerInstance>> GetInstanceHistoryAsync(int limit, CancellationToken ct);

    /// <summary>The running instances due to end between <paramref name="from"/> and <paramref name="to"/>.</summary>
    Task<IReadOnlyList<TrackerInstance>> GetUpcomingInstancesAsync(DateTime from, DateTime to, CancellationToken ct);

    Task<IReadOnlyList<TrackerPreset>> GetPresetsAsync(CancellationToken ct);

    /// <summary>
    /// Creates the definition <paramref name="draft"/> describes and its managed rules in one transaction,
    /// then broadcasts it.
    /// </summary>
    /// <returns>The stored definition, or the rule the draft breaks, when nothing is stored.</returns>
    Task<TrackerDefinitionResult> CreateDefinitionAsync(TrackerDefinitionDraft draft, string userId, CancellationToken ct);

    /// <summary>
    /// Applies <paramref name="edit"/> to the definition and syncs its managed rules in one transaction, then
    /// broadcasts it, as <see cref="CreateDefinitionAsync"/> does. Posted thresholds replace the stored ones.
    /// A stored threshold that the edit names keeps its rule, whatever its new time, and one it names as new gets
    /// a new rule; an edit that names none has them paired by time.
    /// If the save fails, the tracker and its rules stay as they were, and an open alert of a rule the save
    /// would have deleted is closed and can open again.
    /// </summary>
    /// <returns>Null when there is no such definition; else the stored definition, or the rule the edit breaks, when nothing is stored.</returns>
    Task<TrackerDefinitionResult?> UpdateDefinitionAsync(Guid id, TrackerDefinitionEdit edit, CancellationToken ct);

    /// <summary>
    /// Deletes the definition and its managed rules in one transaction, then broadcasts it. If the delete
    /// fails, the tracker and its rules stay, and an open alert of a rule is closed and can open again.
    /// </summary>
    /// <returns>False when there is no such definition.</returns>
    Task<bool> DeleteDefinitionAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Starts a run of <paramref name="definitionId"/> at <paramref name="startedAt"/>, or now, which
    /// replaces the running one (<see cref="TrackerSuccession"/>), then records the definition's
    /// start event. <paramref name="replaced"/> is the reason a person gave for the end of the
    /// running one, null for the inferred reason.
    /// </summary>
    Task<TrackerStartResult> StartInstanceAsync(
        Guid definitionId,
        string userId,
        string? startNotes,
        string? startTreatmentId,
        DateTime? startedAt,
        DateTime? scheduledAt,
        ReplacedRunReason? replaced,
        CancellationToken ct);

    /// <summary>
    /// The run a start of <paramref name="definitionId"/> at <paramref name="startedAt"/>, or now, would
    /// complete (<see cref="TrackerSuccession.ReplacesAsync"/>).
    /// </summary>
    Task<TrackerReplacementPreview> PreviewReplacementAsync(Guid definitionId, DateTime? startedAt, CancellationToken ct);

    /// <summary>Starts a run now with the preset's definition and notes, as <see cref="StartInstanceAsync"/> does.</summary>
    /// <returns>Null when there is no such preset.</returns>
    Task<TrackerStartResult?> ApplyPresetAsync(
        Guid presetId, string userId, string? overrideNotes, ReplacedRunReason? replaced, CancellationToken ct);

    /// <summary>Completes a running instance, then records the definition's completion event and broadcasts the run.</summary>
    Task<TrackerCompletion> CompleteInstanceAsync(
        Guid id,
        CompletionReason reason,
        string? completionNotes,
        string? completeTreatmentId,
        DateTime? completedAt,
        CancellationToken ct);

    /// <summary>
    /// Corrects which definition a completed run is of, and the notes of any run, then broadcasts the run.
    /// The device events its start and completion recorded are records of their own and are not changed.
    /// </summary>
    Task<TrackerCorrection> CorrectInstanceAsync(Guid id, TrackerRunEdit edit, CancellationToken ct);

    /// <summary>
    /// Records the acknowledgement and snooze on the instance, acknowledges the open excursions of the
    /// definition's managed alert rules so the alert surface agrees, then broadcasts the run.
    /// </summary>
    /// <returns>False when there is no such instance.</returns>
    Task<bool> AcknowledgeInstanceAsync(
        Guid id,
        int snoozeMins,
        string userId,
        AlertAcknowledgementAuthority authority,
        CancellationToken ct);

    /// <summary>Deletes an instance, then broadcasts it as it was.</summary>
    /// <returns>False when there is no such instance.</returns>
    Task<bool> DeleteInstanceAsync(Guid id, CancellationToken ct);

    /// <summary>Stores a preset of <paramref name="definitionId"/>.</summary>
    /// <returns>Null when there is no such definition.</returns>
    Task<TrackerPreset?> CreatePresetAsync(
        string name, Guid definitionId, string? defaultStartNotes, string userId, CancellationToken ct);

    /// <returns>False when there is no such preset.</returns>
    Task<bool> DeletePresetAsync(Guid id, CancellationToken ct);
}

/// <summary>Which managed alerts of some definitions are off.</summary>
/// <param name="ThresholdRules">The rules that deliver a threshold.</param>
/// <param name="LowReservoirOf">The definitions whose low-reservoir rule is off.</param>
public sealed record TrackerAlertsOff(IReadOnlySet<Guid> ThresholdRules, IReadOnlySet<Guid> LowReservoirOf);

/// <summary>How a start ended.</summary>
/// <param name="Definition">The definition started; null when there is none.</param>
/// <param name="Invalid">Why the start was refused, for a start the definition's mode does not allow.</param>
/// <param name="Succession">How the succession ended; null when it did not run.</param>
public sealed record TrackerStartResult(
    TrackerDefinition? Definition,
    string? Invalid = null,
    TrackerSuccessionResult? Succession = null)
{
    public TrackerInstance? Started => Succession?.Started;
}

/// <param name="Definition">The definition asked about; null when there is none.</param>
/// <param name="Replaced">Null when a start would complete no run.</param>
public sealed record TrackerReplacementPreview(TrackerDefinition? Definition, ReplacedRun? Replaced = null);

/// <summary>How a completion ended.</summary>
public enum TrackerCompletionOutcome
{
    Completed,
    NotFound,
    AlreadyCompleted,
}

/// <summary>
/// What a completion came to; <paramref name="Completed"/> is the completed run, when <paramref name="Outcome"/> is
/// Completed.
/// </summary>
public sealed record TrackerCompletion(TrackerCompletionOutcome Outcome, TrackerInstance? Completed = null);

/// <summary>How a correction of a run ended. Only <see cref="Corrected"/> stores anything.</summary>
public enum TrackerCorrectionOutcome
{
    Corrected,
    NotFound,
    DefinitionNotFound,

    /// <summary><see cref="TrackerInstance.CannotMoveTo"/> refuses the definition.</summary>
    CannotMove,

    /// <summary>A running run has no completion to have notes on.</summary>
    NotCompleted,

    /// <summary>The run was completed, reopened or moved since the person read it.</summary>
    ChangedElsewhere,
}

/// <summary>A run's definition and notes as a person set them. Blank notes clear the stored ones.</summary>
/// <param name="DefinitionId">The tracker the run belongs to; another one than the run has moves the run there.</param>
/// <param name="CompletedAt">
/// When the run they read was completed, null for a running one: an edit of the running run knows
/// nothing of the notes its completion has since stored, and would clear them.
/// </param>
/// <param name="StartNotes">The notes on the start of the run.</param>
/// <param name="CompletionNotes">The notes on its completion, which a running run cannot have.</param>
public sealed record TrackerRunEdit(
    Guid DefinitionId, DateTime? CompletedAt, string? StartNotes, string? CompletionNotes);

/// <param name="Outcome">Whether the edit was stored, and if not, why.</param>
/// <param name="Corrected">The run as stored, when <paramref name="Outcome"/> is Corrected.</param>
/// <param name="Invalid">Why the definition was refused, when <paramref name="Outcome"/> is CannotMove.</param>
public sealed record TrackerCorrection(
    TrackerCorrectionOutcome Outcome, TrackerInstance? Corrected = null, string? Invalid = null);

/// <inheritdoc />
public sealed class TrackerService(
    ITrackerRepository repository,
    ITrackerConsumableLock consumableLock,
    ISignalRBroadcastService broadcast,
    ITrackerAlertRuleSyncService ruleSync,
    IAlertRepository alerts,
    ITenantAccessor tenantAccessor,
    IAlertAcknowledgementService acknowledgements,
    TrackerDeviceEventWriter deviceEvents,
    TimeProvider timeProvider,
    ILogger<TrackerService> logger) : ITrackerService
{
    private DateTime UtcNow => timeProvider.GetUtcNow().UtcDateTime;

    /// <inheritdoc />
    public Task<IReadOnlyList<TrackerDefinition>> GetDefinitionsAsync(TrackerCategory? category, CancellationToken ct) =>
        category is { } only
            ? repository.GetDefinitionsByCategoryAsync(only, ct)
            : repository.GetAllDefinitionsAsync(ct);

    /// <inheritdoc />
    public Task<TrackerDefinition?> GetDefinitionAsync(Guid id, CancellationToken ct) =>
        repository.GetDefinitionByIdAsync(id, ct);

    /// <inheritdoc />
    public async Task<TrackerAlertsOff> GetAlertsOffAsync(
        IReadOnlyList<TrackerDefinition> definitions, CancellationToken ct)
    {
        if (definitions.Count == 0)
            return new TrackerAlertsOff(new HashSet<Guid>(), new HashSet<Guid>());

        var off = (await alerts.GetRulesAsync(ct)).Where(r => !r.IsEnabled && r.ManagedBy is not null).ToLookup(r => r.ManagedBy);
        var thresholdRules = new HashSet<Guid>();
        var lowReservoirOf = new HashSet<Guid>();
        foreach (var definition in definitions)
        {
            var rules = off[TrackerAlertRuleSyncService.ManagedByTag(definition.Id)].ToList();
            thresholdRules.UnionWith(definition.NotificationThresholds
                .Select(t => t.AlertRuleId).OfType<Guid>()
                .Intersect(rules.Select(r => r.Rule.Id)));
            if (TrackerAlertRuleSyncService.Unlinked(definition, rules).Reservoir.Count > 0)
                lowReservoirOf.Add(definition.Id);
        }

        return new TrackerAlertsOff(thresholdRules, lowReservoirOf);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<TrackerInstance>> GetActiveInstancesAsync(CancellationToken ct) =>
        repository.GetActiveInstancesAsync(ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<TrackerInstance>> GetInstanceHistoryAsync(int limit, CancellationToken ct) =>
        repository.GetCompletedInstancesAsync(limit, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<TrackerInstance>> GetUpcomingInstancesAsync(DateTime from, DateTime to, CancellationToken ct) =>
        repository.GetUpcomingInstancesAsync(from, to, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<TrackerPreset>> GetPresetsAsync(CancellationToken ct) =>
        repository.GetPresetsAsync(ct);

    /// <inheritdoc />
    public async Task<TrackerDefinitionResult> CreateDefinitionAsync(
        TrackerDefinitionDraft draft, string userId, CancellationToken ct)
    {
        var result = TrackerDefinition.Create(draft, userId, UtcNow);
        if (result.Definition is not { } definition)
            return result;

        var saved = await SaveWithRulesAsync(
            async (tx, _, token) => (new TrackerDefinitionResult(await tx.CreateDefinitionAsync(definition, token)), false), ct);

        logger.LogInformation("Tracker definition {Id} created by {CreatedBy}", saved!.Definition!.Id, userId);
        return saved;
    }

    /// <inheritdoc />
    public Task<TrackerDefinitionResult?> UpdateDefinitionAsync(
        Guid id, TrackerDefinitionEdit edit, CancellationToken ct) =>
        SaveWithRulesAsync(
            async (tx, unit, token) =>
            {
                if (await tx.GetDefinitionByIdAsync(id, token) is not { } existing)
                    return (null, false);

                var result = existing.Revise(edit);
                if (result.Definition is not { } revised)
                    return (result, false);

                await ruleSync.ReleaseUnaskedOffRulesAsync(unit, existing, token);
                if (edit.NotificationThresholds is not null)
                    await tx.UpdateNotificationThresholdsAsync(id, revised.NotificationThresholds, token);
                var updated = new TrackerDefinitionResult(
                    await tx.UpdateDefinitionAsync(revised, token)
                    ?? throw new InvalidOperationException($"Tracker definition {id} was deleted while it was updated"));

                // A named threshold with no rule was replaced by another save since the person read it, or lost
                // its rule, so what stays is not known for certain.
                var namesEachRule = edit.NamesThresholds
                    && revised.NotificationThresholds.All(t => t.Id == Guid.Empty || t.AlertRuleId is not null);
                return (updated, !namesEachRule);
            },
            ct);

    /// <summary>
    /// Runs <paramref name="write"/> and the sync of the managed rules of the definition it stored in one
    /// transaction, then has the rules evaluated and broadcasts the definition. A write that stored none
    /// ends there. It also says whether the sync pairs the thresholds that have no rule
    /// (<see cref="ITrackerAlertRuleSyncService.SyncRulesAsync"/>). The rules are synced on every write: lifespan, mode and name shift their conditions
    /// even when the thresholds did not change.
    /// </summary>
    private async Task<TrackerDefinitionResult?> SaveWithRulesAsync(
        Func<ITrackerRepository, DbUnitOfWork, CancellationToken, Task<(TrackerDefinitionResult? Result, bool Adopt)>> write, CancellationToken ct)
    {
        var (result, rules) = await consumableLock.ExecuteAsync<(TrackerDefinitionResult?, TrackerRuleChanges?)>(
            async (tx, unit, token) =>
            {
                await ruleSync.LockRulesAsync(unit, token);
                var (written, adopt) = await write(tx, unit, token);
                return written?.Definition is { } stored
                    ? (written, await ruleSync.SyncRulesAsync(unit, stored.Id, adopt, token))
                    : (written, null);
            },
            standsWithoutCheck: attempt => attempt.Item2 is null,
            ct);
        if (rules is null)
            return result;

        await ruleSync.FinishAsync(rules, CancellationToken.None);
        await broadcast.BroadcastTrackerDefinitionUpdateAsync(result!.Definition!.Id);
        return result;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteDefinitionAsync(Guid id, CancellationToken ct)
    {
        var rules = await consumableLock.ExecuteAsync(
            async (tx, unit, token) =>
            {
                if (await tx.GetDefinitionByIdAsync(id, token) is null)
                    return null;

                var deleted = await ruleSync.DeleteRulesAsync(unit, id, token);
                await tx.DeleteDefinitionAsync(id, token);
                return deleted;
            },
            standsWithoutCheck: attempt => attempt is null,
            ct);
        if (rules is null)
            return false;

        await broadcast.BroadcastTrackerDefinitionUpdateAsync(id);
        await ruleSync.FinishAsync(rules, CancellationToken.None);

        logger.LogInformation("Deleted tracker definition {Id}", id);
        return true;
    }

    /// <inheritdoc />
    public async Task<TrackerStartResult> StartInstanceAsync(
        Guid definitionId,
        string userId,
        string? startNotes,
        string? startTreatmentId,
        DateTime? startedAt,
        DateTime? scheduledAt,
        ReplacedRunReason? replaced,
        CancellationToken ct)
    {
        if (await repository.GetDefinitionByIdAsync(definitionId, ct) is not { } definition)
            return new TrackerStartResult(null);

        if (definition.CannotStart(scheduledAt) is { } invalid)
            return new TrackerStartResult(definition, invalid);

        var succession = await StartSuccessorAsync(
            definition, userId, startNotes, startTreatmentId, startedAt ?? UtcNow, scheduledAt, replaced, ct);
        if (succession.Started is { } instance)
            logger.LogInformation(
                "Started tracker instance {Id} for definition {DefinitionId}", instance.Id, definitionId);
        return new TrackerStartResult(definition, Succession: succession);
    }

    /// <inheritdoc />
    public async Task<TrackerReplacementPreview> PreviewReplacementAsync(
        Guid definitionId, DateTime? startedAt, CancellationToken ct)
    {
        if (await repository.GetDefinitionByIdAsync(definitionId, ct) is not { } definition)
            return new TrackerReplacementPreview(null);

        var at = startedAt ?? UtcNow;
        return new TrackerReplacementPreview(
            definition,
            await TrackerSuccession.ReplacesAsync(repository, definition, at, StartEvent(definition, at), ct));
    }

    /// <summary>The device event a start of <paramref name="definition"/> at <paramref name="startedAt"/> records, or null.</summary>
    private static DeviceEvent? StartEvent(TrackerDefinition definition, DateTime startedAt) =>
        TrackerDeviceEventWriter.Describe(definition.StartEventType, startedAt, notes: null, syncIdentifier: null);

    /// <inheritdoc />
    public async Task<TrackerStartResult?> ApplyPresetAsync(
        Guid presetId, string userId, string? overrideNotes, ReplacedRunReason? replaced, CancellationToken ct)
    {
        if (await repository.GetPresetByIdAsync(presetId, ct) is not { Definition: { } definition } preset)
            return null;

        var succession = await StartSuccessorAsync(
            definition, userId, overrideNotes ?? preset.DefaultStartNotes, startTreatmentId: null, UtcNow, scheduledAt: null, replaced, ct);
        if (succession.Started is { } instance)
            logger.LogInformation(
                "Applied preset {PresetId}, created instance {InstanceId}", presetId, instance.Id);
        return new TrackerStartResult(definition, Succession: succession);
    }

    /// <summary>
    /// Whether a running run is the Event start named by <paramref name="startTreatmentId"/>, the start time
    /// <see cref="TrackerSuccession.StartAsync"/> hands it and <paramref name="scheduledAt"/>, which it
    /// compares at the precision the store keeps (<see cref="NocturneDbContext.AtStoredPrecision"/>).
    /// </summary>
    internal static Func<IReadOnlyList<TrackerInstance>, DateTime, bool> IsSameEventStart(
        string? startTreatmentId, DateTime? scheduledAt)
    {
        var booked = scheduledAt is { } at ? NocturneDbContext.AtStoredPrecision(at) : (DateTime?)null;
        return (running, startedAt) => running.Any(i =>
            i.StartTreatmentId == startTreatmentId && i.StartedAt == startedAt && i.ScheduledAt == booked);
    }

    /// <summary>
    /// A manual start replaces the running instance, as a device-event start does; see
    /// <see cref="TrackerSuccession"/>. A started run records the definition's start event
    /// (<see cref="TrackerDeviceEventWriter"/>). A start of an Event definition is the same start as a
    /// running run with the same start treatment, start time and scheduled time, and starts nothing
    /// again; two starts that differ in any of the three both start.
    /// </summary>
    private async Task<TrackerSuccessionResult> StartSuccessorAsync(
        TrackerDefinition definition,
        string userId,
        string? startNotes,
        string? startTreatmentId,
        DateTime startedAt,
        DateTime? scheduledAt,
        ReplacedRunReason? replaced,
        CancellationToken ct)
    {
        return await TrackerSuccession.StartAsync(
            repository,
            broadcast,
            timeProvider,
            logger,
            definition,
            startedAt,
            completionNotes: null,
            completeTreatmentId: null,
            (tx, copysNotes, token) => tx.StartInstanceAsync(
                definition.Id,
                userId,
                string.IsNullOrWhiteSpace(startNotes) ? copysNotes ?? startNotes : startNotes,
                startTreatmentId,
                startedAt,
                scheduledAt,
                token
            ),
            ct,
            alreadyStarted: definition.Mode == TrackerMode.Event ? IsSameEventStart(startTreatmentId, scheduledAt) : null,
            afterCommit: async succession =>
            {
                var started = succession.Started!;
                var written = await deviceEvents.WriteAsync(
                    definition.StartEventType,
                    started.StartedAt,
                    started.StartNotes,
                    TrackerDeviceEventWriter.StartKey(started.Id),
                    CancellationToken.None);
                return written is { } id ? await WithdrawCopiesRunsAsync(definition, succession, id) : succession;
            },
            replaced: replaced,
            records: StartEvent(definition, startedAt)
        );
    }

    /// <summary>
    /// Takes back the runs <paramref name="succession"/> completed that a copy of the same change had started: a
    /// change advances a tracker once, and the run a person started by hand is the one that stays, also when the copy
    /// outranks the start's own event <paramref name="startEventId"/> (<see cref="TrackerTriggerService"/>). The run the
    /// copy had replaced then ends at the start instead.
    /// </summary>
    /// <remarks>
    /// It comes after the start, since which events describe the same change is known only once the start's event is
    /// stored. A failure leaves the copy's run in the history, and the start stands.
    /// </remarks>
    /// <returns><paramref name="succession"/> with the runs that end at the start.</returns>
    private async Task<TrackerSuccessionResult> WithdrawCopiesRunsAsync(
        TrackerDefinition definition, TrackerSuccessionResult succession, Guid startEventId)
    {
        if (definition.Mode != TrackerMode.Duration || succession.Completed.All(run => run.StartTreatmentId is null))
            return succession;

        try
        {
            var copies = (await repository.GetDeviceEventGroupAsync(startEventId, CancellationToken.None))
                .Select(id => id.ToString()).ToHashSet();
            var completed = new List<TrackerInstance>();
            string? copysNotes = null;
            foreach (var run in succession.Completed)
            {
                if (run.StartTreatmentId is not { } startedBy || !copies.Contains(startedBy)
                    || await TrackerSuccession.WithdrawAsync(repository, run, CancellationToken.None) is not { } endedInstead)
                {
                    completed.Add(run);
                    continue;
                }

                logger.LogInformation(
                    "Withdrew tracker instance {Id} of definition {DefinitionId}: a manual start stands for its change",
                    run.Id, definition.Id);
                await broadcast.BroadcastTrackerUpdateAsync(
                    TrackerRealtimeAction.Delete, TrackerInstanceDto.From(run, UtcNow));
                completed.AddRange(endedInstead);
                copysNotes ??= run.StartNotes;
            }

            succession = succession with { Completed = completed };
            return copysNotes is not null && string.IsNullOrWhiteSpace(succession.Started!.StartNotes)
                && await repository.ExecuteUnderDefinitionLockAsync(
                    definition.Id,
                    (tx, token) => tx.CorrectInstanceAsync(
                        succession.Started.Id, definition.Id, null, definition.Id, copysNotes, null, token),
                    standsWithoutCheck: attempt => attempt is null,
                    CancellationToken.None) is { } noted
                ? succession with { Started = noted }
                : succession;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The runs a copy of start event {StartEventId} began were not withdrawn", startEventId);
            return succession;
        }
    }

    /// <inheritdoc />
    public async Task<TrackerCompletion> CompleteInstanceAsync(
        Guid id,
        CompletionReason reason,
        string? completionNotes,
        string? completeTreatmentId,
        DateTime? completedAt,
        CancellationToken ct)
    {
        if (await repository.GetInstanceByIdAsync(id, ct) is not { } existing)
            return new TrackerCompletion(TrackerCompletionOutcome.NotFound);
        if (existing.CompletedAt != null)
            return new TrackerCompletion(TrackerCompletionOutcome.AlreadyCompleted);

        var completed = await repository.CompleteInstanceAsync(
            id, reason, completionNotes, completeTreatmentId, completedAt, ct);
        if (completed is null)
            return new TrackerCompletion(TrackerCompletionOutcome.AlreadyCompleted);

        if (completed.CompletedAt is { } at)
            await deviceEvents.WriteAsync(
                existing.Definition.CompletionEventType,
                at,
                completed.CompletionNotes,
                $"{completed.Id}:completion",
                CancellationToken.None);

        logger.LogInformation("Completed tracker instance {Id} with reason {Reason}", id, reason);

        await broadcast.BroadcastTrackerUpdateAsync(TrackerRealtimeAction.Complete, TrackerInstanceDto.From(completed, UtcNow));
        return new TrackerCompletion(TrackerCompletionOutcome.Completed, completed);
    }

    /// <inheritdoc />
    /// <remarks>Holds the lock of the run's definition, under which a deleted event reopens a run.</remarks>
    public async Task<TrackerCorrection> CorrectInstanceAsync(Guid id, TrackerRunEdit edit, CancellationToken ct)
    {
        if (await repository.GetInstanceByIdAsync(id, ct) is not { } existing)
            return new TrackerCorrection(TrackerCorrectionOutcome.NotFound);
        if (await repository.GetDefinitionByIdAsync(edit.DefinitionId, ct) is not { } definition)
            return new TrackerCorrection(TrackerCorrectionOutcome.DefinitionNotFound);
        if (existing.CompletedAt != edit.CompletedAt)
            return new TrackerCorrection(TrackerCorrectionOutcome.ChangedElsewhere);
        if (existing.CannotMoveTo(definition) is { } invalid)
            return new TrackerCorrection(TrackerCorrectionOutcome.CannotMove, Invalid: invalid);
        if (existing.IsActive && !string.IsNullOrWhiteSpace(edit.CompletionNotes))
            return new TrackerCorrection(TrackerCorrectionOutcome.NotCompleted);

        var corrected = await repository.ExecuteUnderDefinitionLockAsync(
            existing.DefinitionId,
            (tx, token) => tx.CorrectInstanceAsync(
                id,
                existing.DefinitionId,
                existing.CompletedAt,
                definition.Id,
                NullIfBlank(edit.StartNotes),
                NullIfBlank(edit.CompletionNotes),
                token),
            standsWithoutCheck: attempt => attempt is null,
            ct);
        if (corrected is null)
            return new TrackerCorrection(TrackerCorrectionOutcome.ChangedElsewhere);

        logger.LogInformation("Corrected tracker instance {Id}, now of definition {DefinitionId}", id, definition.Id);
        await broadcast.BroadcastTrackerUpdateAsync(TrackerRealtimeAction.Update, TrackerInstanceDto.From(corrected, UtcNow));
        return new TrackerCorrection(TrackerCorrectionOutcome.Corrected, corrected);

        static string? NullIfBlank(string? notes) => string.IsNullOrWhiteSpace(notes) ? null : notes;
    }

    /// <inheritdoc />
    public async Task<bool> AcknowledgeInstanceAsync(
        Guid id,
        int snoozeMins,
        string userId,
        AlertAcknowledgementAuthority authority,
        CancellationToken ct)
    {
        if (await repository.GetInstanceByIdAsync(id, ct) is not { } existing)
            return false;

        await repository.AckInstanceAsync(id, snoozeMins, ct);

        var excursions = await alerts.GetOpenExcursionIdsAsync(
            TrackerAlertRuleSyncService.ManagedByTag(existing.DefinitionId), ct);
        foreach (var excursionId in excursions)
            await acknowledgements.AcknowledgeExcursionAsync(
                tenantAccessor.TenantId, excursionId, userId, authority, broadcast: true, ct);

        if (await repository.GetInstanceByIdAsync(id, ct) is { } updated)
            await broadcast.BroadcastTrackerUpdateAsync(TrackerRealtimeAction.Ack, TrackerInstanceDto.From(updated, UtcNow));

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteInstanceAsync(Guid id, CancellationToken ct)
    {
        if (await repository.GetInstanceByIdAsync(id, ct) is not { } existing)
            return false;

        var dto = TrackerInstanceDto.From(existing, UtcNow);
        await repository.DeleteInstanceAsync(id, ct);
        await broadcast.BroadcastTrackerUpdateAsync(TrackerRealtimeAction.Delete, dto);
        return true;
    }

    /// <inheritdoc />
    public async Task<TrackerPreset?> CreatePresetAsync(
        string name, Guid definitionId, string? defaultStartNotes, string userId, CancellationToken ct)
    {
        if (await repository.GetDefinitionByIdAsync(definitionId, ct) is null)
            return null;

        var created = await repository.CreatePresetAsync(
            new TrackerPreset
            {
                CreatedBy = userId,
                Name = name,
                DefinitionId = definitionId,
                DefaultStartNotes = defaultStartNotes,
            },
            ct);

        logger.LogInformation("Tracker preset {Id} created by {CreatedBy}", created.Id, userId);
        return created;
    }

    /// <inheritdoc />
    public async Task<bool> DeletePresetAsync(Guid id, CancellationToken ct)
    {
        if (await repository.GetPresetByIdAsync(id, ct) is null)
            return false;

        await repository.DeletePresetAsync(id, ct);
        return true;
    }
}
