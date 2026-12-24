using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Alerts.Native;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Wires <see cref="IAlertEvaluationEngine"/> and the transition handlers
/// (<see cref="IExcursionOpenedHandler"/>, <see cref="IExcursionResolutionHandler"/>,
/// <see cref="IAcknowledgementEndedHandler"/>) together
/// into an alert evaluation pass over a set of the current tenant's enabled rules.
/// </summary>
/// <remarks>
/// For each enabled rule, the orchestrator asks the engine seam for the rule's evaluation
/// (root condition truth, excursion transition, auto-resolve) and hands each opening and close to
/// its handler. The engine owns evaluation-state persistence (sustained timers, tracker state,
/// excursion rows), and records with an opening or close the work it owes, so a handler that
/// does not finish is run again by <see cref="AlertSweepJob"/>.
/// Errors from individual rule evaluations are caught and logged without aborting the rest of
/// the evaluation pass. A rule whose stored condition tree cannot be evaluated is logged once
/// per version through <see cref="IUnevaluableRuleNotice.Report"/>; the sweep sends the notice,
/// so evaluation never waits on it. The instants the pass read too far ahead of the clock go to
/// <see cref="IClockAnomalyNotice"/> once, after every rule's side effects. Delayed escalation is a
/// separate rule whose tree references the parent through an <c>alert_state</c> condition.
/// <para>
/// The engine opens an alert silent while another open rule supersedes it (docs/alerts/engine-semantics.md
/// §6.5.6), so the pass reads the relation and the open set once, evaluates a rule after the rules
/// that supersede it, and counts its own openings and closes as open and closed. A pass that closed an
/// excursion or resumed one from hysteresis then runs <see cref="IAlertSupersessionCheck"/>, which
/// releases what that ended.
/// </para>
/// </remarks>
/// <seealso cref="IAlertOrchestrator"/>
/// <seealso cref="IAlertEvaluationEngine"/>
internal sealed class AlertOrchestrator(
    IAlertEvaluationEngine evaluationEngine,
    IAlertSupersessionReader supersession,
    AlertRuleEvaluationGate gate,
    AlertRuleDecisions decisions,
    ITenantAccessor tenantAccessor,
    ISensorContextEnricher contextEnricher,
    IExcursionOpenedHandler openedHandler,
    IExcursionResolutionHandler resolutionHandler,
    IUnevaluableRuleNotice unevaluableNotice,
    IClockAnomalyNotice clockAnomalyNotice,
    IAlertSupersessionCheck supersessionCheck,
    IAcknowledgementEndedHandler acknowledgementEndedHandler,
    ILogger<AlertOrchestrator> logger)
    : IAlertOrchestrator
{
    public async Task<AlertPassOutcome> EvaluateRulesAsync(
        IReadOnlyList<AlertRuleSnapshot> rules,
        IReadOnlySet<Guid> enabledRuleIds,
        SensorContext context,
        long readAt,
        bool runsAgain,
        CancellationToken ct)
    {
        var tenantId = tenantAccessor.TenantId;
        if (tenantId == Guid.Empty || rules.Count == 0) return AlertPassOutcome.Decided;

        // Before the filter below, which drops a rule whose alert_state names no enabled rule:
        // a malformed alert_state names none, and its rule is still reported.
        unevaluableNotice.Report(rules);

        // Drop chained rules whose alert_state references resolve to disabled/deleted parents.
        var evaluable = RuleReferenceResolver.FilterEvaluable(rules, logger, enabledRuleIds);
        if (evaluable.Count == 0) return AlertPassOutcome.Decided;

        // One enrichment pass for the whole batch — RuleDataNeeds only fetches what any rule
        // in the surviving set will consult (IOB/COB/predictions/active-alerts/etc.).
        var enriched = await contextEnricher.EnrichAsync(context, evaluable, ct);
        var stamp = AlertRuleDecisions.StampOf(enriched, readAt);
        var open = new OpenSet(await supersession.ReadForPassAsync(evaluable.Select(r => r.Id), ct));

        var anomalies = new Dictionary<string, ClockAnomaly>(StringComparer.Ordinal);
        var outcome = enriched.HasUnreadFacts ? AlertPassOutcome.Failed : AlertPassOutcome.Decided;
        foreach (var rule in open.Supersession.Order(evaluable, r => r.Id))
        {
            try
            {
                if (await EvaluateRuleAsync(rule, enriched, tenantId, stamp, runsAgain, open, ct) is not { } evaluated)
                {
                    if (outcome == AlertPassOutcome.Decided)
                        outcome = AlertPassOutcome.Superseded;
                    continue;
                }
                foreach (var anomaly in evaluated)
                {
                    if (!anomalies.TryGetValue(anomaly.Fact, out var seen) || seen.Ahead < anomaly.Ahead)
                        anomalies[anomaly.Fact] = anomaly;
                }
            }
            catch (RustAlertEngineException ex) when (ex.IsConditionRejection)
            {
                // The rule is skipped; IUnevaluableRuleNotice has reported why.
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                outcome = AlertPassOutcome.Failed;
                logger.LogError(ex, "Error evaluating alert rule {AlertRuleId} for tenant {TenantId}",
                    rule.Id, tenantId);
            }
        }

        if (open.MayRelease)
            await supersessionCheck.CheckAsync(ct);
        await clockAnomalyNotice.ReportIsolatedAsync(enriched, anomalies.Values, logger, ct);
        return outcome;
    }

    /// <remarks>
    /// The check against <see cref="AlertRuleDecisions"/>, the engine's evaluation and its record are
    /// one section of the rule's lock, which every pass over the rule takes, so no other decision
    /// lands between them. A rule a later pass decided is skipped with nothing recorded; an
    /// evaluation that throws records nothing. Delivery runs after the section.
    /// </remarks>
    /// <returns>The clock anomalies the evaluation read, or null when a later pass had decided the rule.</returns>
    private async Task<IReadOnlyList<ClockAnomaly>?> EvaluateRuleAsync(
        AlertRuleSnapshot rule,
        SensorContext context,
        Guid tenantId,
        ContextStamp stamp,
        bool runsAgain,
        OpenSet open,
        CancellationToken ct)
    {
        // The engine runs the full per-rule driver sequence (root eval → tracker →
        // unconditional auto-resolve under the auto_resolve path root) and persists all
        // evaluation state; this method applies the side effects its transitions call for.
        var evaluation = await gate.RunExclusiveAsync<AlertEngineEvaluation?>(
            rule.Id,
            async () =>
            {
                if (decisions.DecidedByLater(rule.Id, stamp, runsAgain))
                    return null;
                var evaluated = await evaluationEngine.EvaluateRuleAsync(
                    rule, context, AlertEngineOptions.Default with { Supersession = open.Supersession }, ct);
                if (!runsAgain)
                    decisions.Decided(rule.Id, stamp);
                return evaluated;
            },
            ct);
        if (evaluation is null)
        {
            logger.LogDebug(
                "Alert rule {AlertRuleId} of tenant {TenantId} was decided by a pass that read later; this pass skips it",
                rule.Id, tenantId);
            return null;
        }
        if (evaluation.Skipped) return [];
        open.Record(rule.Id, evaluation, DndSuppressionGate.IsSuppressed(rule, context.ActiveDndScopes));

        switch (evaluation.Transition.Type)
        {
            case ExcursionTransitionType.ExcursionOpened
                when evaluation.Transition is { ExcursionId: { } opened, OwedAt: { } owedAt }:
                await openedHandler.HandleOpenedAsync(
                    rule, opened, owedAt, context, tenantId, late: false, evaluation.MetBy,
                    callerCloses: evaluation.AutoResolveTransition is { Type: ExcursionTransitionType.ExcursionClosed } closing
                        && closing.ExcursionId == opened,
                    ct);
                break;

            case ExcursionTransitionType.ExcursionOpened
                when evaluation.Transition is { ExcursionId: { } stampless }:
                logger.LogWarning(
                    "Excursion {ExcursionId} of rule {AlertRuleId} opened without the stamp its dispatch settles; the alert sweep sends it",
                    stampless, rule.Id);
                break;

            case ExcursionTransitionType.ExcursionClosed:
                await HandleExcursionClosed(evaluation.Transition, tenantId, ct);
                break;

            case ExcursionTransitionType.ExcursionContinues:
                // Nothing to do per-reading. The dispatch happened at open; subsequent
                // notifications-while-firing are a separate-rule concern (alert_state), and
                // re-notifying after a snooze is AlertSnoozeService.ResumeAsync's.
                break;
        }

        if (evaluation.Transition is { Renotify: { } owed, ExcursionId: { } unanswered })
            await acknowledgementEndedHandler.HandleEndedAsync(rule, unanswered, owed, tenantId, ct);

        // Auto-resolve close: route through the existing close pathway so
        // resolution_reason is stamped and the alert_resolved broadcast fires.
        if (evaluation.AutoResolveTransition is { Type: ExcursionTransitionType.ExcursionClosed } autoResolveClose)
        {
            await HandleExcursionClosed(autoResolveClose, tenantId, ct);
        }

        return evaluation.ClockAnomalies;
    }

    /// <summary>The pass's view of the open set, which its own openings and closes change.</summary>
    private sealed class OpenSet(AlertSupersession supersession)
    {
        public AlertSupersession Supersession { get; private set; } = supersession;

        /// <summary>Whether the pass closed an excursion or resumed one from hysteresis.</summary>
        public bool MayRelease { get; private set; }

        /// <summary>Counts what <paramref name="evaluation"/> did; Do Not Disturb mutes an opening it <paramref name="suppresses"/>.</summary>
        public void Record(Guid ruleId, AlertEngineEvaluation evaluation, bool suppresses)
        {
            if (evaluation.AutoResolveTransition is { Type: ExcursionTransitionType.ExcursionClosed }
                || evaluation.Transition.Type == ExcursionTransitionType.ExcursionClosed)
            {
                Supersession = Supersession.WithClosed(ruleId);
                MayRelease = true;
            }
            else if (evaluation.Transition.Type == ExcursionTransitionType.ExcursionOpened)
                Supersession = Supersession.WithOpened(ruleId, muted: suppresses);
            else if (evaluation.Transition.Type == ExcursionTransitionType.HysteresisResumed)
                MayRelease = true;
        }
    }

    private Task HandleExcursionClosed(
        ExcursionTransition transition,
        Guid tenantId,
        CancellationToken ct) =>
        resolutionHandler.HandleClosedAsync(transition, tenantId, ct);
}
