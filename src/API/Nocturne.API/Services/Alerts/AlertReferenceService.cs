using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Cross-rule integrity checks for the <see cref="AlertConditionType.AlertState"/> reference
/// graph and the <c>supersedes</c> relation: prevents deleting a rule that other rules cite,
/// prevents saving a rule whose references or relation cycle back to itself, and prevents turning on
/// a rule that cites one that is gone.
/// </summary>
/// <remarks>
/// Disable-cascade (skipping evaluation of a rule whose chained parent is disabled) is
/// enforced at evaluation time by <see cref="RuleReferenceResolver"/>, not here.
/// </remarks>
public interface IAlertReferenceService
{
    /// <summary>
    /// Returns the IDs of every rule whose condition tree, or whose auto-resolve tree or smart-snooze
    /// conditions while it uses them, references <paramref name="ruleId"/>
    /// via an <c>alert_state.alertId</c> node. Used by the DELETE endpoint to refuse a
    /// destructive change with a 409 listing referencing rules.
    /// </summary>
    Task<IReadOnlyList<Guid>> FindReferencingRulesAsync(Guid ruleId, CancellationToken ct);

    /// <summary>
    /// Follows <c>alert_state.alertId</c> edges from <paramref name="proposedReferences"/>, the
    /// rule ids the proposed condition tree names, through the other rules in the tenant. Returns
    /// true if any path leads back to <paramref name="ruleId"/>, including a direct self-reference.
    /// </summary>
    /// <remarks>
    /// Pass a null <paramref name="ruleId"/> on create, where no id has been assigned yet. Create
    /// is cycle-safe: only a direct self-reference could close a cycle, and that needs the
    /// server-generated new id.
    /// </remarks>
    Task<bool> DetectCycleAsync(Guid? ruleId, IReadOnlyCollection<Guid> proposedReferences, CancellationToken ct);

    /// <summary>
    /// The <c>alert_state</c> leaves of the body stored as <paramref name="conditionParams"/> that name
    /// no rule of the tenant (<see cref="RuleReferenceResolver.MissingTargets"/>).
    /// <paramref name="ruleId"/> is the body's own rule, null on create.
    /// </summary>
    Task<IReadOnlyList<RustValidationIssue>> FindMissingTargetsAsync(
        Guid? ruleId, AlertConditionType type, string conditionParams, CancellationToken ct);

    /// <summary>
    /// The <c>alert_state</c> leaves of an auto-resolve tree and smart-snooze conditions that name no rule
    /// of the tenant (<see cref="RuleReferenceResolver.MissingAuxiliaryTargets"/>).
    /// </summary>
    Task<IReadOnlyList<RustValidationIssue>> FindMissingAuxiliaryTargetsAsync(
        string? autoResolveParams, string? clientConfiguration, CancellationToken ct);

    /// <summary>
    /// Why rule <paramref name="ruleId"/> (null on create) cannot be saved with
    /// <paramref name="severity"/> and <paramref name="supersedes"/> (null keeps the stored one), or
    /// null when it can: every id must be another of the tenant's rules, no rule it names may reach
    /// <paramref name="ruleId"/> through the relation, and the save may not let any rule supersede a
    /// more severe one that it does not supersede already (docs/alerts/engine-semantics.md §6.5.6).
    /// </summary>
    /// <remarks>
    /// A pair that breaks the severity rule already is left to stand, so a rule in one can still be
    /// edited. The engine ignores it.
    /// </remarks>
    Task<string?> CheckSupersedesAsync(
        Guid? ruleId, AlertRuleSeverity severity, IReadOnlyCollection<Guid>? supersedes, CancellationToken ct);
}

internal sealed class AlertReferenceService(
    IAlertRepository alerts,
    ITenantAccessor tenantAccessor,
    ILogger<AlertReferenceService> logger)
    : IAlertReferenceService
{
    public async Task<IReadOnlyList<Guid>> FindReferencingRulesAsync(Guid ruleId, CancellationToken ct)
    {
        var rules = await LoadTenantRulesAsync(ct);
        var referencing = new List<Guid>();

        foreach (var (id, references, auxiliary) in rules)
        {
            if (id != ruleId && (references.Contains(ruleId) || auxiliary.Contains(ruleId)))
                referencing.Add(id);
        }

        return referencing;
    }

    public async Task<bool> DetectCycleAsync(
        Guid? ruleId, IReadOnlyCollection<Guid> proposedReferences, CancellationToken ct)
    {
        // Without a known rule id (create) cycles cannot form: the new id is generated server-side
        // and the proposed tree cannot reference an id it does not yet know.
        if (ruleId is null) return false;

        var rules = await LoadTenantRulesAsync(ct);
        var byId = rules.ToDictionary(r => r.Id, r => r.References);
        return RuleGraph.Reaches(proposedReferences, ruleId.Value, id => byId.GetValueOrDefault(id) ?? []);
    }

    public async Task<IReadOnlyList<RustValidationIssue>> FindMissingTargetsAsync(
        Guid? ruleId, AlertConditionType type, string conditionParams, CancellationToken ct)
    {
        if (!RuleTrees.AlertStateTargets(RuleTrees.Leaves(type, conditionParams)).Any())
            return [];

        RequireTenant();
        var rules = await alerts.GetRuleSnapshotsAsync(tenantAccessor.TenantId, ct);
        return RuleReferenceResolver.MissingTargets(ruleId, type, conditionParams, rules.Select(r => r.Id).ToHashSet());
    }

    public async Task<IReadOnlyList<RustValidationIssue>> FindMissingAuxiliaryTargetsAsync(
        string? autoResolveParams, string? clientConfiguration, CancellationToken ct)
    {
        var named = RuleReferenceResolver.AuxiliaryTargets(autoResolveParams, clientConfiguration).ToList();
        if (named.Count == 0)
            return [];

        RequireTenant();
        var deleted = await alerts.GetDeletedRuleIdsAsync(named, ct);
        return RuleReferenceResolver.MissingAuxiliaryTargets(autoResolveParams, clientConfiguration, deleted.Contains);
    }

    public async Task<string?> CheckSupersedesAsync(
        Guid? ruleId, AlertRuleSeverity severity, IReadOnlyCollection<Guid>? supersedes, CancellationToken ct)
    {
        if (ruleId is null && supersedes is null or { Count: 0 })
            return null;
        if (ruleId is { } self && supersedes?.Contains(self) == true)
            return "A rule cannot supersede itself.";

        RequireTenant();
        var rules = await alerts.GetRuleSnapshotsAsync(tenantAccessor.TenantId, ct);
        var byId = rules.ToDictionary(r => r.Id, r => r.Supersedes);
        if (supersedes?.Where(id => !byId.ContainsKey(id)).ToList() is [var unknown, ..])
            return $"Superseded rule {unknown} is not one of this tenant's rules.";
        if (ruleId is { } id && supersedes is not null
            && RuleGraph.Reaches(supersedes, id, next => byId.GetValueOrDefault(next) ?? []))
            return "The superseded rules supersede this rule, directly or through other rules.";
        return CheckSeverities(rules, ruleId ?? Guid.Empty, severity, supersedes);
    }

    private static string? CheckSeverities(
        IReadOnlyList<AlertRuleSnapshot> rules, Guid saved, AlertRuleSeverity severity,
        IReadOnlyCollection<Guid>? supersedes)
    {
        var severities = rules.ToDictionary(r => r.Id, r => r.Severity);
        var relation = rules.ToDictionary(r => r.Id, IReadOnlyCollection<Guid> (r) => r.Supersedes ?? []);
        IReadOnlySet<(Guid Higher, Guid Lower)> Broken() =>
            SupersedesSeverity.Broken(severities, id => relation.GetValueOrDefault(id) ?? []);

        var stored = Broken();
        severities[saved] = severity;
        if (supersedes is not null)
            relation[saved] = supersedes;
        if (Broken().Except(stored).Order().ToList() is not [var (higher, lower), ..])
            return null;

        string Named(Guid id) => id == saved ? "this rule" : $"rule '{rules.First(r => r.Id == id).Name}'";
        return $"A rule cannot supersede a more severe rule, directly or through other rules: "
            + $"{Named(higher)} would supersede {Named(lower)}.";
    }

    /// <summary>
    /// Every tenant rule with the rule ids its body's <c>alert_state</c> leaves name, and those its
    /// auto-resolve and smart-snooze trees name, which cannot make a cycle: neither decides whether the
    /// rule fires. A rule the engine cannot describe names none.
    /// </summary>
    private async Task<IReadOnlyList<(Guid Id, IReadOnlyCollection<Guid> References, IReadOnlyCollection<Guid> Auxiliary)>> LoadTenantRulesAsync(
        CancellationToken ct)
    {
        RequireTenant();
        var rows = await alerts.GetRuleSnapshotsAsync(tenantAccessor.TenantId, ct);

        var result = new List<(Guid, IReadOnlyCollection<Guid>, IReadOnlyCollection<Guid>)>(rows.Count);
        foreach (var r in rows)
        {
            IReadOnlyCollection<Guid> references = [];
            IReadOnlyCollection<Guid> auxiliary = [];
            try
            {
                references = RuleTrees.AlertStateTargets(RuleTrees.Leaves(r.ConditionType, r.ConditionParams)).ToList();
                auxiliary = RuleReferenceResolver.AuxiliaryTargets(
                    r.AutoResolveEnabled ? r.AutoResolveParams : null, r.ClientConfiguration).ToList();
            }
            catch (RustAlertEngineException ex)
            {
                logger.LogWarning(ex, "Could not read the condition trees of alert rule {AlertRuleId} for a reference walk", r.Id);
            }
            result.Add((r.Id, references, auxiliary));
        }
        return result;
    }

    /// <summary>
    /// Every check here is called from a request-scoped controller, so a tenant that is not
    /// resolved is a misconfigured seam, which must not scan across tenants.
    /// </summary>
    private void RequireTenant()
    {
        if (!tenantAccessor.IsResolved)
        {
            throw new InvalidOperationException(
                "AlertReferenceService requires a resolved tenant context.");
        }
    }
}
