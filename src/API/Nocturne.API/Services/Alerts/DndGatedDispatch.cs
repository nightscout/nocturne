using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Dispatches a new instance of a rule unless an active Do Not Disturb scope silences it
/// (ADR 0004). A silenced instance still keeps its row, so Replay can show "would have fired but
/// you were in DND", and records the suppressing scope on it (<c>dnd:lows</c>/<c>highs</c>/<c>all</c>).
/// Critical rules, and rules that allow it, pierce every scope (<see cref="DndSuppressionGate"/>).
/// A silenced instance is sent once the scope ends (<see cref="IMutedAlertCheck"/>), or by a
/// re-notification that comes first (<see cref="AlertRenotifier"/>); either clears the recorded scope. A
/// silenced notice about a rule stays owed (<see cref="RuleNoticeDispatch"/>).
/// </summary>
internal static class DndGatedDispatch
{
    public static Task<GatedDispatch> DispatchAsync(
        AlertRuleSnapshot rule,
        IReadOnlySet<DndScope> activeScopes,
        Guid instanceId,
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        AlertPayload payload,
        IAlertRepository repository,
        IAlertDeliveryService deliveryService,
        ILogger logger,
        CancellationToken ct) =>
        DispatchAsync(
            rule.Name, rule.Severity, rule.AllowThroughDnd, rule.ScopeClass, activeScopes, instanceId, channels,
            payload, repository, deliveryService, logger, ct);

    public static async Task<GatedDispatch> DispatchAsync(
        string ruleName,
        AlertRuleSeverity severity,
        bool allowThroughDnd,
        RuleScopeClass scopeClass,
        IReadOnlySet<DndScope> activeScopes,
        Guid instanceId,
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        AlertPayload payload,
        IAlertRepository repository,
        IAlertDeliveryService deliveryService,
        ILogger logger,
        CancellationToken ct)
    {
        if (DndSuppressionGate.SuppressingScope(severity, allowThroughDnd, scopeClass, activeScopes) is not { } scope)
        {
            await deliveryService.DispatchAsync(instanceId, channels, payload, ct);
            return new GatedDispatch(SilencedBy: null, SendUnanswered: false);
        }

        var mark = await repository.MarkInstanceSuppressedAsync(instanceId, DndSuppressionGate.SuppressionReason(scope), ct);
        if (mark is SuppressionMark.Marked)
            logger.LogInformation(
                "Alert instance {InstanceId} for rule {RuleName} suppressed by DND (scope {Scope})",
                instanceId, ruleName, scope);
        return new GatedDispatch(scope, mark is SuppressionMark.SendUnanswered);
    }
}

/// <summary>What <see cref="DndGatedDispatch"/> did.</summary>
/// <param name="SilencedBy">The scope that silenced the instance, or null when it was dispatched.</param>
/// <param name="SendUnanswered">
/// Whether the silenced instance has an earlier send with no answer (<see cref="SuppressionMark.SendUnanswered"/>), which
/// nothing sends once the scope ends unless its opening stays owed.
/// </param>
internal readonly record struct GatedDispatch(DndScope? SilencedBy, bool SendUnanswered);
