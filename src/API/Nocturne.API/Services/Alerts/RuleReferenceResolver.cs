using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Filters a batch of <see cref="AlertRuleSnapshot"/>s down to those whose <c>alert_state</c>
/// references all resolve to enabled rules. A rule that references a
/// disabled or deleted parent is dropped from evaluation — the parent isn't being evaluated,
/// so its state would be stale and the chained rule can't fire meaningfully.
/// </summary>
/// <remarks>
/// Only the immediate enabled-set is checked. A reference to a rule that itself was filtered
/// out earlier in this pass (e.g. transitively chained through a disabled grandparent) is
/// detected on the next pass once that intermediate rule is filtered: the chained child's
/// reference no longer resolves into the surviving set.
///
/// Cycle detection (<c>alertId</c> equals the rule's own id) is enforced at write time by
/// <c>AlertReferenceService</c>; here a self-reference counts as evaluable, and the engine's
/// <c>alert_state</c> leaf reads it from the active-alert snapshot.
///
/// A rule turned off can be turned on again, so a rule that reads one is dropped silently. A rule
/// that is gone never comes back, so one that reads it is reported (<see cref="MissingTargets"/>).
///
/// The auto-resolve and smart-snooze trees only end an alert or hold it back, so they do not drop the
/// rule. One that reads a deleted rule is not used: the alert is never resolved by it, and the snooze
/// ends (<see cref="ReadsDeletedRule"/>, <see cref="MissingAuxiliaryTargets"/>).
/// </remarks>
public static class RuleReferenceResolver
{
    /// <summary>
    /// Returns the subset of <paramref name="rules"/> that have no <c>alert_state</c> references
    /// to rule ids outside <paramref name="enabledIds"/>, which defaults to the ids of
    /// <paramref name="rules"/>. Order is preserved. A rule whose tree the engine cannot describe
    /// is kept, so the engine's per-rule skip handles it rather than this pass failing.
    /// </summary>
    public static IReadOnlyList<AlertRuleSnapshot> FilterEvaluable(
        IReadOnlyList<AlertRuleSnapshot> rules, ILogger? logger = null, IReadOnlySet<Guid>? enabledIds = null)
    {
        if (rules.Count == 0) return rules;

        enabledIds ??= rules.Select(r => r.Id).ToHashSet();

        var keep = new List<AlertRuleSnapshot>(rules.Count);
        foreach (var rule in rules)
        {
            bool resolves;
            try
            {
                resolves = AllReferencesResolve(rule, enabledIds);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Could not resolve alert_state references of alert rule {AlertRuleId}", rule.Id);
                resolves = true;
            }
            if (resolves)
                keep.Add(rule);
        }
        return keep;
    }

    /// <summary>
    /// The <c>alert_state</c> leaves of a rule's body that name no rule in <paramref name="tenantRules"/>,
    /// every rule of the tenant, enabled or not, as issues of the body
    /// (docs/alerts/engine-semantics.md §1.4). The engine reads one tree at a time and cannot find them.
    /// </summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static IReadOnlyList<RustValidationIssue> MissingTargets(
        Guid? ruleId, AlertConditionType type, string conditionParams, IReadOnlySet<Guid> tenantRules) =>
        [.. RuleTrees.Leaves(type, conditionParams)
            .Where(leaf => RuleTrees.AlertStateTargets([leaf]).Any(target => target != ruleId && !tenantRules.Contains(target)))
            .Select(leaf => new RustValidationIssue(
                AlertRuleConditionValidator.ConditionScope, leaf.Path, MissingTargetReason, "alert_id"))];

    /// <summary>The reason code of a <see cref="MissingTargets"/> or <see cref="MissingAuxiliaryTargets"/> issue.</summary>
    internal const string MissingTargetReason = "not_found";

    /// <summary>Whether an <c>alert_state</c> leaf among <paramref name="leaves"/> names a rule in <paramref name="deleted"/>.</summary>
    internal static bool ReadsDeletedRule(IEnumerable<ConditionLeaf> leaves, IReadOnlySet<Guid> deleted) =>
        deleted.Count > 0 && RuleTrees.AlertStateTargets(leaves).Any(deleted.Contains);

    /// <summary>
    /// The <c>alert_state</c> leaves of a rule's auto-resolve tree and smart-snooze conditions that name no
    /// rule of the tenant, enabled or not, as issues of their tree (docs/alerts/engine-semantics.md §1.4).
    /// The engine reads one tree at a time and cannot find them.
    /// </summary>
    /// <param name="autoResolveParams">The auto-resolve tree, null when auto-resolve is off.</param>
    /// <param name="clientConfiguration">The rule's client configuration, which holds the snooze conditions.</param>
    /// <param name="isDeleted">Whether a rule id names no rule of the tenant.</param>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static IReadOnlyList<RustValidationIssue> MissingAuxiliaryTargets(
        string? autoResolveParams, string? clientConfiguration, Func<Guid, bool> isDeleted)
    {
        return
        [
            .. Missing(AlertRuleConditionValidator.AutoResolveScope, RuleTrees.AutoResolveLeaves(autoResolveParams)),
            .. Missing(AlertRuleConditionValidator.SnoozeScope, SnoozeLeavesInUse(clientConfiguration)),
        ];

        IEnumerable<RustValidationIssue> Missing(string scope, IEnumerable<ConditionLeaf> leaves) =>
            leaves
                .Where(leaf => RuleTrees.AlertStateTargets([leaf]).Any(isDeleted))
                .Select(leaf => new RustValidationIssue(scope, leaf.Path, MissingTargetReason, "alert_id"));
    }

    /// <summary>
    /// The rule ids the auto-resolve tree and the smart-snooze conditions the rule uses name through
    /// <c>alert_state</c>.
    /// </summary>
    /// <inheritdoc cref="MissingAuxiliaryTargets" path="/exception"/>
    public static IEnumerable<Guid> AuxiliaryTargets(string? autoResolveParams, string? clientConfiguration) =>
        RuleTrees.AlertStateTargets(
            [.. RuleTrees.AutoResolveLeaves(autoResolveParams), .. SnoozeLeavesInUse(clientConfiguration)]);

    internal static IReadOnlyList<ConditionLeaf> SnoozeLeavesInUse(string? clientConfiguration) =>
        RustAlertEngine.SnoozePolicy(clientConfiguration) is { SmartSnooze: true, Conditions: RustSnoozeConditions.Configured }
        && SmartSnoozeConditions.StoredConditions(clientConfiguration) is { } conditions
            ? RuleTrees.SnoozeLeaves(conditions)
            : [];

    private static bool AllReferencesResolve(AlertRuleSnapshot rule, IReadOnlySet<Guid> enabledIds) =>
        RuleTrees.AlertStateTargets(RuleTrees.Leaves(rule, includeAutoResolve: false))
            .All(target => target == rule.Id || enabledIds.Contains(target));
}
