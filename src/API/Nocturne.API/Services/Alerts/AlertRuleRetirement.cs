using System.Diagnostics;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;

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
    /// How often a delete closes its rules before it gives up. Each repeat takes an evaluation that
    /// opened or closed an alert between a close and the lock.
    /// </summary>
    internal const int MaxCloses = 5;

    /// <summary>
    /// How long a delete waits for a send that runs. One that died leaves its opening owed until the
    /// sweep takes it up, so the wait has an end.
    /// </summary>
    internal static readonly TimeSpan SendWait = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan SendPoll = TimeSpan.FromMilliseconds(100);

    private const string BeforeLocks = "before_rule_locks";

    /// <summary>
    /// Closes the alerts of rules that <paramref name="unit"/> deletes, and holds each rule's transition
    /// lock to the unit's commit, so none opens before the rule is gone. The caller stages the deletes on
    /// the unit and saves them after this.
    /// </summary>
    /// <remarks>
    /// The rule must still exist: once it is gone the FK cascade takes the excursion with it and there is
    /// nothing left to close. A rule that is off is closed too: the close after its turn-off can have
    /// failed, and the sweep finds nothing once the rule is gone.
    /// <para>
    /// A close commits on its own, since clients are told only what is stored, so it cannot run under the
    /// locks. An evaluation, here or in another process, can come between the two. So the excursions are
    /// read again under the locks: while one is open, or its close is not finished, the locks are let go
    /// and the rules are closed again. An excursion whose alert is being sent is waited for
    /// (<see cref="SendWait"/>), since the send's own last check for an end finds no excursion once the
    /// rule is gone. An evaluation that waits on a lock finds no rule after the commit and drops its
    /// decision (<see cref="ExcursionTransitionWriter"/>).
    /// </para>
    /// <para>A caller that aborts leaves the rules in place with their excursions closed.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">No transaction is open on the unit, or an alert opened after each close.</exception>
    public async Task CloseForDeleteAsync(DbUnitOfWork unit, IReadOnlyCollection<Guid> ruleIds, CancellationToken ct)
    {
        if (ruleIds.Count == 0)
            return;

        var ordered = ruleIds.Distinct().Order().ToList();
        var tenantId = unit.Context.TenantId;
        var tracker = new AlertTrackerRepository(unit);
        var transaction = unit.Context.Database.CurrentTransaction;
        if (transaction is not null)
            await transaction.CreateSavepointAsync(BeforeLocks, ct);

        await CloseAsync(ordered, tenantId, ct);
        var waiting = Stopwatch.StartNew();
        var ended = new HashSet<Guid>();
        for (var closes = 1; ;)
        {
            foreach (var ruleId in ordered)
                await tracker.LockRuleAsync(ruleId, ct);
            var unfinished = await tracker.GetUnfinishedExcursionsAsync(ordered, ct);
            var waits = waiting.Elapsed < SendWait;
            bool Sending(UnfinishedExcursion e) => e.OpeningOwed && waits;
            // The close of an alert that is being sent waits for the send: clients told first would be alerted after.
            var toFinish = unfinished
                .Where(e => (e.CloseOwedAt is not null || (e.IsOpen && !e.IsTracked)) && !Sending(e) && !ended.Contains(e.Id))
                .ToList();
            var opened = unfinished.Any(e => e is { IsOpen: true, IsTracked: true });
            if (!opened && toFinish.Count == 0 && !unfinished.Any(Sending))
                return;

            if (transaction is not null)
                await transaction.RollbackToSavepointAsync(BeforeLocks, ct);
            if (!opened && toFinish.Count == 0)
            {
                await Task.Delay(SendPoll, ct);
                continue;
            }

            if (closes++ >= MaxCloses)
                throw new InvalidOperationException(
                    $"An alert of a rule being deleted opened or closed after each of {MaxCloses} closes");
            foreach (var excursion in toFinish)
            {
                await resolutionHandler.HandleClosedAsync(
                    new ExcursionTransition(ExcursionTransitionType.ExcursionClosed, excursion.Id, OwedAt: excursion.CloseOwedAt),
                    tenantId, ct);
                // No tracker state names it, so no close ends it. The delete does.
                if (excursion.IsOpen)
                    ended.Add(excursion.Id);
            }
            await CloseAsync(ordered, tenantId, ct);
        }
    }

    /// <summary>
    /// Force-closes each rule's excursion with <see cref="ExcursionCloseReason.RuleDisabled"/> and
    /// hands the transition to <see cref="IExcursionResolutionHandler"/>, which ignores a rule that
    /// held no excursion, then resolves the rule's standing notice for the same reason. Last it runs
    /// <see cref="IAlertSupersessionCheck"/>, which releases the alerts a closed one silenced.
    /// </summary>
    private Task CloseAsync(IReadOnlyCollection<Guid> ruleIds, Guid tenantId, CancellationToken ct) =>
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
