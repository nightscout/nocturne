using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Moves a rule's excursion through idle → active → hysteresis → idle. Each call
/// loads the rule's state, asks an <see cref="IExcursionDecider"/> what happens, and persists
/// the answer through <see cref="ExcursionTransitionWriter"/>, all under the rule's
/// <see cref="AlertRuleEvaluationGate"/> lease, and again while another process moves that state
/// without a transition (<see cref="ExcursionTransitionWriter.UntilStateStandsAsync"/>).
/// </summary>
/// <remarks>
/// The decider is the engine: the Rust tracker (see <c>AddAlertEvaluationEngine</c>).
/// </remarks>
/// <seealso cref="IExcursionTracker"/>
/// <seealso cref="IAlertTrackerRepository"/>
public class ExcursionTracker : IExcursionTracker
{
    private readonly IAlertTrackerRepository _repository;
    private readonly AlertRuleEvaluationGate _gate;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ExcursionTracker> _logger;

    internal ExcursionTracker(
        IAlertTrackerRepository repository,
        AlertRuleEvaluationGate gate,
        TimeProvider timeProvider,
        ILogger<ExcursionTracker> logger,
        IExcursionDecider decider)
    {
        _repository = repository;
        _gate = gate;
        _timeProvider = timeProvider;
        _logger = logger;
        Decider = decider;
    }

    internal IExcursionDecider Decider { get; }

    /// <summary>
    /// <see cref="IExcursionTracker.ProcessEvaluationAsync"/> with no rule to check the decision
    /// against: a seam for tests and the parity corpus, which drive the tracker without a snapshot.
    /// </summary>
    internal Task<ExcursionTransition> ProcessEvaluationAsync(
        Guid alertRuleId,
        bool conditionMet,
        Func<CancellationToken, Task<bool>>? autoResolveMet,
        CancellationToken ct) =>
        ProcessEvaluationAsync(alertRuleId, null, conditionMet, autoResolveMet, ct);

    /// <inheritdoc/>
    /// <remarks>The check is made under the rule's transition lock (<see cref="ExcursionTransitionWriter"/>).</remarks>
    public Task<ExcursionTransition> ProcessEvaluationAsync(
        AlertRuleSnapshot rule,
        bool conditionMet,
        Func<CancellationToken, Task<bool>>? autoResolveMet,
        CancellationToken ct) =>
        ProcessEvaluationAsync(rule.Id, AlertRuleConditions.Of(rule), conditionMet, autoResolveMet, ct);

    private async Task<ExcursionTransition> ProcessEvaluationAsync(
        Guid alertRuleId,
        AlertRuleConditions? decidedAgainst,
        bool conditionMet,
        Func<CancellationToken, Task<bool>>? autoResolveMet,
        CancellationToken ct)
    {
        // A concurrent evaluation of the same rule waits on the lease and re-reads the committed
        // state. Unleased, both would open an excursion and dispatch off it.
        using var lease = await _gate.AcquireAsync(alertRuleId, ct);

        var rule = await _repository.GetRuleAsync(alertRuleId, ct);
        if (rule == null)
        {
            _logger.LogWarning("Alert rule {AlertRuleId} not found; skipping evaluation", alertRuleId);
            return new ExcursionTransition(ExcursionTransitionType.None);
        }

        return await DecideAsync(
            alertRuleId,
            async (state, now) =>
            {
                var resolveMet = AwaitsRearm(state) && autoResolveMet is not null && await autoResolveMet(ct);
                return Decider.Process(alertRuleId, state, conditionMet, resolveMet, now);
            },
            decidedAgainst, onlyWhile: null, ct);
    }

    /// <inheritdoc/>
    public async Task<ExcursionTransition> CloseElapsedHysteresisAsync(Guid alertRuleId, CancellationToken ct)
    {
        using var lease = await _gate.AcquireAsync(alertRuleId, ct);

        var rule = await _repository.GetRuleAsync(alertRuleId, ct);
        if (rule is null)
            return new ExcursionTransition(ExcursionTransitionType.None);

        return await DecideAsync(
            alertRuleId,
            (state, now) => Task.FromResult(Decider.CloseElapsedHysteresis(alertRuleId, state, now)),
            decidedAgainst: null, onlyWhile: null, ct);
    }

    /// <inheritdoc/>
    public Task<ExcursionTransition> ForceCloseAsync(
        Guid alertRuleId,
        ExcursionCloseReason reason,
        CancellationToken ct) =>
        ForceCloseAsync(alertRuleId, null, reason, onlyWhile: null, ct);

    /// <inheritdoc/>
    public Task<ExcursionTransition> CloseDisabledAsync(Guid alertRuleId, CancellationToken ct) =>
        ForceCloseAsync(
            alertRuleId, null, ExcursionCloseReason.RuleDisabled,
            (repository, token) => repository.IsDisabledAsync(alertRuleId, token), ct);

    /// <inheritdoc/>
    public Task<ExcursionTransition> CloseUnreadableAsync(Guid alertRuleId, CancellationToken ct) =>
        ForceCloseAsync(
            alertRuleId, null, ExcursionCloseReason.HoldBound,
            async (repository, token) => await repository.GetRuleAsync(alertRuleId, token) is null, ct);

    /// <summary>
    /// <see cref="IExcursionTracker.ForceCloseAsync"/> for a close an evaluation of
    /// <paramref name="rule"/> decided: it is dropped if the rule no longer reads as
    /// <paramref name="rule"/> when it is written (<see cref="ExcursionTransitionWriter"/>).
    /// </summary>
    public Task<ExcursionTransition> ForceCloseAsync(
        AlertRuleSnapshot rule,
        ExcursionCloseReason reason,
        CancellationToken ct) =>
        ForceCloseAsync(rule.Id, AlertRuleConditions.Of(rule), reason, onlyWhile: null, ct);

    private async Task<ExcursionTransition> ForceCloseAsync(
        Guid alertRuleId,
        AlertRuleConditions? decidedAgainst,
        ExcursionCloseReason reason,
        Func<IAlertTrackerRepository, CancellationToken, Task<bool>>? onlyWhile,
        CancellationToken ct)
    {
        using var lease = await _gate.AcquireAsync(alertRuleId, ct);

        return await DecideAsync(
            alertRuleId,
            (state, now) => Task.FromResult(Decider.ForceClose(alertRuleId, state, reason, now)),
            decidedAgainst, onlyWhile, ct);
    }

    /// <inheritdoc/>
    public async Task<Guid?> GetActiveExcursionIdAsync(Guid alertRuleId, CancellationToken ct) =>
        ActiveExcursionOf(await _repository.GetTrackerStateAsync(alertRuleId, ct));

    /// <summary>Whether a state reads as idle awaiting re-arm (docs/alerts/engine-semantics.md §6.3).</summary>
    internal static bool AwaitsRearm(AlertTrackerState? state) =>
        TrackerPostState.Of(state) is { State: TrackerPostState.Idle, AwaitingRearm: true };

    /// <summary>The open excursion of a state that reads as active or in hysteresis.</summary>
    internal static Guid? ActiveExcursionOf(AlertTrackerState? state) =>
        TrackerPostState.Of(state)?.State is TrackerPostState.Active or TrackerPostState.Hysteresis
            ? state!.ActiveExcursionId
            : null;

    private Task<ExcursionTransition> DecideAsync(
        Guid alertRuleId,
        Func<AlertTrackerState?, DateTime, Task<TrackerDecision>> decide,
        AlertRuleConditions? decidedAgainst,
        Func<IAlertTrackerRepository, CancellationToken, Task<bool>>? onlyWhile,
        CancellationToken ct) =>
        ExcursionTransitionWriter.UntilStateStandsAsync(alertRuleId, async () =>
        {
            var state = await _repository.GetTrackerStateAsync(alertRuleId, ct);
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var decision = await decide(state, now);
            return await PersistAsync(alertRuleId, state, decision, decidedAgainst, now, onlyWhile, ct);
        });

    /// <returns>The transition, or null when <paramref name="state"/> no longer stands.</returns>
    private async Task<ExcursionTransition?> PersistAsync(
        Guid alertRuleId,
        AlertTrackerState? state,
        TrackerDecision decision,
        AlertRuleConditions? decidedAgainst,
        DateTime now,
        Func<IAlertTrackerRepository, CancellationToken, Task<bool>>? onlyWhile,
        CancellationToken ct)
    {
        if (state is not null && !TrackerPostState.IsKnown(state.State))
        {
            _logger.LogWarning(
                "Alert rule {AlertRuleId} has an unknown tracker state {State}; read as {ReadAs}",
                alertRuleId, state.State, TrackerPostState.Of(state)!.State);
        }
        var write = await ExcursionTransitionWriter.ApplyAsync(
            _repository, _logger, alertRuleId, state, decision, decidedAgainst, now, ct, onlyWhile: onlyWhile);
        return write.StateMoved ? null : write.Transition;
    }
}
