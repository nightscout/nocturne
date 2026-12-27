using System.Text.Json;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Monitoring;

/// <summary>
/// Synthesises one managed alert rule per tracker notification threshold so tracker
/// notifications ride the alert engine's full pipeline (channels, DND, acknowledgement,
/// device actuation, replay) instead of the removed client-poll path.
/// </summary>
public interface ITrackerAlertRuleSyncService
{
    /// <summary>
    /// Reconciles the managed alert rules for <paramref name="definitionId"/> against its
    /// current notification thresholds: creates rules for new thresholds, overwrites the
    /// sync-owned fields (name, description, condition, severity, scope class) on existing
    /// ones, and deletes rules whose threshold is gone, as <see cref="DeleteRulesAsync"/> does. User-editable fields (channels,
    /// client configuration, enabled state, DND opt-out, sort order) survive re-syncs.
    /// </summary>
    /// <remarks>
    /// Runs in a transaction of its own, for a definition that is stored already. A writer that stores
    /// the definition uses <see cref="SyncRulesAsync"/>, so the rules commit with it.
    /// </remarks>
    Task SyncDefinitionAsync(Guid definitionId, CancellationToken ct = default);

    /// <summary>
    /// Takes the tenant's relation lock on <paramref name="unit"/> to its commit. A writer that changes a
    /// stored definition or its thresholds in the transaction of <see cref="SyncRulesAsync"/> calls it
    /// first: a sync and a delete take the lock before the definition's rows, and the other order can deadlock.
    /// </summary>
    Task LockRulesAsync(DbUnitOfWork unit, CancellationToken ct = default);

    /// <summary>
    /// <see cref="SyncDefinitionAsync"/> on the caller's <paramref name="unit"/> and inside its transaction,
    /// so the rules commit with the definition the caller wrote there, or neither does. The caller passes
    /// the result to <see cref="FinishAsync"/> once it commits.
    /// </summary>
    /// <param name="unit">The caller's unit, inside its transaction.</param>
    /// <param name="definitionId">The definition whose rules are synced.</param>
    /// <param name="adopt">
    /// Whether a threshold linked to no rule takes over one that no threshold is linked to. False when the caller
    /// linked each threshold that stays, so that a new one always gets a new rule, which is on.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    Task<TrackerRuleChanges> SyncRulesAsync(
        DbUnitOfWork unit, Guid definitionId, bool adopt = true, CancellationToken ct = default);

    /// <summary>
    /// Releases the managed rules of <paramref name="stored"/> that are off and that it does not ask for, so that
    /// a threshold or level added to it now gets a rule that works. A writer that edits a stored definition calls
    /// it after <see cref="LockRulesAsync"/> and before its writes: once the thresholds are replaced, such a rule
    /// looks like the one a person turned off for a threshold that stays, which keeps it.
    /// </summary>
    Task ReleaseUnaskedOffRulesAsync(DbUnitOfWork unit, TrackerDefinition stored, CancellationToken ct = default);

    /// <summary>
    /// Creates the managed alert rules of <paramref name="definitionId"/>, a definition that has
    /// none yet, on the caller's <paramref name="unit"/> and inside its transaction, so the rules
    /// commit with the definition. Having no rules, it retires none, so nothing is closed
    /// before the caller commits. The caller has them evaluated once it commits
    /// (<see cref="AlertRuleRearm.Committed"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">The definition already has managed rules.</exception>
    Task CreateRulesAsync(DbUnitOfWork unit, Guid definitionId, CancellationToken ct = default);

    /// <summary>
    /// Deletes the managed alert rules of <paramref name="definitionId"/> on the caller's
    /// <paramref name="unit"/> and inside its transaction, so the rules go with the definition or stay
    /// with it: once the definition is gone, no person can delete them. A rule that another rule names is
    /// turned off instead, and is then no longer managed, so a person can delete it or turn it on again.
    /// The caller calls it before it deletes the definition, since a sync takes the relation lock first
    /// and the definition's rows after it, and passes the result to <see cref="FinishAsync"/> once
    /// it commits.
    /// </summary>
    Task<TrackerRuleChanges> DeleteRulesAsync(DbUnitOfWork unit, Guid definitionId, CancellationToken ct = default);

    /// <summary>
    /// Does what a committed <see cref="SyncRulesAsync"/> or <see cref="DeleteRulesAsync"/> owes: has the
    /// saved rules evaluated, and closes the alerts of the rules it turned off instead of deleting.
    /// </summary>
    Task FinishAsync(TrackerRuleChanges changes, CancellationToken ct = default);

    /// <summary>
    /// <see cref="DeleteRulesAsync"/> in a transaction of its own, for the rules of a definition that is
    /// gone already (<see cref="GetDeletedDefinitionsWithRulesAsync"/>).
    /// </summary>
    Task DeleteRulesForDefinitionAsync(Guid definitionId, CancellationToken ct = default);

    /// <summary>
    /// The stored definitions that ask for an alert no managed rule gives, or have a managed rule they do not
    /// ask for: what a lost rule leaves, and what a save left that stored the definition without its rules.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetDefinitionsOutOfStepAsync(CancellationToken ct = default);

    /// <summary>
    /// The definitions that are gone and still have managed rules, which a delete that stopped halfway left.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetDeletedDefinitionsWithRulesAsync(CancellationToken ct = default);
}

/// <summary>
/// What <see cref="ITrackerAlertRuleSyncService.SyncRulesAsync"/> or
/// <see cref="ITrackerAlertRuleSyncService.DeleteRulesAsync"/> did to a definition's rules.
/// </summary>
/// <param name="TenantId">The tenant of the unit they were on.</param>
/// <param name="Disabled">The rules turned off, whose alerts are closed after the commit.</param>
/// <param name="Deleted">How many rules were deleted.</param>
public sealed record TrackerRuleChanges(Guid TenantId, IReadOnlyList<Guid> Disabled, int Deleted);

/// <inheritdoc />
public sealed class TrackerAlertRuleSyncService : ITrackerAlertRuleSyncService
{
    private readonly INocturneDbContextFactory _contextFactory;
    private readonly IRuleScopeClassifier _scopeClassifier;
    private readonly IAlertReferenceService _referenceService;
    private readonly AlertRuleRearm _rearm;
    private readonly AlertRuleRetirement _retirement;
    private readonly TimeProvider _time;
    private readonly ILogger<TrackerAlertRuleSyncService> _logger;
    private readonly IAccountLinkRoute _linkRoute;

    /// <summary>Initialises a new <see cref="TrackerAlertRuleSyncService"/>.</summary>
    public TrackerAlertRuleSyncService(
        INocturneDbContextFactory contextFactory,
        IRuleScopeClassifier scopeClassifier,
        IAlertReferenceService referenceService,
        AlertRuleRearm rearm,
        AlertRuleRetirement retirement,
        TimeProvider timeProvider,
        ILogger<TrackerAlertRuleSyncService> logger,
        IAccountLinkRoute linkRoute)
    {
        _contextFactory = contextFactory;
        _scopeClassifier = scopeClassifier;
        _referenceService = referenceService;
        _rearm = rearm;
        _retirement = retirement;
        _time = timeProvider;
        _logger = logger;
        _linkRoute = linkRoute;
    }

    /// <summary>The <see cref="AlertRuleRecord.ManagedBy"/> tag for a tracker definition's rules.</summary>
    public static string ManagedByTag(Guid definitionId) => $"{ManagedByPrefix}{definitionId}";

    private const string ManagedByPrefix = "tracker:";

    /// <inheritdoc />
    public async Task SyncDefinitionAsync(Guid definitionId, CancellationToken ct = default)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(_contextFactory, ct);
        var changes = await unit.CommitAsync(token => SyncRulesAsync(unit, definitionId, ct: token), ct: ct);
        await FinishAsync(changes, CancellationToken.None);
    }

    /// <inheritdoc />
    public Task LockRulesAsync(DbUnitOfWork unit, CancellationToken ct = default) =>
        new AlertRuleRepository(unit, _time).LockRelationsAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    /// Runs under the tenant's relation lock (<see cref="AlertRuleRepository.LockRelationsAsync"/>),
    /// taken before the managed rules are read, as the rule editor and the setup hub take it: an
    /// owner's save waits for the sync or the sync for it, so a stand-in or review reason the sync
    /// keeps is judged on the value it writes over.
    /// </remarks>
    public async Task<TrackerRuleChanges> SyncRulesAsync(
        DbUnitOfWork unit, Guid definitionId, bool adopt = true, CancellationToken ct = default)
    {
        await LockRulesAsync(unit, ct);
        return await SyncAsync(unit, definitionId, adopt, ct);
    }

    /// <inheritdoc />
    public async Task CreateRulesAsync(DbUnitOfWork unit, Guid definitionId, CancellationToken ct = default)
    {
        var tag = ManagedByTag(definitionId);
        var rules = new AlertRuleRepository(unit, _time);
        await rules.LockRelationsAsync(ct);
        if ((await rules.GetManagedRulesAsync(tag, ct)).Count > 0)
            throw new InvalidOperationException($"Tracker definition {definitionId} already has managed rules");

        await SyncAsync(unit, definitionId, adopt: false, ct);
    }

    /// <summary>
    /// Syncs the definition's managed rules on <paramref name="unit"/>, whose transaction holds the
    /// relation lock.
    /// </summary>
    private async Task<TrackerRuleChanges> SyncAsync(DbUnitOfWork unit, Guid definitionId, bool adopt, CancellationToken ct)
    {
        var tenantId = unit.Context.TenantId;
        var trackers = new TrackerRepository(unit, _time);

        var definition = await trackers.GetDefinitionByIdAsync(definitionId, ct);
        if (definition is null)
        {
            _logger.LogWarning("Tracker definition {DefinitionId} not found; skipping rule sync", definitionId);
            return new TrackerRuleChanges(tenantId, [], 0);
        }

        var tag = ManagedByTag(definitionId);
        var rules = new AlertRuleRepository(unit, _time);
        var managedRules = await rules.GetManagedRulesAsync(tag, ct);
        if (managedRules.Count == 0
            && definition.NotificationThresholds.Count == 0
            && !WantsReservoirRule(definition))
            return new TrackerRuleChanges(tenantId, [], 0);

        var recipient = await InAppRecipientOfAsync(new TenantMembershipRepository(unit, _linkRoute), tenantId, definition, _time.GetUtcNow().UtcDateTime, ct);

        // The rule each threshold is delivered by, staged on the unit as it is decided.
        var ruleOf = definition.NotificationThresholds.ToDictionary(t => t.Id, t => t.AlertRuleId);
        async Task LinkAsync(TrackerNotificationThreshold threshold, Guid ruleId)
        {
            ruleOf[threshold.Id] = ruleId;
            await trackers.LinkThresholdRuleAsync(threshold.Id, ruleId, ct);
        }

        // A client that does not name the thresholds it keeps replaces the whole list, which
        // clears the AlertRuleId links. Adopt orphaned managed rules so a threshold keeps
        // its rule — and with it the user's channel edits and the rule's open excursion
        // (deleting a rule cascade-deletes its excursions, which would re-dispatch an
        // already-acknowledged alert on the next sweep):
        //   1. exact baked-minutes match (unchanged thresholds),
        //   2. positional pairing of the remainder by ascending minutes (an edited-hours
        //      threshold reclaims the rule whose old minutes it displaced).
        var pending = definition.NotificationThresholds
            .OrderBy(t => t.DisplayOrder)
            .Select(t => (Threshold: t, Minutes: TrackerSchedule.OffsetMinutes(definition.Mode, definition.LifespanHours, t.Hours)))
            .ToList();
        var claimedRuleIds = pending
            .Where(p => p.Threshold.AlertRuleId is not null)
            .Select(p => p.Threshold.AlertRuleId!.Value)
            .ToHashSet();
        var adoptable = managedRules.Values
            .Where(r => adopt && !claimedRuleIds.Contains(r.Rule.Id))
            .Select(r => (Rule: r, Minutes: RuleMinutes(r)))
            .Where(r => r.Minutes is not null)
            .OrderBy(r => r.Minutes)
            .ToList();

        foreach (var (threshold, minutes) in pending)
        {
            if (ruleOf[threshold.Id] is not null || minutes is null) continue;
            var index = adoptable.FindIndex(a => a.Minutes == minutes);
            if (index < 0) continue;
            await LinkAsync(threshold, adoptable[index].Rule.Rule.Id);
            adoptable.RemoveAt(index);
        }
        foreach (var (threshold, minutes) in pending.OrderBy(p => p.Minutes))
        {
            if (ruleOf[threshold.Id] is not null || minutes is null) continue;
            if (adoptable.Count == 0) break;
            await LinkAsync(threshold, adoptable[0].Rule.Rule.Id);
            adoptable.RemoveAt(0);
        }

        var keptRuleIds = new HashSet<Guid>();
        var changed = new List<Guid>();
        var disabled = new List<Guid>();
        foreach (var (threshold, minutes) in pending)
        {
            if (minutes is null)
            {
                // A negative threshold without a lifespan can never fire. Leave any previously
                // synced rule in place untouched.
                if (ruleOf[threshold.Id] is { } existingId) keptRuleIds.Add(existingId);
                continue;
            }

            var conditionParams = ConditionSchema.Stamp(JsonSerializer.Serialize(new
            {
                tracker_definition_id = definitionId,
                @operator = ">=",
                minutes = minutes.Value,
            }));

            var name = ColumnText.Fit($"{definition.Name}: {ThresholdLabel(definition, threshold)}", ColumnLengths.AlertRule.Name);
            var severity = MapSeverity(threshold.Urgency);
            var scopeClass = _scopeClassifier.Classify(AlertConditionType.TrackerAge, conditionParams);

            var written = false;
            if (ruleOf[threshold.Id] is { } ruleId && managedRules.TryGetValue(ruleId, out var rule))
            {
                var same = rule.Rule.ConditionType == AlertConditionType.TrackerAge
                    && ConditionTreeEquality.Same(rule.Rule.ConditionParams, conditionParams);
                written = await rules.SetManagedFieldsAsync(ruleId, (AlertRuleWrite.Of(rule) with
                {
                    Name = name,
                    Description = threshold.Description,
                    ConditionType = AlertConditionType.TrackerAge,
                    ConditionParams = same ? rule.Rule.ConditionParams : conditionParams,
                    ScopeClass = scopeClass,
                    Severity = severity,
                }).ManagedFields(), ct);
                if (written)
                {
                    if (!same)
                        changed.Add(ruleId);
                    keptRuleIds.Add(ruleId);
                }
            }

            if (!written)
            {
                var createdId = await rules.CreateAsync(
                    ManagedRule(name, threshold.Description, AlertConditionType.TrackerAge, conditionParams, scopeClass, severity, tag, recipient),
                    ct);
                await LinkAsync(threshold, createdId);
                keptRuleIds.Add(createdId);
                changed.Add(createdId);
            }
        }

        await SyncReservoirLevelRuleAsync(rules, definition, recipient, tag, managedRules, keptRuleIds, changed, ct);

        var orphaned = managedRules.Values.Where(r => !keptRuleIds.Contains(r.Rule.Id)).ToList();
        var deleted = new List<Guid>();
        await RemoveOrReleaseAsync(rules, orphaned, disabled, deleted, ct);

        // AlertRuleRetirement's remarks: a delete closes before the save that removes the rule.
        if (deleted.Count > 0)
            await _retirement.CloseAsync(deleted, tenantId, ct);

        await _rearm.SaveAndClearAsync(unit, [.. changed, .. disabled], ct);

        _logger.LogInformation(
            "Synced {ThresholdCount} threshold(s) to managed alert rules for tracker definition {DefinitionId} ({Orphaned} removed)",
            definition.NotificationThresholds.Count, definitionId, deleted.Count);
        return new TrackerRuleChanges(tenantId, disabled, deleted.Count);
    }

    /// <inheritdoc />
    /// <remarks>Runs under the relation lock, as <see cref="SyncRulesAsync"/> does.</remarks>
    public async Task<TrackerRuleChanges> DeleteRulesAsync(DbUnitOfWork unit, Guid definitionId, CancellationToken ct = default)
    {
        var rules = new AlertRuleRepository(unit, _time);
        await rules.LockRelationsAsync(ct);
        var managed = (await rules.GetManagedRulesAsync(ManagedByTag(definitionId), ct)).Values.ToList();
        if (managed.Count == 0)
            return new TrackerRuleChanges(unit.Context.TenantId, [], 0);

        var disabled = new List<Guid>();
        var deleted = new List<Guid>();
        await RemoveOrReleaseAsync(rules, managed, disabled, deleted, ct);
        // AlertRuleRetirement's remarks: a delete closes before the save that removes the rule.
        if (deleted.Count > 0)
            await _retirement.CloseAsync(deleted, unit.Context.TenantId, ct);
        await _rearm.SaveAndClearAsync(unit, disabled, ct);

        _logger.LogInformation(
            "Deleting {Count} managed alert rule(s) of tracker definition {DefinitionId}", deleted.Count, definitionId);
        return new TrackerRuleChanges(unit.Context.TenantId, disabled, deleted.Count);
    }

    /// <inheritdoc />
    public async Task FinishAsync(TrackerRuleChanges changes, CancellationToken ct = default)
    {
        _rearm.Committed();
        if (changes.Disabled.Count > 0)
            await _retirement.CloseDisabledAsync(changes.Disabled, changes.TenantId, ct);
    }

    /// <inheritdoc />
    public async Task DeleteRulesForDefinitionAsync(Guid definitionId, CancellationToken ct = default)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(_contextFactory, ct);
        var deleted = await unit.CommitAsync(token => DeleteRulesAsync(unit, definitionId, token), ct: ct);
        await FinishAsync(deleted, CancellationToken.None);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Compares which rules exist, not what they say: a person can edit a managed rule, and a tracker that has
    /// every rule it asks for is left to the next save. An unlinked rule counts as the reservoir rule whatever
    /// its condition is now, unless that is a tracker age, which is what a removed threshold leaves. A rule
    /// another rule names is not counted: a sync would turn it off, and it can be one that a person turned on.
    /// </remarks>
    public async Task<IReadOnlyList<Guid>> GetDefinitionsOutOfStepAsync(CancellationToken ct = default)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(_contextFactory, ct);
        var rules = new AlertRuleRepository(unit, _time);
        var outOfStep = new List<Guid>();
        foreach (var definition in await new TrackerRepository(unit, _time).GetAllDefinitionsAsync(ct))
        {
            var (reservoir, unasked) = Unlinked(definition, (await rules.GetManagedRulesAsync(ManagedByTag(definition.Id), ct)).Values);
            if (HasUnlinkedThreshold(definition)
                || (WantsReservoirRule(definition) && reservoir.Count == 0)
                || await AnyUnnamedAsync(unasked, ct))
                outOfStep.Add(definition.Id);
        }

        return outOfStep;
    }

    /// <inheritdoc />
    /// <remarks>
    /// With a threshold that has no rule yet, one of the rules can be the one it lost, so none is released.
    /// </remarks>
    public async Task ReleaseUnaskedOffRulesAsync(DbUnitOfWork unit, TrackerDefinition stored, CancellationToken ct = default)
    {
        if (HasUnlinkedThreshold(stored))
            return;

        var rules = new AlertRuleRepository(unit, _time);
        var (_, unasked) = Unlinked(stored, (await rules.GetManagedRulesAsync(ManagedByTag(stored.Id), ct)).Values);
        foreach (var rule in unasked.Where(r => !r.IsEnabled))
            await rules.ReleaseAsync(rule.Rule.Id, ct);
    }

    /// <summary>
    /// The <paramref name="managed"/> rules of <paramref name="definition"/> that no threshold is linked to: those
    /// that stand for its reservoir level, none when it asks for no level, and those it does not ask for.
    /// </summary>
    internal static (IReadOnlyList<AlertRuleRecord> Reservoir, IReadOnlyList<AlertRuleRecord> Unasked) Unlinked(
        TrackerDefinition definition, IEnumerable<AlertRuleRecord> managed)
    {
        var linked = definition.NotificationThresholds.Select(t => t.AlertRuleId).ToHashSet();
        var ofReservoir = managed
            .Where(r => !linked.Contains(r.Rule.Id))
            .ToLookup(r => WantsReservoirRule(definition) && r.Rule.ConditionType != AlertConditionType.TrackerAge);
        return ([.. ofReservoir[true]], [.. ofReservoir[false]]);
    }

    private static bool HasUnlinkedThreshold(TrackerDefinition definition) =>
        definition.NotificationThresholds.Any(t => t.AlertRuleId is null);

    /// <summary>Whether one of <paramref name="rules"/> is named by no other rule, so a sync can delete it.</summary>
    private async Task<bool> AnyUnnamedAsync(IEnumerable<AlertRuleRecord> rules, CancellationToken ct)
    {
        foreach (var rule in rules)
        {
            if ((await _referenceService.FindReferencingRulesAsync(rule.Rule.Id, ct)).Count == 0)
                return true;
        }

        return false;
    }

    private static bool WantsReservoirRule(TrackerDefinition definition) =>
        definition.LowReservoirUnits is not null && TrackerCoverage.HoldsInsulin(definition);

    /// <inheritdoc />
    /// <remarks>
    /// The rules are read before the definitions. A rule never commits before its definition, so a definition
    /// created between the two reads is in the second or its rules are not in the first.
    /// </remarks>
    public async Task<IReadOnlyList<Guid>> GetDeletedDefinitionsWithRulesAsync(CancellationToken ct = default)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(_contextFactory, ct);
        var owners = (await new AlertRuleRepository(unit, _time).GetManagersAsync(ct))
            .Where(tag => tag.StartsWith(ManagedByPrefix, StringComparison.Ordinal))
            .Select(tag => Guid.TryParse(tag.AsSpan(ManagedByPrefix.Length), out var id) ? id : (Guid?)null)
            .OfType<Guid>()
            .ToList();
        if (owners.Count == 0)
            return [];

        var existing = await new TrackerRepository(unit, _time).GetAllDefinitionsAsync(ct);
        return [.. owners.Except(existing.Select(d => d.Id))];
    }

    /// <summary>
    /// Deletes the given managed rules — except rules that another rule's
    /// <c>alert_state</c> condition references. Deleting those would silently drop the
    /// referencing (escalation) rule from every evaluation pass, so they are kept but
    /// disabled and no longer managed: the referencing rule visibly stops (disabled-parent semantics, the same
    /// state a user creates by toggling the parent off) instead of dying invisibly, and
    /// the stale condition can no longer fire. A rule kept managed would be adopted by the next
    /// threshold, which would then never alert. Each disabled rule is added to
    /// <paramref name="disabled"/>; each rule removed is added to
    /// <paramref name="deleted"/> so the caller can close its excursion before the save.
    /// </summary>
    private async Task RemoveOrReleaseAsync(
        IAlertRuleRepository rules, IReadOnlyList<AlertRuleRecord> managed,
        List<Guid> disabled, List<Guid> deleted, CancellationToken ct)
    {
        foreach (var rule in managed)
        {
            var ruleId = rule.Rule.Id;
            var referencing = await _referenceService.FindReferencingRulesAsync(ruleId, ct);
            if (referencing.Count > 0)
            {
                if (!await rules.SetManagedFieldsAsync(ruleId, AlertRuleManagedFields.ReasonsOf(rule) with { IsEnabled = false }, ct))
                    continue;

                await rules.ReleaseAsync(ruleId, ct);
                if (rule.IsEnabled)
                    disabled.Add(ruleId);
                _logger.LogWarning(
                    "Managed rule {RuleId} ('{RuleName}') is referenced by alert_state rule(s) {ReferencingIds}; disabled and released instead of deleted",
                    ruleId, rule.Rule.Name, string.Join(", ", referencing));
                continue;
            }

            if (!await rules.DeleteAsync(ruleId, ct))
                continue;

            deleted.Add(ruleId);
        }
    }

    /// <summary>
    /// Synthesises the single reservoir-level rule for a definition that holds insulin
    /// (<see cref="TrackerCoverage.HoldsInsulin(TrackerDefinition)"/>) with
    /// <see cref="TrackerDefinition.LowReservoirUnits"/> set. The rule is
    /// the managed one that no threshold keeps and that is no tracker-age rule, whatever condition
    /// a person gave it since (one of the Reservoir type first), so edits adopt the existing rule and preserve user edits
    /// exactly like the tracker_age rules. When the units are cleared — or the definition
    /// stops holding insulin — the rule is not marked kept, so the shared orphan
    /// pass removes it.
    /// </summary>
    private async Task SyncReservoirLevelRuleAsync(
        IAlertRuleRepository rules,
        TrackerDefinition definition,
        string recipient,
        string tag,
        IReadOnlyDictionary<Guid, AlertRuleRecord> managedRules,
        HashSet<Guid> keptRuleIds,
        List<Guid> changed,
        CancellationToken ct)
    {
        if (!WantsReservoirRule(definition) || definition.LowReservoirUnits is not { } units)
            return;

        // Snake_case, the condition models' wire form (ReservoirCondition).
        var conditionParams = ConditionSchema.Stamp(JsonSerializer.Serialize(new { @operator = "<", value = units }));
        var name = ColumnText.Fit($"{definition.Name}: below {units} U", ColumnLengths.AlertRule.Name);
        var severity = MapSeverity(definition.LowReservoirUrgency);
        var scopeClass = _scopeClassifier.Classify(AlertConditionType.Reservoir, conditionParams);

        var existing = managedRules.Values
            .Where(r => r.Rule.ConditionType != AlertConditionType.TrackerAge && !keptRuleIds.Contains(r.Rule.Id))
            .OrderByDescending(r => r.Rule.ConditionType == AlertConditionType.Reservoir)
            .FirstOrDefault();
        if (existing is not null)
        {
            var same = existing.Rule.ConditionType == AlertConditionType.Reservoir
                && ConditionTreeEquality.Same(existing.Rule.ConditionParams, conditionParams);
            var owned = (AlertRuleWrite.Of(existing) with
            {
                Name = name,
                ConditionType = AlertConditionType.Reservoir,
                ConditionParams = same ? existing.Rule.ConditionParams : conditionParams,
                ScopeClass = scopeClass,
                Severity = severity,
            }).ManagedFields();
            if (!await rules.SetManagedFieldsAsync(existing.Rule.Id, owned with { Description = null }, ct))
                return;

            if (!same)
                changed.Add(existing.Rule.Id);
            keptRuleIds.Add(existing.Rule.Id);
            return;
        }

        var createdId = await rules.CreateAsync(
            ManagedRule(name, null, AlertConditionType.Reservoir, conditionParams, scopeClass, severity, tag, recipient),
            ct);
        keptRuleIds.Add(createdId);
        changed.Add(createdId);
    }

    /// <summary>
    /// A new managed rule, enabled, with one <c>in_app</c> channel to <paramref name="recipient"/>
    /// and the user-editable fields at their defaults.
    /// </summary>
    private static NewAlertRule ManagedRule(
        string name,
        string? description,
        AlertConditionType conditionType,
        string conditionParams,
        RuleScopeClass scopeClass,
        AlertRuleSeverity severity,
        string tag,
        string recipient) => new(
        new AlertRuleWrite(
            name, description, conditionType, conditionParams, scopeClass, severity,
            IsEnabled: true, SortOrder: 0, AllowThroughDnd: false,
            AutoResolveEnabled: false, AutoResolveParams: null, ClientConfiguration: "{}"),
        [new AlertRuleChannelWrite(ChannelType.InApp, recipient, AddedBySubjectId: null, StopsAt: null, RecipientSubjectId: null)],
        ManagedBy: tag);

    /// <summary>
    /// Who a synced rule's in-app channel is sent to: the member who created the tracker definition,
    /// or the tenant's longest-standing owner when that is not a person who may receive, as for a
    /// definition created through a site token, which belongs to the device account. Empty when
    /// the tenant has neither, which delivery records as failed.
    /// </summary>
    private static async Task<string> InAppRecipientOfAsync(
        ITenantMembershipRepository members, Guid tenantId, TrackerDefinition definition, DateTime now, CancellationToken ct)
    {
        var recipient = await InAppRecipients.ResolveAsync(members, tenantId, definition.CreatedBy, now, ct)
            ?? await InAppRecipients.EarliestOwnerAsync(members, tenantId, ct);
        return recipient?.ToString() ?? string.Empty;
    }

    /// <summary>
    /// The baked minutes of a managed rule's stored condition, or null when the stored
    /// params can't be read (never written by this service, but fail soft).
    /// </summary>
    private static int? RuleMinutes(AlertRuleRecord rule)
    {
        try
        {
            using var doc = JsonDocument.Parse(rule.Rule.ConditionParams);
            return doc.RootElement.TryGetProperty("minutes", out var minutes)
                && minutes.ValueKind == JsonValueKind.Number
                && minutes.TryGetInt32(out var value)
                ? value
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ThresholdLabel(
        TrackerDefinition definition, TrackerNotificationThreshold threshold)
    {
        if (!string.IsNullOrWhiteSpace(threshold.Description))
            return threshold.Description;

        if (definition.Mode == TrackerMode.Event)
        {
            return threshold.Hours < 0
                ? $"{Math.Abs(threshold.Hours)}h before"
                : $"{threshold.Hours}h after";
        }

        return threshold.Hours < 0
            ? $"{Math.Abs(threshold.Hours)}h before end"
            : $"{threshold.Hours}h elapsed";
    }

    /// <summary>
    /// The severity a managed rule takes from a threshold's urgency: the inverse of
    /// <see cref="AlertRuleSeverityExtensions.ToUrgency(AlertRuleSeverity)"/> on the three severities. Hazard has no severity of its own and
    /// folds into warning.
    /// </summary>
    internal static AlertRuleSeverity MapSeverity(NotificationUrgency urgency) => urgency switch
    {
        NotificationUrgency.Urgent => AlertRuleSeverity.Critical,
        NotificationUrgency.Hazard => AlertRuleSeverity.Warning,
        NotificationUrgency.Warn => AlertRuleSeverity.Warning,
        _ => AlertRuleSeverity.Info,
    };
}
