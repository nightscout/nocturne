using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Closes a retiring rule's open excursion and resolves its instance
/// (docs/alerts/engine-semantics.md §6.2), and resolves its standing notice that it cannot be
/// evaluated. Every writer that disables or deletes a rule calls this.
/// </summary>
public sealed class AlertRuleRetirement(
    IExcursionTracker excursionTracker,
    IExcursionResolutionHandler resolutionHandler,
    IUnevaluableRuleNotice unevaluableNotice,
    IAlertSupersessionCheck supersessionCheck)
{
    /// <summary>
    /// Force-closes each rule's excursion with <see cref="ExcursionCloseReason.RuleDisabled"/> and
    /// hands the transition to <see cref="IExcursionResolutionHandler"/>, which ignores a rule that
    /// held no excursion, then resolves the rule's standing notice for the same reason. Last it runs
    /// <see cref="IAlertSupersessionCheck"/>, which releases the alerts a closed one silenced.
    /// </summary>
    /// <remarks>
    /// For a delete the rule must still exist: once it is gone the FK cascade takes the excursion
    /// with it and there is nothing left to close. A rule that is off is closed before its delete too:
    /// the close after its turn-off can have failed, and the sweep finds nothing once the rule is gone.
    /// </remarks>
    public Task CloseAsync(IReadOnlyCollection<Guid> ruleIds, Guid tenantId, CancellationToken ct) =>
        CloseAsync(
            ruleIds, tenantId,
            ruleId => excursionTracker.ForceCloseAsync(ruleId, ExcursionCloseReason.RuleDisabled, ct), ct);

    /// <summary>
    /// <see cref="CloseAsync(IReadOnlyCollection{Guid}, Guid, CancellationToken)"/> for rules that were
    /// turned off, which leaves the excursion of one turned on again since
    /// (<see cref="IExcursionTracker.CloseDisabledAsync"/>). It runs after the save that turned them
    /// off, so it can fail with that save committed: <see cref="AlertSweepJob"/> runs it again.
    /// </summary>
    public Task CloseDisabledAsync(IReadOnlyCollection<Guid> ruleIds, Guid tenantId, CancellationToken ct) =>
        CloseAsync(ruleIds, tenantId, ruleId => excursionTracker.CloseDisabledAsync(ruleId, ct), ct);

    private async Task CloseAsync(
        IReadOnlyCollection<Guid> ruleIds, Guid tenantId, Func<Guid, Task<ExcursionTransition>> close, CancellationToken ct)
    {
        foreach (var ruleId in ruleIds)
        {
            var transition = await close(ruleId);
            await resolutionHandler.HandleClosedAsync(transition, tenantId, ct);
            await unevaluableNotice.ResolveAsync(ruleId, ExcursionCloseReason.RuleDisabled, ct);
        }
        await supersessionCheck.CheckAsync(ct);
    }
}
