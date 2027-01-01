using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Whether a tenant has an alert on for low glucose. A rule covers lows when it is enabled, its
/// body evaluates, it alerts for low glucose
/// (<see cref="RuleScopeClassifierExtensions.AlertsOnLow(IRuleScopeClassifier, AlertRuleSnapshot)"/>), and it has a channel that delivers
/// (<see cref="AlertChannelStates"/>) and is no alert screen
/// (<see cref="DeviceKinds.IsAlertScreen"/>). Severity does not matter. A channel that delivers is one
/// whose recipient can receive and that has not stopped, not one that was verified to arrive. A
/// rule whose issues could not be determined does not cover.
/// </summary>
public static class LowCoverage
{
    /// <summary>
    /// Whether <paramref name="rule"/> covers lows, given the stored issues of its trees, or null
    /// when the engine could not check them.
    /// </summary>
    public static bool Covers(
        AlertRuleRecord rule, IReadOnlyList<RustValidationIssue>? issues, AlertChannelStates states, IRuleScopeClassifier classifier) =>
        issues is not null
        && rule.IsEnabled
        && rule.Channels.Any(c => !c.IsAlertScreen && states.Of(c).IsActive)
        && AlertRuleConditionValidator.IsEvaluable(issues)
        && classifier.AlertsOnLow(rule.Rule);

    /// <summary>The ids of the rules that cover lows.</summary>
    public static IReadOnlySet<Guid> CoveringRuleIds(
        IEnumerable<(AlertRuleRecord Rule, IReadOnlyList<RustValidationIssue>? Issues)> rules,
        AlertChannelStates states,
        IRuleScopeClassifier classifier) =>
        rules.Where(r => Covers(r.Rule, r.Issues, states, classifier)).Select(r => r.Rule.Rule.Id).ToHashSet();
}
