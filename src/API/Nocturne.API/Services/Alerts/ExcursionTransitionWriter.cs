using System.Globalization;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The next change (docs/alerts/engine-semantics.md §5.3) a full evaluation of a rule reported,
/// <see cref="At"/> null when it reported none, and the <see cref="Glucose"/> facts it was
/// computed from, for <see cref="ExcursionTransitionWriter"/> to record with its decision.
/// </summary>
internal readonly record struct NextChange(DateTime? At, string Glucose)
{
    /// <summary>
    /// The glucose facts of <paramref name="context"/>, the only facts a rule that waits for its
    /// next change reads. A value holds for a context only while these match: a reading deleted,
    /// edited or recomputed, or an evaluation that failed or was dropped, leaves a value computed
    /// from other facts. The glucose bucket is in it because evaluation derives the bucket from
    /// the schedule at its own time, so a context that has not derived it never matches one that
    /// has.
    /// </summary>
    public static string GlucoseOf(SensorContext context) => string.Join(
        '|',
        Instant(context.LatestTimestamp),
        Instant(context.LatestReceivedAt),
        context.LatestValue?.ToString(CultureInfo.InvariantCulture),
        context.TrendRate?.ToString(CultureInfo.InvariantCulture),
        context.TrendBucket?.ToString(),
        Instant(context.LastReadingAt),
        context.GlucoseBucket?.ToString());

    private static string? Instant(DateTime? at) => at?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}

/// <summary>
/// What an evaluation decided about the open excursion's acknowledgement
/// (docs/alerts/engine-semantics.md §6.5.8): it <see cref="Ended"/>, and the alert is sent again when
/// <see cref="Renotify"/>, or it stands and its gap runs from <see cref="WatchedUntil"/>.
/// </summary>
internal sealed record AnswerDecision(bool Ended, bool Renotify, DateTime? WatchedUntil, DateTime? RenotifyFrom);

/// <summary>What <see cref="ExcursionTransitionWriter.ApplyAsync"/> wrote.</summary>
/// <param name="Transition">The decision's transition with the host's excursion id.</param>
/// <param name="AutoResolve">The auto-resolve close, when the same evaluation closed an excursion.</param>
/// <param name="StateMoved">
/// Nothing was written because the stored state the decision read has changed, and no other process made
/// this decision, so the caller decides again (<see cref="ExcursionTransitionWriter.UntilStateStandsAsync"/>).
/// </param>
internal sealed record ExcursionWrite(
    ExcursionTransition Transition, ExcursionTransition? AutoResolve, bool StateMoved = false);

/// <summary>
/// Persists a <see cref="TrackerDecision"/>: the excursion rows its transition implies, the rule's
/// tracker state and the sustained-timer deltas of the evaluation that made it, in one transaction
/// (<see cref="IAlertTrackerRepository.ExecuteInTransactionJudgedByCommitAsync{T}"/>). The host owns
/// excursion ids, so the decision's "has an excursion" becomes the prior excursion's id, or
/// the id of the one this write opens.
/// </summary>
internal static class ExcursionTransitionWriter
{
    /// <summary>
    /// How often a rule is evaluated before a pass gives up on it. Each repeat takes another process
    /// that moved the rule's timers, next change or hold between this one's read and its write.
    /// </summary>
    internal const int MaxEvaluations = 5;

    /// <summary>
    /// Runs <paramref name="evaluate"/>, which reads the rule's state afresh each time, until the state
    /// it read still stood when it was written; it returns null when that had moved with no transition
    /// (<see cref="ExcursionWrite.StateMoved"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// It moved every time. The rule is undecided, and the caller must not take it as decided.
    /// </exception>
    public static async Task<T> UntilStateStandsAsync<T>(Guid ruleId, Func<Task<T?>> evaluate)
        where T : class
    {
        for (var evaluations = 0; evaluations < MaxEvaluations; evaluations++)
        {
            if (await evaluate() is { } stands)
                return stands;
        }
        throw new InvalidOperationException(
            $"The stored state of alert rule {ruleId} changed under each of {MaxEvaluations} evaluations");
    }

    /// <summary>
    /// Writes <paramref name="decision"/> against the rule's <paramref name="prior"/> state, and the
    /// <paramref name="timerOps"/> the same evaluation produced. A decision that changes no row and
    /// carries no timer op opens no transaction (<see cref="Changes"/>).
    /// </summary>
    /// <remarks>
    /// <paramref name="autoResolved"/> means the same evaluation's auto-resolve pass closed
    /// whichever excursion the decision left active. The decision's post-state already reflects
    /// that close.
    /// <para>
    /// The caller holds the rule's <see cref="AlertRuleEvaluationGate"/> lease. The write also takes
    /// the rule's transition lock, the backstop <see cref="IAlertTrackerRepository.LockRuleAsync"/>
    /// describes, and re-reads the state under it. A state no longer equal to
    /// <paramref name="prior"/> was written by an overlapping process after this one read it, so the
    /// decision is stale and nothing is written. Where that process made a transition
    /// (<see cref="Transitioned"/>), it has acted on the one this decision would have made, and the
    /// transition is <see cref="ExcursionTransitionType.None"/>.
    /// </para>
    /// <para>
    /// That process need not have decided anything: it may have read an older reading and recorded only a
    /// next change, a hold, or, in the <paramref name="timers"/> this decision read as the rule's stored
    /// sustained state, a run or a not-true instant. So the decision is then not taken as made elsewhere,
    /// which could lose an opening, but reported (<see cref="ExcursionWrite.StateMoved"/>) for the caller
    /// to evaluate again. The smart snooze's timers are left out of the comparison, since no decision
    /// written here reads them.
    /// </para>
    /// <para>
    /// A close with no <paramref name="decidedAgainst"/> is reported the same way after a transition that
    /// left the same excursion open, a move between active and hysteresis: that process did not make the
    /// close, and a rule deleted next would take the open excursion with it.
    /// </para>
    /// <para>
    /// A dropped decision drops its <paramref name="timerOps"/> too. They were made against the same
    /// tree, and a rule edit prunes timers to its new tree under this lock (<see cref="AlertRuleRearm"/>).
    /// </para>
    /// <para>
    /// A decision made against <paramref name="decidedAgainst"/> is stale too once the rule, read
    /// under the same lock, no longer holds those fields, and is dropped the same way. A rule edit
    /// saves the rule under this lock (<see cref="AlertRuleRearm"/>), so an evaluation that loaded
    /// the rule before the edit cannot land a hold, or a next change, the edit cleared. A decision
    /// that does not depend on the rule passes no <paramref name="decidedAgainst"/>.
    /// </para>
    /// <para>
    /// A close that holds only while its rule is off, or cannot be read, passes that check as
    /// <paramref name="onlyWhile"/>. It is dropped the same way once the check, made under that lock,
    /// is false.
    /// </para>
    /// <para>
    /// A full evaluation passes the <paramref name="nextChange"/> it reported, which is written
    /// whenever it differs from the stored one. Any other write leaves the rule's next change
    /// unknown, since it moved state the recorded value was read from.
    /// </para>
    /// <para>
    /// <paramref name="heldTooLong"/> means the evaluation's hold reached the engine's bound
    /// (docs/alerts/engine-semantics.md §6.4), a decision whose only stored change can be
    /// <see cref="TrackerPostState.UpdatedAt"/>, which is what keeps the bound from being reported
    /// again, so it is written.
    /// </para>
    /// <para>
    /// <paramref name="heldBackBy"/> are the rules whose alerts the evaluation found to hold this one back
    /// (docs/alerts/engine-semantics.md §7.1). Null, from a write that is no evaluation, keeps what is recorded.
    /// </para>
    /// <para>
    /// <paramref name="answer"/> is what the evaluation decided about the acknowledgement of the
    /// excursion <paramref name="prior"/> holds, written with the decision only while that excursion
    /// stays open and still holds the answer <paramref name="prior"/> read. The transition carries the
    /// alert it owes (<see cref="ExcursionTransition.Renotify"/>).
    /// </para>
    /// </remarks>
    public static async Task<ExcursionWrite> ApplyAsync(
        IAlertTrackerRepository repository,
        ILogger logger,
        Guid ruleId,
        AlertTrackerState? prior,
        TrackerDecision decision,
        AlertRuleConditions? decidedAgainst,
        DateTime now,
        CancellationToken ct,
        bool autoResolved = false,
        IReadOnlyList<RustTimerOp>? timerOps = null,
        NextChange? nextChange = null,
        bool heldTooLong = false,
        AnswerDecision? answer = null,
        ConditionTimers? timers = null,
        IReadOnlyCollection<Guid>? heldBackBy = null,
        Func<IAlertTrackerRepository, CancellationToken, Task<bool>>? onlyWhile = null)
    {
        if (!Changes(prior, decision, autoResolved || heldTooLong)
            && !AnswerChanges(prior, answer)
            && !HoldBacksMoved(prior, heldBackBy)
            && timerOps is not { Count: > 0 }
            && !(nextChange is not null && NextChangeMoved(prior, nextChange)))
            return new ExcursionWrite(Unwritten(prior, decision), null);

        var written = await repository.ExecuteInTransactionJudgedByCommitAsync(
            (tx, token) => WriteAsync(
                tx, logger, ruleId, prior, decision, decidedAgainst, now, autoResolved, timerOps, nextChange,
                heldTooLong, answer, timers, heldBackBy, onlyWhile, token),
            standsWithoutCheck: attempt => attempt.Stale,
            ct);
        return written.Write;
    }

    /// <summary>
    /// Whether <paramref name="decision"/> changes a stored row. A post-state differing from the
    /// prior one only in <see cref="TrackerPostState.UpdatedAt"/> does not, unless
    /// <paramref name="forced"/>: the readers of <c>UpdatedAt</c> are a hysteresis state with no
    /// start, which adopts it as the start, and the decision that adopts it writes the start, and
    /// the hold bound, whose reaching decision is forced.
    /// </summary>
    private static bool Changes(AlertTrackerState? prior, TrackerDecision decision, bool forced) =>
        decision.Type is not (ExcursionTransitionType.None or ExcursionTransitionType.ExcursionContinues)
        || forced
        || StateChanged(prior, decision.Post);

    private static bool HoldBacksMoved(AlertTrackerState? prior, IReadOnlyCollection<Guid>? heldBackBy) =>
        heldBackBy is not null && !SameRules(prior?.HeldBackBy ?? [], heldBackBy);

    private static bool SameRules(IReadOnlyCollection<Guid> stored, IReadOnlyCollection<Guid> read) =>
        stored.Count == read.Count && stored.All(read.Contains);

    private static bool AnswerChanges(AlertTrackerState? prior, AnswerDecision? answer) =>
        prior?.Answer is { } read && answer is not null
        && (answer.Ended || !SameInstant(answer.WatchedUntil, read.WatchedUntil));

    /// <summary>
    /// Compares with the stored fields as they are, so a stored state the decider read as another
    /// one is rewritten.
    /// </summary>
    private static bool StateChanged(AlertTrackerState? prior, TrackerPostState? post) =>
        post is not null
        && (prior is null
            || post.State != prior.State
            || post.HasExcursion != prior.ActiveExcursionId.HasValue
            || post.HysteresisStartedAt != prior.HysteresisStartedAt
            || post.AwaitingRearm != prior.AwaitingRearm
            || !SameInstant(post.HeldSince, prior.HeldSince)
            || post.HeldFacts != prior.HeldFacts);

    /// <summary>
    /// Whether recording <paramref name="nextChange"/>, or none for a write that is not a full
    /// evaluation, changes what <paramref name="prior"/> holds.
    /// </summary>
    private static bool NextChangeMoved(AlertTrackerState? prior, NextChange? nextChange) =>
        nextChange is { } recorded
            ? prior is not { NextChangeKnown: true }
              || !SameInstant(prior.NextChangeAt, recorded.At)
              || prior.NextChangeGlucose != recorded.Glucose
            : prior is { NextChangeKnown: true };

    private static ExcursionTransition Unwritten(AlertTrackerState? prior, TrackerDecision decision) =>
        decision.Type == ExcursionTransitionType.ExcursionContinues
            ? new ExcursionTransition(decision.Type, prior?.ActiveExcursionId)
            : new ExcursionTransition(ExcursionTransitionType.None);

    private sealed record Written(ExcursionWrite Write, bool Stale = false)
    {
        public static Written Dropped(bool stateMoved = false) =>
            new(new ExcursionWrite(new ExcursionTransition(ExcursionTransitionType.None), null, stateMoved), Stale: true);
    }

    /// <summary>Whether the sustained state a tracker decision reads is the same in both.</summary>
    private static bool Same(ConditionTimers stored, ConditionTimers read) =>
        SameInstants(stored.FirstTrue, read.FirstTrue) && SameInstants(stored.NotTrue, read.NotTrue);

    private static bool SameInstants(
        IReadOnlyDictionary<string, DateTime> stored, IReadOnlyDictionary<string, DateTime> read)
    {
        var decisive = stored.Where(t => !IsSnoozePath(t.Key)).ToList();
        return decisive.Count == read.Keys.Count(path => !IsSnoozePath(path))
               && decisive.All(t => read.TryGetValue(t.Key, out var at) && SameInstant(t.Value, at));
    }

    private static bool IsSnoozePath(string path) =>
        path == AlertConditionTypeNames.SnoozePathRoot
        || path.StartsWith(AlertConditionTypeNames.SnoozePathRoot + "[", StringComparison.Ordinal);

    private static bool Same(AlertTrackerState? stored, AlertTrackerState? prior) =>
        stored is null || prior is null
            ? stored is null && prior is null
            : stored.State == prior.State
              && stored.ActiveExcursionId == prior.ActiveExcursionId
              && stored.AwaitingRearm == prior.AwaitingRearm
              && SameInstant(stored.UpdatedAt, prior.UpdatedAt)
              && SameInstant(stored.HysteresisStartedAt, prior.HysteresisStartedAt)
              && stored.NextChangeKnown == prior.NextChangeKnown
              && SameInstant(stored.NextChangeAt, prior.NextChangeAt)
              && stored.NextChangeGlucose == prior.NextChangeGlucose
              && SameInstant(stored.HeldSince, prior.HeldSince)
              && stored.HeldFacts == prior.HeldFacts
              && SameRules(stored.HeldBackBy, prior.HeldBackBy);

    /// <summary>
    /// Whether what is <paramref name="stored"/> is a transition away from <paramref name="prior"/>. A
    /// rule with no row is idle, so its first row, written by an evaluation that opened nothing, is none.
    /// </summary>
    private static bool Transitioned(AlertTrackerState? stored, AlertTrackerState? prior) =>
        (stored?.State ?? TrackerPostState.Idle) != (prior?.State ?? TrackerPostState.Idle)
        || stored?.ActiveExcursionId != prior?.ActiveExcursionId
        || (stored?.AwaitingRearm ?? false) != (prior?.AwaitingRearm ?? false)
        || !SameInstant(stored?.HysteresisStartedAt, prior?.HysteresisStartedAt);

    /// <summary>Equal to the microsecond, the precision the store keeps.</summary>
    private static bool SameInstant(DateTime? stored, DateTime? wrote) =>
        stored is { } a && wrote is { } b
            ? Math.Abs((a - b).Ticks) < TimeSpan.TicksPerMicrosecond
            : stored is null && wrote is null;

    private static async Task<Written> WriteAsync(
        IAlertTrackerRepository repository,
        ILogger logger,
        Guid ruleId,
        AlertTrackerState? prior,
        TrackerDecision decision,
        AlertRuleConditions? decidedAgainst,
        DateTime now,
        bool autoResolved,
        IReadOnlyList<RustTimerOp>? timerOps,
        NextChange? nextChange,
        bool heldTooLong,
        AnswerDecision? answer,
        ConditionTimers? timers,
        IReadOnlyCollection<Guid>? heldBackBy,
        Func<IAlertTrackerRepository, CancellationToken, Task<bool>>? onlyWhile,
        CancellationToken ct)
    {
        await repository.LockRuleAsync(ruleId, ct);
        if (onlyWhile is not null && !await onlyWhile(repository, ct))
        {
            logger.LogInformation(
                "Alert rule {AlertRuleId} is on or can be read again, or is deleted; its excursion is not closed", ruleId);
            return Written.Dropped();
        }
        if (decidedAgainst is { } conditions && !conditions.HeldBy(await repository.GetRuleAsync(ruleId, ct)))
        {
            logger.LogInformation(
                "Alert rule {AlertRuleId} changed since its evaluation read it; its transition is dropped",
                ruleId);
            return Written.Dropped();
        }
        var current = await repository.GetTrackerStateAsync(ruleId, ct);
        if (Transitioned(current, prior))
        {
            if (decision.Type == ExcursionTransitionType.ExcursionClosed && decidedAgainst is null
                && current?.ActiveExcursionId is { } open && open == prior?.ActiveExcursionId)
            {
                logger.LogInformation(
                    "Alert rule {AlertRuleId} moved between active and hysteresis since its state was read; its close is decided again",
                    ruleId);
                return Written.Dropped(stateMoved: true);
            }
            logger.LogInformation(
                "Tracker state of alert rule {AlertRuleId} changed since it was read; its transition was decided elsewhere",
                ruleId);
            return Written.Dropped();
        }
        if (!Same(current, prior))
        {
            logger.LogInformation(
                "The next change or the hold of alert rule {AlertRuleId} changed since its state was read; it is decided again",
                ruleId);
            return Written.Dropped(stateMoved: true);
        }
        if (timers is not null && !Same(await repository.Timers.GetAllForRuleAsync(ruleId, ct), timers))
        {
            logger.LogInformation(
                "The sustained timers of alert rule {AlertRuleId} changed since its evaluation read them; it is evaluated again",
                ruleId);
            return Written.Dropped(stateMoved: true);
        }

        await ApplyOpsAsync(repository.Timers, ruleId, timerOps, ct);

        var priorId = prior?.ActiveExcursionId;
        Guid? activeId = priorId;
        ExcursionTransition transition;

        switch (decision.Type)
        {
            case ExcursionTransitionType.ExcursionOpened:
                var opened = await repository.CreateExcursionAsync(
                    ruleId, now, decision.Silence, decision.Post?.RenotifyFrom, ct);
                logger.LogInformation(
                    "Excursion {ExcursionId} opened for alert rule {AlertRuleId}", opened.Id, ruleId);
                activeId = opened.Id;
                transition = new ExcursionTransition(decision.Type, opened.Id, OwedAt: now);
                break;

            case ExcursionTransitionType.HysteresisStarted:
                if (priorId is { } started)
                    await repository.SetHysteresisStartedAsync(started, now, ct);
                transition = new ExcursionTransition(decision.Type, priorId);
                break;

            case ExcursionTransitionType.HysteresisResumed:
                if (priorId is { } resumed)
                    await repository.ClearHysteresisAsync(resumed, decision.Post?.RenotifyFrom, ct);
                transition = new ExcursionTransition(decision.Type, priorId);
                break;

            case ExcursionTransitionType.ExcursionClosed:
                await CloseAsync(repository, logger, ruleId, priorId, decision.CloseReason, now, ct);
                activeId = null;
                transition = new ExcursionTransition(decision.Type, priorId, decision.CloseReason, now);
                break;

            case ExcursionTransitionType.ExcursionContinues:
                transition = new ExcursionTransition(decision.Type, priorId);
                break;

            default:
                transition = new ExcursionTransition(ExcursionTransitionType.None);
                break;
        }

        ExcursionTransition? autoResolve = null;
        if (autoResolved && activeId is { } resolved)
        {
            await CloseAsync(repository, logger, ruleId, resolved, ExcursionCloseReason.AutoResolve, now, ct);
            autoResolve = new ExcursionTransition(
                ExcursionTransitionType.ExcursionClosed, resolved, ExcursionCloseReason.AutoResolve, now);
            activeId = null;
        }

        if (activeId is { } answered && answered == priorId && AnswerChanges(prior, answer))
        {
            if (!answer!.Ended)
                await repository.WatchExcursionAsync(answered, prior!.Answer!, answer.WatchedUntil, ct);
            else if (await repository.EndAcknowledgementAsync(
                         answered, prior!.Answer!, now, now - RustAlertEngine.LongGap(), answer.Renotify,
                         answer.RenotifyFrom, ct) is { } instance)
                transition = transition with { Renotify = new OwedRenotification(instance, now) };
            if (answer.Ended)
                logger.LogInformation(
                    "The acknowledgement of excursion {ExcursionId} of alert rule {AlertRuleId} did not outlast a gap in its data",
                    answered, ruleId);
        }

        AlertTrackerState? state = null;
        var nextChangeMoved = NextChangeMoved(prior, nextChange);
        if (decision.Post is { } post
            && (StateChanged(prior, post) || (post.HasExcursion ? activeId : null) != priorId || nextChangeMoved
                || heldTooLong))
        {
            state = new AlertTrackerState
            {
                AlertRuleId = ruleId,
                State = post.State,
                ActiveExcursionId = post.HasExcursion ? activeId : null,
                UpdatedAt = post.UpdatedAt,
                HysteresisStartedAt = post.HysteresisStartedAt,
                AwaitingRearm = post.AwaitingRearm,
                NextChangeAt = nextChange?.At,
                NextChangeKnown = nextChange is not null,
                NextChangeGlucose = nextChange?.Glucose,
                HeldSince = post.HeldSince,
                HeldFacts = post.HeldFacts,
            };
        }
        else if (prior is not null && nextChange is null && nextChangeMoved)
        {
            state = new AlertTrackerState
            {
                AlertRuleId = ruleId,
                State = prior.State,
                ActiveExcursionId = prior.ActiveExcursionId,
                UpdatedAt = prior.UpdatedAt,
                HysteresisStartedAt = prior.HysteresisStartedAt,
                AwaitingRearm = prior.AwaitingRearm,
                HeldSince = prior.HeldSince,
                HeldFacts = prior.HeldFacts,
            };
        }
        if (state is not null)
            await repository.UpsertTrackerStateAsync(state, ct);
        if (HoldBacksMoved(prior, heldBackBy))
            await repository.RecordHoldBacksAsync(ruleId, heldBackBy!, now, ct);

        return new Written(new ExcursionWrite(transition, autoResolve));
    }

    /// <summary>
    /// Runs an <paramref name="evaluate"/> that makes no tracker decision against the rule's stored
    /// sustained state and writes the timer deltas it returns, in one transaction under the rule's
    /// transition lock, so no other process moves that state between the read and the write. It
    /// evaluates nothing when the rule read under that lock no longer holds what the caller read
    /// (<paramref name="evaluatedAgainst"/>).
    /// </summary>
    /// <returns>The evaluation, or null when the rule has changed.</returns>
    public static Task<RustEvaluateNodeResponse?> EvaluateUnderLockAsync(
        IAlertTrackerRepository repository,
        ILogger logger,
        Guid ruleId,
        Func<AlertRule, bool> evaluatedAgainst,
        Func<ConditionTimers, RustEvaluateNodeResponse> evaluate,
        CancellationToken ct) =>
        repository.ExecuteInTransactionAsync(async (tx, token) =>
        {
            await tx.LockRuleAsync(ruleId, token);
            if (await tx.GetRuleAsync(ruleId, token) is not { } rule || !evaluatedAgainst(rule))
            {
                logger.LogInformation(
                    "Alert rule {AlertRuleId} changed since it was read; the evaluation is dropped", ruleId);
                return null;
            }
            var response = evaluate(await tx.Timers.GetAllForRuleAsync(ruleId, token));
            await ApplyOpsAsync(tx.Timers, ruleId, response.TimerOps, token);
            return response;
        }, ct: ct);

    /// <summary>Applies timer deltas in the order the engine executed them.</summary>
    private static async Task ApplyOpsAsync(
        IConditionTimerStore timers, Guid ruleId, IReadOnlyList<RustTimerOp>? ops, CancellationToken ct)
    {
        foreach (var op in ops ?? [])
        {
            if (op.Op == RustTimerOpKind.Set)
                await timers.SetFirstTrueAsync(ruleId, op.Path, op.At, ct);
            else
                await timers.SetNotTrueAsync(ruleId, op.Path, op.At, ct);
        }
    }

    private static async Task CloseAsync(
        IAlertTrackerRepository repository,
        ILogger logger,
        Guid ruleId,
        Guid? excursionId,
        ExcursionCloseReason? reason,
        DateTime now,
        CancellationToken ct)
    {
        if (excursionId is not { } id)
            return;
        await repository.CloseExcursionAsync(id, now, ct);
        logger.LogInformation(
            "Excursion {ExcursionId} closed for alert rule {AlertRuleId}, reason={Reason}", id, ruleId, reason);
    }
}
