using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// Repository port for <see cref="AlertTrackerState"/> and <see cref="AlertExcursion"/> persistence.
/// Consumed by <see cref="Nocturne.Core.Contracts.Alerts.IExcursionTracker"/> to track
/// excursion state across evaluations.
/// </summary>
/// <seealso cref="AlertTrackerState"/>
/// <seealso cref="AlertExcursion"/>
/// <seealso cref="AlertRule"/>
/// <seealso cref="Nocturne.Core.Contracts.Alerts.IExcursionTracker"/>
public interface IAlertTrackerRepository
{
    /// <summary>
    /// The rules' sustained timers in the same store. On the repository
    /// <see cref="ExecuteInTransactionAsync{T}"/> hands its work, they write in that transaction.
    /// </summary>
    IConditionTimerStore Timers { get; }

    /// <param name="alertRuleId">The unique identifier of the <see cref="AlertRule"/>.</param>
    /// <returns>The <see cref="AlertTrackerState"/> for the rule, or <c>null</c> if no state has been recorded yet.</returns>
    Task<AlertTrackerState?> GetTrackerStateAsync(
        Guid alertRuleId,
        CancellationToken ct = default);

    /// <summary>
    /// Insert or update the tracker state for a rule.
    /// </summary>
    /// <param name="state">The <see cref="AlertTrackerState"/> to persist.</param>
    Task UpsertTrackerStateAsync(
        AlertTrackerState state,
        CancellationToken ct = default);

    /// <param name="alertRuleId">The unique identifier of the <see cref="AlertRule"/>.</param>
    /// <returns>
    /// The <see cref="AlertRule"/>, or <c>null</c> if not found or its condition type, severity or
    /// scope class names no member, which is not evaluated.
    /// </returns>
    Task<AlertRule?> GetRuleAsync(
        Guid alertRuleId,
        CancellationToken ct = default);

    /// <summary>
    /// Opens an excursion, recording on it that the host owes the work its opening calls for until
    /// <see cref="Nocturne.Core.Contracts.Alerts.IAlertRepository.SettleTransitionAsync"/> clears it
    /// (docs/alerts/engine-semantics.md §7).
    /// </summary>
    /// <param name="alertRuleId">The <see cref="AlertRule"/> that triggered the excursion.</param>
    /// <param name="startedAt">UTC time when the excursion began.</param>
    /// <param name="silence">
    /// The silence of an excursion that opened silent (docs/alerts/engine-semantics.md §6.5.6), so its
    /// opening sends nothing, recorded with its event on the alarm's timeline; null for an opening that is not.
    /// </param>
    /// <param name="renotifyFrom">
    /// The repeat clock the engine started at the opening, as it returned it; null for a rule
    /// without repeats or a silent opening.
    /// </param>
    /// <returns>The newly created <see cref="AlertExcursion"/>.</returns>
    Task<AlertExcursion> CreateExcursionAsync(
        Guid alertRuleId,
        DateTime startedAt,
        ExcursionSilence? silence,
        DateTime? renotifyFrom,
        CancellationToken ct = default);

    /// <summary>The excursion with <paramref name="excursionId"/>, or <c>null</c> if there is none.</summary>
    /// <param name="excursionId">The unique identifier of the <see cref="AlertExcursion"/>.</param>
    Task<AlertExcursion?> GetExcursionAsync(
        Guid excursionId,
        CancellationToken ct = default);

    /// <summary>
    /// Close an excursion by setting its <c>EndedAt</c> timestamp, recording that the host owes the
    /// work its close calls for, as <see cref="CreateExcursionAsync"/> does for its opening.
    /// </summary>
    /// <param name="excursionId">The unique identifier of the <see cref="AlertExcursion"/> to close.</param>
    /// <param name="endedAt">UTC time when the excursion ended.</param>
    Task CloseExcursionAsync(
        Guid excursionId,
        DateTime endedAt,
        CancellationToken ct = default);

    /// <summary>
    /// Record the start of hysteresis on an excursion.
    /// </summary>
    /// <param name="excursionId">The unique identifier of the <see cref="AlertExcursion"/>.</param>
    /// <param name="hysteresisStartedAt">UTC time when hysteresis began.</param>
    Task SetHysteresisStartedAsync(
        Guid excursionId,
        DateTime hysteresisStartedAt,
        CancellationToken ct = default);

    /// <summary>
    /// Clears the hysteresis timestamp on an excursion that resumed from hysteresis, and stores the
    /// repeat clock the engine returned for the resume (docs/alerts/engine-semantics.md §6.5.7).
    /// </summary>
    /// <param name="excursionId">The unique identifier of the <see cref="AlertExcursion"/>.</param>
    /// <param name="renotifyFrom">The engine's repeat clock after the resume; null without one.</param>
    Task ClearHysteresisAsync(
        Guid excursionId,
        DateTime? renotifyFrom,
        CancellationToken ct = default);

    /// <summary>
    /// Stores where a gap under the excursion's acknowledgement runs from, as the engine returned it
    /// (docs/alerts/engine-semantics.md §6.5.8), while the excursion still holds the answer the
    /// evaluation read.
    /// </summary>
    /// <param name="excursionId">The open excursion.</param>
    /// <param name="read">Its answer as the evaluation read it.</param>
    /// <param name="watchedUntil">The engine's value; null for none.</param>
    Task WatchExcursionAsync(
        Guid excursionId,
        ExcursionAnswer read,
        DateTime? watchedUntil,
        CancellationToken ct = default);

    /// <summary>
    /// Ends the excursion's acknowledgement and its members' older mutes after a long gap
    /// (docs/alerts/engine-semantics.md §6.5.8), while the excursion still holds the answer the
    /// evaluation read: one that landed since stands. A snooze or silence that changed since leaves the
    /// acknowledgement to the next evaluation, since this one counted on its end to send the alert. Their
    /// events on the alarm's timeline are marked ended.
    /// </summary>
    /// <param name="excursionId">The open excursion.</param>
    /// <param name="read">Its answer as the evaluation read it.</param>
    /// <param name="endedAt">When the evaluation ended it.</param>
    /// <param name="mutedBy">A mute made after this was made inside the gap, or landed since, and stands.</param>
    /// <param name="renotify">
    /// Whether the alert is sent again. The send is then recorded at <paramref name="endedAt"/> and holds
    /// the excursion's opening owed, so the sweep finishes a run that dies.
    /// </param>
    /// <param name="renotifyFrom">The engine's repeat clock after it; null without one.</param>
    /// <returns>
    /// The instance to send, or null: nothing is sent, the answer changed, or the opening has raised no
    /// instance yet and sends the alert itself.
    /// </returns>
    Task<Guid?> EndAcknowledgementAsync(
        Guid excursionId,
        ExcursionAnswer read,
        DateTime endedAt,
        DateTime mutedBy,
        bool renotify,
        DateTime? renotifyFrom,
        CancellationToken ct = default);

    /// <summary>
    /// Whether the rule exists and is off, read for a rule <see cref="GetRuleAsync"/> cannot read as
    /// well. The default is for a store that holds no such rule.
    /// </summary>
    async Task<bool> IsDisabledAsync(Guid alertRuleId, CancellationToken ct = default) =>
        await GetRuleAsync(alertRuleId, ct) is { IsEnabled: false };

    /// <summary>
    /// Holds <paramref name="alertRuleId"/>'s transition lock until the transaction
    /// (<see cref="ExecuteInTransactionAsync{T}"/>) it is taken in ends. Every writer of the rule's
    /// tracker state already holds the API's in-process per-rule lease
    /// (<c>AlertRuleEvaluationGate</c>) across read, decide and write, so no writer in the same
    /// process changes the state under another. This lock is a backstop for a second API process
    /// briefly overlapping the first, such as a pod being drained while its replacement starts. Call
    /// it on the repository the transaction hands its work. The default, for a store no other
    /// process shares, takes nothing.
    /// </summary>
    /// <param name="alertRuleId">The rule whose transition is about to be written.</param>
    Task LockRuleAsync(Guid alertRuleId, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Runs <paramref name="work"/> in one database transaction, so the writes it makes through
    /// the repository it is handed commit or roll back together. That repository runs on the
    /// transaction; calls on this one outside it each run on their own. The default, for a store
    /// with no transactions, hands over this repository and runs the work as is.
    /// </summary>
    /// <remarks>
    /// <paramref name="work"/> can run more than once when the store retries a transient failure.
    /// Each attempt starts from the store's committed rows, not from what an earlier attempt read
    /// or wrote. A commit that landed but reported failure runs the work again.
    /// </remarks>
    Task<T> ExecuteInTransactionAsync<T>(
        Func<IAlertTrackerRepository, CancellationToken, Task<T>> work,
        CancellationToken ct = default) => work(this, ct);

    /// <summary>
    /// <see cref="ExecuteInTransactionAsync{T}"/> for a compare-and-set <paramref name="work"/>: one
    /// that re-checks under the rule's lock what it read, so a replay of an attempt that committed
    /// finds that changed and writes nothing. A commit that reported failure is judged by whether the
    /// attempt's own transaction committed, which no later writer can change, and a committed
    /// attempt's result is returned instead of running the work again.
    /// </summary>
    /// <param name="work">The attempt. It runs again from the start on a transient failure.</param>
    /// <param name="standsWithoutCheck">
    /// Whether the result is one a replay would return again, such as an attempt that found the state
    /// changed and wrote nothing, so it stands without asking whether the commit landed.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    Task<T> ExecuteInTransactionJudgedByCommitAsync<T>(
        Func<IAlertTrackerRepository, CancellationToken, Task<T>> work,
        Func<T, bool> standsWithoutCheck,
        CancellationToken ct = default) => work(this, ct);
}
