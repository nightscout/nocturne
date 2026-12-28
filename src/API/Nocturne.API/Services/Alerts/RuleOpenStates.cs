using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The states a rule reads that can be past their longest run (<see cref="StateSpanLongestRun"/>), read off the
/// trees the engine describes (<see cref="RuleTrees"/>).
/// </summary>
internal static class RuleOpenStates
{
    /// <summary>
    /// The keys of a category with a longest run that the body reads, and the auto-resolve and smart-snooze
    /// trees when they are in use. A null state is any state of the category.
    /// </summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static IReadOnlySet<(StateSpanCategory Category, string? State)> ReadBy(AlertRuleSnapshot rule) =>
        RuleTrees.Leaves(rule, includeAutoResolve: true)
            .Concat(RuleReferenceResolver.SnoozeLeavesInUse(rule.ClientConfiguration))
            .Select(KeyOf)
            .OfType<(StateSpanCategory Category, string? State)>()
            .Where(key => StateSpanLongestRun.Of(key.Category) is not null)
            .ToHashSet();

    /// <summary>
    /// Whether the rule cannot alert while the leaves on <paramref name="unknown"/> keys are unknown. One that
    /// reads unknown as true (<see cref="AlertRuleOnUnknown.Met"/>) can.
    /// </summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static bool Silence(AlertRuleSnapshot rule, IReadOnlySet<(StateSpanCategory Category, string? State)> unknown) =>
        rule.OnUnknown != AlertRuleOnUnknown.Met
        && RuleTrees.BodyNeeds(rule.ConditionType, rule.ConditionParams,
            leaf => KeyOf(leaf) is { } key && unknown.Contains(key));

    private static (StateSpanCategory Category, string? State)? KeyOf(ConditionLeaf leaf) =>
        leaf.Kind == AlertConditionType.StateSpanActive && leaf.EnumParam<StateSpanCategory>("category") is { } category
            ? (category, leaf.StringParam("state"))
            : null;
}
