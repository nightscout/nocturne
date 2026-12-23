using System.Text.Json;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts.Engines;

/// <summary>
/// <see cref="IAlertEvaluationEngine"/> implementation backed by the Rust engine
/// (crates/nocturne-alerts-core) over the nocturne_alerts FFI. The engine is stateless
/// between calls: this adapter reads the rule's persisted state (sustained timers and tracker state
/// via <see cref="IAlertTrackerRepository"/>) and threads it through the envelope. A rule
/// evaluation and an auto-resolve pass persist their tracker decision and timer deltas together
/// through <see cref="ExcursionTransitionWriter"/>, which drops both when the rule or its state changed
/// since it was read; one dropped for its timers is evaluated again (<see cref="UntilTimersStandAsync"/>).
/// <see cref="EvaluateSnoozeAsync"/> makes no tracker decision, and is evaluated and written under the
/// rule's transition lock.
/// </summary>
/// <remarks>
/// Excursion identity: the FFI tracker uses opaque ordinals and this host owns the GUIDs, so
/// only "has an active excursion" crosses the boundary (<see cref="RustEnvelopeMapper.BuildTracker"/>).
/// </remarks>
internal sealed class RustBackedAlertEngine(
    IAlertTrackerRepository trackerRepository,
    AlertRuleEvaluationGate gate,
    AlertEngineErrors errors,
    ConditionVersionLog conditionLog,
    NotTrueRecordingFloor notTrueFloor,
    ICanonicalGlucoseService canonicalGlucose,
    TimeProvider timeProvider,
    ILogger<RustBackedAlertEngine> logger)
    : IAlertEvaluationEngine
{
    /// <summary>
    /// How often a rule is evaluated before a pass gives up on it. Each repeat takes another process
    /// that moved the rule's timers between this one's read and its write.
    /// </summary>
    internal const int MaxEvaluations = 5;

    /// <summary>
    /// Runs <paramref name="evaluate"/>, which reads the rule's state afresh each time, until the timers
    /// it read still stood when it was written; it returns null when they had moved.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// They moved every time. The rule is undecided, and the caller must not take it as decided.
    /// </exception>
    private static async Task<T> UntilTimersStandAsync<T>(Guid ruleId, Func<Task<T?>> evaluate)
        where T : class
    {
        for (var evaluations = 0; evaluations < MaxEvaluations; evaluations++)
        {
            if (await evaluate() is { } stands)
                return stands;
        }
        throw new InvalidOperationException(
            $"The sustained timers of alert rule {ruleId} changed under each of {MaxEvaluations} evaluations");
    }

    /// <inheritdoc/>
    public async Task<AlertEngineEvaluation> EvaluateRuleAsync(
        AlertRuleSnapshot rule,
        SensorContext context,
        AlertEngineOptions options,
        CancellationToken ct)
    {
        using var lease = await gate.AcquireAsync(rule.Id, ct);
        return await UntilTimersStandAsync(rule.Id, () => EvaluateRuleOnceAsync(rule, context, options, ct));
    }

    private async Task<AlertEngineEvaluation?> EvaluateRuleOnceAsync(
        AlertRuleSnapshot rule,
        SensorContext context,
        AlertEngineOptions options,
        CancellationToken ct)
    {
        var ruleRow = await trackerRepository.GetRuleAsync(rule.Id, ct);
        if (ruleRow is null)
        {
            logger.LogWarning("Alert rule {AlertRuleId} not found; skipping evaluation", rule.Id);
            var nodeOnly = EvaluateRuleNodeWithoutTracker(rule, context);
            return new AlertEngineEvaluation
            {
                ConditionMet = nodeOnly,
                Transition = new ExcursionTransition(ExcursionTransitionType.None),
            };
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var stored = await trackerRepository.Timers.GetAllForRuleAsync(rule.Id, ct);
        var timers = notTrueFloor.Raise(stored);
        var trackerState = await trackerRepository.GetTrackerStateAsync(rule.Id, ct);
        var arrivals = await ReadArrivalsAsync(trackerState?.Answer, context, ct);

        // Auto-resolve off re-arms a rule, so a rule that waits for its re-arm keeps its tree when the read of
        // the deleted rules failed.
        var deletedRules = context.DeletedAlertRulesUnread && trackerState?.AwaitingRearm == true
            ? null
            : context.DeletedAlertRules;

        var (response, result) = errors.Track("evaluate", () =>
        {
            var response = RustAlertEngine.Evaluate(
                RustEnvelopeMapper.BuildRule(
                    ruleRow, opening: trackerState?.ActiveExcursionId is null, deletedRules: deletedRules),
                RustEnvelopeMapper.BuildContext(context),
                now,
                RustEnvelopeMapper.BuildTimers(timers.FirstTrue),
                RustEnvelopeMapper.BuildTracker(trackerState),
                options.IncludeLeafValues,
                RustEnvelopeMapper.BuildTimers(timers.NotTrue),
                RustEnvelopeMapper.BuildSupersession(options.Supersession),
                arrivals);
            return (response, RustAlertEngine.GetRuleResult(response, options.IncludeLeafValues));
        });

        if (result.Skipped)
        {
            // The envelope rejects a body that does not parse before evaluating it, so this is
            // reached only if the two checks disagree; the orchestrator logs rejections.
            if (conditionLog.FirstFor(rule.Id, rule.ConditionType, rule.ConditionParams))
            {
                logger.LogWarning(
                    "Rust engine skipped alert rule {AlertRuleId}: its condition tree cannot be evaluated; the rule is skipped until it is edited",
                    rule.Id);
            }
            return new AlertEngineEvaluation { Skipped = true };
        }

        var heldFacts = HeldFacts.Format(result.UnknownFacts?.Select(f => new HeldFact(f.Fact, f.Reason)));
        var decision = new TrackerDecision(
            RustEnvelopeMapper.TransitionFromWire(result.Transition!.Value),
            result.CloseReason is { } reason ? RustEnvelopeMapper.CloseReasonFromWire(reason) : null,
            RustEnvelopeMapper.PostStateFromWire(response.Tracker!, heldFacts),
            result.Silent ? new ExcursionSilence(now, response.SupersededBy) : null);
        // The engine decided on the row read under the lease, which an edit can have changed
        // since the snapshot was loaded.
        var write = await ExcursionTransitionWriter.ApplyAsync(
            trackerRepository, logger, rule.Id, trackerState, decision, AlertRuleConditions.Of(ruleRow), now, ct,
            result.AutoResolved, result.TimerOps, RecordedNextChange(rule, result, context, now), result.HeldTooLong,
            new AnswerDecision(
                result.AcknowledgementEnded,
                result.Renotify is { AfterGap: true },
                response.Tracker!.WatchedUntil,
                response.Tracker.RenotifyFrom),
            stored);
        if (write.TimersMoved)
            return null;

        return new AlertEngineEvaluation
        {
            ConditionMet = result.Root!.Value,
            ConditionUnknown = result.Unknown,
            UnknownFacts = result.UnknownFacts?.Select(f => new HeldFact(f.Fact, f.Reason)).ToList() ?? [],
            HeldTooLong = result.HeldTooLong,
            Transition = write.Transition,
            AutoResolveTransition = write.AutoResolve,
            LeafValues = options.IncludeLeafValues
                ? result.Leaves!.ToDictionary(l => l.LeafId, l => l.Unknown ? null : (bool?)l.Value)
                : null,
            NextChangeAt = result.NextChangeAt,
            ClockAnomalies = result.ClockAnomaly?
                .Select(a => new ClockAnomaly(a.Fact, TimeSpan.FromMilliseconds(a.AheadMs)))
                .ToList() ?? [],
            MetBy = RustEnvelopeMapper.MetByFromWire(result.MetBy, context.LatestOutsideSensorRange),
        };
    }

    /// <inheritdoc/>
    public async Task<bool> HoldsAsync(AlertRuleSnapshot rule, SensorContext context, CancellationToken ct)
    {
        using var lease = await gate.AcquireAsync(rule.Id, ct);

        if (await trackerRepository.GetRuleAsync(rule.Id, ct) is not { } ruleRow
            || await trackerRepository.GetTrackerStateAsync(rule.Id, ct) is not { ActiveExcursionId: not null } state)
            return false;
        var timers = notTrueFloor.Raise(await trackerRepository.Timers.GetAllForRuleAsync(rule.Id, ct));

        try
        {
            var result = errors.Track("evaluate", () => RustAlertEngine.GetRuleResult(
                RustAlertEngine.Evaluate(
                    RustEnvelopeMapper.BuildRule(ruleRow, deletedRules: context.DeletedAlertRules),
                    RustEnvelopeMapper.BuildContext(context),
                    timeProvider.GetUtcNow().UtcDateTime,
                    RustEnvelopeMapper.BuildTimers(timers.FirstTrue),
                    RustEnvelopeMapper.BuildTracker(state),
                    notTrue: RustEnvelopeMapper.BuildTimers(timers.NotTrue))));
            return result is { Skipped: false, Root: true, AutoResolved: false };
        }
        catch (RustAlertEngineException ex)
        {
            logger.LogDebug(ex, "Alert rule {AlertRuleId} cannot be evaluated, so whether it still holds is not known", rule.Id);
            return false;
        }
    }

    /// <summary>How long one batch of readings can take to store.</summary>
    private static readonly TimeSpan BatchSpread = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The readings with a value that were stored with the context's, which can fill the gap since the
    /// reading an answered alert's rule was last judged on (docs/alerts/engine-semantics.md §6.5.8): an
    /// uploader that was offline sends them in one batch, and only its newest is evaluated. A reading
    /// stored before the batch had an evaluation of its own, which could not judge the rule on it. Read
    /// only when the gap is over <see cref="RustAlertEngine.LongGap"/>, and not when it is over
    /// <see cref="AlertReadings.UsableReadingLookback"/>, which no batch that counts can fill.
    /// </summary>
    private async Task<List<RustArrival>?> ReadArrivalsAsync(
        ExcursionAnswer? answer, SensorContext context, CancellationToken ct)
    {
        if (answer is null || context is not { LatestTimestamp: { } newest, LatestReceivedAt: { } receivedAt })
            return null;
        var since = answer.WatchedUntil ?? answer.At;
        if (newest - since <= RustAlertEngine.LongGap() || newest - since > AlertReadings.UsableReadingLookback)
            return null;
        return (await canonicalGlucose.GetRecentAsync(since, ct))
            .Where(r => r.Timestamp > since && r.Timestamp < newest
                        && r.CreatedAt >= receivedAt - BatchSpread && AlertReadings.HasValue(r))
            .Select(r => new RustArrival(
                DateTime.SpecifyKind(r.Timestamp, DateTimeKind.Utc), DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc)))
            .ToList();
    }

    /// <summary>
    /// The next change to record for <paramref name="rule"/>: only one of a rule that
    /// <see cref="RuleTrees.WaitsForNextChange"/> or <see cref="RuleTrees.FollowsTargetRange"/> is ever
    /// read, so no other is written, and none
    /// from a library that does not report it (<see cref="RustAlertEngine.ReportsNextChange()"/>). A
    /// target range that could have moved between the context's read and <paramref name="now"/> is a change
    /// already due, which the engine does not report, since the context names no later one.
    /// </summary>
    private NextChange? RecordedNextChange(
        AlertRuleSnapshot rule, RustRuleResult result, SensorContext context, DateTime now)
    {
        try
        {
            return LibraryReportsNextChange()
                   && (RuleTrees.WaitsForNextChange(rule) || RuleTrees.FollowsTargetRange(rule))
                ? new NextChange(
                    context.TargetRangeHoldsUntil is { } until && until <= now ? until : result.NextChangeAt,
                    NextChange.GlucoseOf(context))
                : null;
        }
        catch (RustAlertEngineException ex)
        {
            logger.LogWarning(ex,
                "The engine could not read the condition trees of rule {AlertRuleId}; its next change is not recorded",
                rule.Id);
            return null;
        }
    }

    private static int _warnedOfNoNextChange;

    /// <summary>
    /// <see cref="RustAlertEngine.ReportsNextChange()"/>, warning the first time in the process
    /// that it does not.
    /// </summary>
    private bool LibraryReportsNextChange()
    {
        if (RustAlertEngine.ReportsNextChange())
            return true;
        if (Interlocked.Exchange(ref _warnedOfNoNextChange, 1) == 0)
        {
            logger.LogWarning(
                "The alert engine library {Version} does not report next changes; the sweep evaluates every wall-clock rule on every run",
                RustAlertEngine.Version());
        }
        return false;
    }

    /// <inheritdoc/>
    public async Task<bool> EvaluateSnoozeAsync(
        Guid ruleId,
        JsonElement conditions,
        SensorContext context,
        CancellationToken ct)
    {
        if (RuleReferenceResolver.ReadsDeletedRule(RuleTrees.SnoozeLeaves(conditions), context.DeletedAlertRules))
            return false;

        using var lease = await gate.AcquireAsync(ruleId, ct);

        var response = await ExcursionTransitionWriter.EvaluateUnderLockAsync(
            trackerRepository, logger, ruleId,
            rule => SmartSnoozeConditions.SameConditions(SmartSnoozeConditions.StoredConditions(rule.ClientConfiguration), conditions),
            timers => RustAuxiliaryEvaluation.EvaluateNode(
                errors, ruleId, SmartSnoozeConditions.ConditionTree(conditions),
                Conditions.AlertConditionTypeNames.SnoozePathRoot,
                context, timeProvider.GetUtcNow().UtcDateTime, notTrueFloor.Raise(timers)),
            ct);
        return response is { Value: true };
    }

    /// <inheritdoc/>
    public async Task<ExcursionTransition> EvaluateAutoResolveAsync(
        AlertRuleSnapshot rule,
        SensorContext context,
        CancellationToken ct)
    {
        using var lease = await gate.AcquireAsync(rule.Id, ct);
        return await UntilTimersStandAsync(rule.Id, () => EvaluateAutoResolveOnceAsync(rule, context, ct));
    }

    private async Task<ExcursionTransition?> EvaluateAutoResolveOnceAsync(
        AlertRuleSnapshot rule,
        SensorContext context,
        CancellationToken ct)
    {
        var state = await trackerRepository.GetTrackerStateAsync(rule.Id, ct);
        if (!RustAuxiliaryEvaluation.AttemptsAutoResolve(rule, state)
            || RuleReferenceResolver.ReadsDeletedRule(
                RuleTrees.AutoResolveLeaves(rule.AutoResolveParams), context.DeletedAlertRules))
            return new ExcursionTransition(ExcursionTransitionType.None);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var stored = await trackerRepository.Timers.GetAllForRuleAsync(rule.Id, ct);
        var outcome = RustAuxiliaryEvaluation.AutoResolve(
            errors, rule, context, now, notTrueFloor.Raise(stored), state, logger);

        var decision = outcome.Close ?? new TrackerDecision(ExcursionTransitionType.None, null, null);
        var write = await ExcursionTransitionWriter.ApplyAsync(
            trackerRepository, logger, rule.Id, state, decision, AlertRuleConditions.Of(rule), now, ct,
            timerOps: outcome.Node?.TimerOps, timers: stored);
        return write.TimersMoved ? null : write.Transition;
    }

    /// <summary>
    /// Evaluates the condition tree of a rule whose row is gone, without touching the tracker or
    /// persisting timer deltas: the rule's timers were deleted with it, and a timer row written
    /// for it would have no rule to belong to.
    /// </summary>
    private bool EvaluateRuleNodeWithoutTracker(AlertRuleSnapshot rule, SensorContext context)
    {
        var wire = Conditions.AlertConditionTypeNames.ToWireString(rule.ConditionType);
        var node = RustEnvelopeMapper.ParseJson(
            RustEnvelopeMapper.WrapPayload(wire, rule.ConditionParams));
        var response = RustAuxiliaryEvaluation.EvaluateNode(
            errors, rule.Id, node, wire, context, timeProvider.GetUtcNow().UtcDateTime,
            ConditionTimers.None);
        return response.Value!.Value;
    }
}
