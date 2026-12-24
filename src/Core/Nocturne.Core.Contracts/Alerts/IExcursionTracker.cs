using Nocturne.Core.Models.Alerts;

namespace Nocturne.Core.Contracts.Alerts;

/// <summary>
/// Describes the possible state transitions for a glucose excursion
/// tracked by <see cref="IExcursionTracker"/>.
/// </summary>
public enum ExcursionTransitionType
{
    /// <summary>No state change occurred.</summary>
    None,

    /// <summary>A new excursion has been opened (condition first met).</summary>
    ExcursionOpened,

    /// <summary>An existing excursion continues (condition still met).</summary>
    ExcursionContinues,

    /// <summary>The condition cleared but the excursion entered hysteresis cool-down.</summary>
    HysteresisStarted,

    /// <summary>The condition re-triggered during hysteresis, resuming the excursion.</summary>
    HysteresisResumed,

    /// <summary>The excursion has been closed (condition cleared and hysteresis expired).</summary>
    ExcursionClosed
}

/// <summary>
/// Result of an excursion evaluation, pairing the
/// <see cref="ExcursionTransitionType"/> with the excursion identifier when applicable.
/// </summary>
/// <param name="Type">The transition that occurred.</param>
/// <param name="ExcursionId">The <see cref="Nocturne.Core.Models.AlertExcursion"/> identifier, if an excursion is active.</param>
/// <param name="CloseReason">When <paramref name="Type"/> is <see cref="ExcursionTransitionType.ExcursionClosed"/>, why the excursion closed. Null for non-close transitions.</param>
/// <param name="OwedAt">
/// For an opening or a close, the stamp its owed work was recorded or taken up at, which its handler
/// settles (<see cref="IAlertRepository.SettleTransitionAsync"/>). A close without one leaves its
/// work owed for the sweep.
/// </param>
/// <param name="Renotify">The open alert to send again after this evaluation; null for none.</param>
public record ExcursionTransition(
    ExcursionTransitionType Type,
    Guid? ExcursionId = null,
    ExcursionCloseReason? CloseReason = null,
    DateTime? OwedAt = null,
    OwedRenotification? Renotify = null);

/// <summary>
/// An alert to send again because a long gap ended its acknowledgement
/// (docs/alerts/engine-semantics.md §6.5.8).
/// </summary>
/// <param name="InstanceId">The excursion's instance that is sent.</param>
/// <param name="At">When the send was recorded as owed, which the caller sends it at and settles.</param>
public sealed record OwedRenotification(Guid InstanceId, DateTime At);

/// <summary>
/// Tracks the state-machine lifecycle of glucose excursions for a single
/// <see cref="Nocturne.Core.Models.AlertRule"/>. Each evaluation advances the
/// excursion through its states: opened, continuing, hysteresis, or closed.
/// </summary>
/// <remarks>
/// Excursion state is persisted via <see cref="Nocturne.Core.Contracts.Repositories.IAlertTrackerRepository"/>
/// so that excursions survive process restarts. Each method that writes throws
/// <see cref="InvalidOperationException"/>, having written nothing, when another process moves the
/// rule's stored state under every attempt.
/// </remarks>
/// <seealso cref="IAlertOrchestrator"/>
public interface IExcursionTracker
{
    /// <summary>
    /// Processes a single condition evaluation of <paramref name="rule"/> and returns the
    /// resulting excursion state transition. The transition is not written, and reads as
    /// <see cref="ExcursionTransitionType.None"/>, when the stored rule no longer matches
    /// <paramref name="rule"/>'s enablement, condition or auto-resolve configuration.
    /// </summary>
    /// <param name="rule">The rule as the evaluation read it.</param>
    /// <param name="conditionMet">Whether the alert condition is currently met.</param>
    /// <param name="autoResolveMet">
    /// Evaluates the rule's auto-resolve tree for this evaluation. Called, under the rule's lease,
    /// only while the rule is idle awaiting re-arm (docs/alerts/engine-semantics.md §6.3);
    /// <see langword="null"/> for a rule without one, which reads as false.
    /// </param>
    /// <returns>An <see cref="ExcursionTransition"/> describing the state change.</returns>
    Task<ExcursionTransition> ProcessEvaluationAsync(
        Nocturne.Core.Models.AlertRuleSnapshot rule,
        bool conditionMet,
        Func<CancellationToken, Task<bool>>? autoResolveMet,
        CancellationToken ct);

    /// <summary>
    /// Closes any active excursion for the rule out-of-band from the per-reading
    /// state machine. Used by auto-resolve, manual close actions, and
    /// rule-disable cleanup. Resets tracker state to <c>idle</c>.
    /// </summary>
    /// <param name="alertRuleId">The rule whose active excursion should be closed.</param>
    /// <param name="reason">Why the excursion is being closed. Stamped on resolved instances.</param>
    /// <returns>
    /// An <see cref="ExcursionTransition"/> of type <see cref="ExcursionTransitionType.ExcursionClosed"/>
    /// with the closed excursion id and <paramref name="reason"/>, or
    /// <see cref="ExcursionTransitionType.None"/> if the rule had no active excursion.
    /// </returns>
    Task<ExcursionTransition> ForceCloseAsync(Guid alertRuleId, ExcursionCloseReason reason, CancellationToken ct);

    /// <summary>
    /// Closes any active excursion of a rule that is off, with reason
    /// <see cref="ExcursionCloseReason.RuleDisabled"/>. A rule turned on again before the close is
    /// written keeps its excursion.
    /// </summary>
    /// <param name="alertRuleId">The rule that was turned off.</param>
    /// <returns>As <see cref="ForceCloseAsync"/>; <see cref="ExcursionTransitionType.None"/> for a rule that is on.</returns>
    Task<ExcursionTransition> CloseDisabledAsync(Guid alertRuleId, CancellationToken ct);

    /// <summary>
    /// Closes any active excursion of a rule whose stored row cannot be read, with reason
    /// <see cref="ExcursionCloseReason.HoldBound"/>. A rule repaired before the close is written keeps
    /// its excursion.
    /// </summary>
    /// <param name="alertRuleId">The rule that cannot be read.</param>
    /// <returns>As <see cref="ForceCloseAsync"/>; <see cref="ExcursionTransitionType.None"/> for a rule that can be read.</returns>
    Task<ExcursionTransition> CloseUnreadableAsync(Guid alertRuleId, CancellationToken ct);

    /// <summary>
    /// Closes the rule's excursion with reason <see cref="ExcursionCloseReason.Hysteresis"/> when
    /// it is in hysteresis and its start is not beyond the clock tolerance ahead, without
    /// evaluating the condition. The periodic counterpart of the expiry check
    /// <see cref="ProcessEvaluationAsync"/> makes on a false evaluation, so a window still
    /// expires when no evaluation arrives.
    /// </summary>
    /// <param name="alertRuleId">The rule whose hysteresis window to check.</param>
    /// <returns>
    /// <see cref="ExcursionTransitionType.ExcursionClosed"/> when the window had elapsed; otherwise
    /// <see cref="ExcursionTransitionType.None"/>.
    /// </returns>
    Task<ExcursionTransition> CloseElapsedHysteresisAsync(Guid alertRuleId, CancellationToken ct);

    /// <summary>
    /// Returns the open excursion id for the rule, or <see langword="null"/>
    /// when the rule is idle. Both <c>active</c> and <c>hysteresis</c>
    /// states count as having an open excursion (the underlying record has
    /// <c>EndedAt IS NULL</c>).
    /// </summary>
    /// <param name="alertRuleId">The rule to query.</param>
    Task<Guid?> GetActiveExcursionIdAsync(Guid alertRuleId, CancellationToken ct);
}
