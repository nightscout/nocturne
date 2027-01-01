using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.Core.Contracts.Alerts;

/// <summary>
/// Manages the lifecycle of individual alert deliveries: dispatching notifications
/// through the rule's flat channel list and recording their outcome.
/// </summary>
/// <seealso cref="IAlertOrchestrator"/>
/// <seealso cref="AlertPayload"/>
public interface IAlertDeliveryService
{
    /// <summary>
    /// Dispatches the alert payload to every channel in <paramref name="channels"/> that the
    /// instance's dispatch still owes, so it can be called again for the same instance after a
    /// call that did not finish. One <c>alert_deliveries</c> row is written per channel before the
    /// provider call so the audit trail is complete even on provider failure.
    /// </summary>
    /// <remarks>
    /// Owed delivery is judged per send: a call sends only what the instance's latest send left owed.
    /// That send is the opening until a re-notification starts, and from then the re-notification
    /// (<c>alert_instances.renotified_at</c>, written before its rows), so only the rows written at or
    /// after its start count. A channel is owed when it has no such row, or its row is still
    /// <c>pending</c> (written, and the process died before its provider answered, or the provider took
    /// the alert and that could not be saved or confirmed, so such a call can send it twice). A row
    /// <c>delivered</c>, <c>failed</c> (which only <see cref="RetryAsync"/> sends again) or
    /// <c>expired</c> is done. Each call picks the level again, so a <c>pending</c> row the call does
    /// not send is no longer owed: the call settles it <c>failed</c>, without a provider call, unless a
    /// report of its send settled it first. The reason is that the channel was muted for the excursion
    /// when any channel of the row is. Failing that, it is that the channel was removed from the rule
    /// when a channel of the row is owed and another row answers it, which is an extra row of a
    /// duplicate channel that a rule save dropped. Otherwise it is that the level became reachable
    /// again, which covers a row of a channel above the level the call sends at and a row whose place
    /// another row of the same type and destination already answered. A <c>pending</c> row of a channel
    /// no longer among the rule's channels is settled <c>failed</c> too, with the reason that the
    /// channel was removed from the rule. A channel removed by one save and added again by another has
    /// a new id, so a channel is also known by its type and destination
    /// (<see cref="ChannelDestinations.Key"/>): a row of a deleted channel is a row of every channel
    /// of the rule now holding its type and destination. It counts for each of them: a <c>delivered</c>
    /// or <c>failed</c> one means none is owed, and a <c>pending</c> one is reused by the first of
    /// them in sort order while the others are not owed, since channels of one type and destination
    /// reach the same place. A row matching no channel of the rule is settled as removed. A muted
    /// channel's row is not revived by an unmute; a later re-notification writes a fresh row when the
    /// channel is owed. With nothing owed it sends nothing, not even the broadcast; otherwise the broadcast and
    /// the alarm go out again with the sends. A chat-bot row stays <c>pending</c> until the bot
    /// reports it, so such a call can send a chat message twice: the safe way to fail. For the same
    /// reason a row a call settles may have been sent, so no reason says it was not.
    /// An instance already resolved, by a close that ran while its opening was still owed, is not
    /// dispatched.
    /// </remarks>
    /// <param name="alertInstanceId">The alert instance the deliveries belong to.</param>
    /// <param name="channels">The rule's channel list (typically empty when the rule was created with no opt-in delivery surface).</param>
    /// <param name="payload">The <see cref="AlertPayload"/> rendered into each delivery.</param>
    /// <param name="ct">Stops the dispatch.</param>
    Task DispatchAsync(
        Guid alertInstanceId,
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        AlertPayload payload,
        CancellationToken ct);

    /// <summary>
    /// Dispatches the payload again, with new delivery rows, whatever the instance was sent before,
    /// to every channel at the level of its latest re-notification: the re-notification of an alert
    /// still standing when its snooze lapses, its silence ends or its repeat interval passes.
    /// </summary>
    Task RenotifyAsync(
        Guid alertInstanceId,
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        AlertPayload payload,
        CancellationToken ct);

    /// <summary>
    /// Test-fire dispatch path. Creates a synthetic <c>alert_instances</c> row marked
    /// <c>is_test=true</c> and sends through the rule's channels using the same provider
    /// chain as a real fire. The instance is excluded from active-alerts queries; deliveries
    /// are tagged so History can render the test-fire log distinctly. Used by the editor's
    /// Test Fire CTA and the per-row Test action.
    /// </summary>
    /// <param name="alertRuleId">The rule whose channels are being tested.</param>
    /// <param name="channels">Channels to fire through (typically the rule's saved channels; for dry-run flows the editor passes its in-memory list).</param>
    /// <param name="payload">A <see cref="AlertPayload"/> rendered by the caller — name is conventionally prefixed with <c>"[Test] "</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The id of the test instance, which its delivery rows hang from, and the channels it did not
    /// send because they do not deliver. A channel not sent keeps its delivery row, recorded failed.
    /// </returns>
    Task<AlertTestFire> TestFireAsync(
        Guid alertRuleId,
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        AlertPayload payload,
        CancellationToken ct);

    /// <summary>
    /// Dry-run test fire for the editor on an unsaved rule. Broadcasts <c>alert_test_fire</c>
    /// and dispatches to providers, but writes no <c>alert_instances</c> or
    /// <c>alert_deliveries</c> rows — there is no rule to attribute them to. Use
    /// <see cref="TestFireAsync"/> for saved rules.
    /// </summary>
    /// <returns>The channels it did not send because they do not deliver, with their state.</returns>
    Task<IReadOnlyList<AlertChannelNotSent>> TestFireDryRunAsync(
        IReadOnlyList<AlertRuleChannelSnapshot> channels,
        AlertPayload payload,
        CancellationToken ct);

    /// <summary>
    /// Records a successful delivery with optional platform-specific identifiers for
    /// future reference (e.g., editing or threading follow-up messages). A delivery already
    /// failed, by a chat bot that stopped or by the sweep's expiry, becomes delivered: the message is in the chat.
    /// </summary>
    Task MarkDeliveredAsync(Guid deliveryId, string? platformMessageId, string? platformThreadId, CancellationToken ct);

    /// <summary>
    /// <see cref="MarkDeliveredAsync"/> as this instance's own bot reports it: a delivery through Nocturne Relay
    /// then counts for the relay, as <see cref="MarkRelayFailedAsync"/> counts against it. The count is the whole
    /// instance's, so the report of a tenant's credential does not enter it.
    /// </summary>
    Task MarkRelayDeliveredAsync(Guid deliveryId, string? platformMessageId, string? platformThreadId, CancellationToken ct);

    /// <summary>
    /// Records a failed delivery attempt with the error details. A delivery that is no longer
    /// <c>pending</c> keeps the state it reached. A chat delivery is sent again when
    /// <paramref name="failure"/> and the rule's severity call for it (<see cref="ChatRetry.NextAt"/>), and
    /// its alert goes to the fallback channels at once (<see cref="FallBackAsync"/>).
    /// </summary>
    Task MarkFailedAsync(Guid deliveryId, string error, ChatSendFailure failure, CancellationToken ct);

    /// <summary>
    /// Records that the platform failed a message it had first accepted, as WhatsApp does in a status
    /// webhook outside the customer service window. That status can land before the sender's own report
    /// of the send, and the failure then stands against the send report for the same message. A failure
    /// that names no message, such as a dispatch timeout, does not: the send report replaces it. A delivery
    /// that another message of it reached stays delivered.
    /// </summary>
    Task MarkSentMessageFailedAsync(
        Guid deliveryId, string platformMessageId, string error, ChatSendFailure failure, CancellationToken ct);

    /// <summary>
    /// Records a failed delivery that Nocturne Relay says it could not send through its own fault (a
    /// transport or relay error, or a send that timed out at the relay), which counts against the
    /// relay as <see cref="MarkFailedAsync"/> does not. Only this instance's own bot may say so.
    /// </summary>
    Task MarkRelayFailedAsync(Guid deliveryId, string error, ChatSendFailure failure, CancellationToken ct);

    /// <summary>
    /// Sends a failed chat delivery again once its next try is due, on the same row, with the glucose of
    /// <paramref name="current"/>. It ends its tries instead when the alert was answered, ended or sent again
    /// since, or the channel was removed from the rule or muted. Sends it once, however many callers ask.
    /// </summary>
    Task RetryAsync(Guid deliveryId, SensorContext current, CancellationToken ct);

    /// <summary>
    /// Sends the alert of a chat delivery to the tenant's fallback channels, with
    /// <paramref name="reason"/> (a wire name of the API's <c>RelayFallbackReason</c>), once per send
    /// of the alert: not when another of its deliveries fell back since the send began, nor once the
    /// alert is resolved, acknowledged, snoozed or silenced. A delivery of another channel type, a test,
    /// or, with <paramref name="onlyWhilePending"/>, one that has a status does nothing. One through Nocturne
    /// Relay that falls back while pending counts against the relay: it never answered.
    /// </summary>
    /// <returns>Whether it fell back.</returns>
    Task<bool> FallBackAsync(Guid deliveryId, string reason, bool onlyWhilePending, CancellationToken ct);

    /// <summary>
    /// Sends a fallback delivery that is still <c>pending</c> and was never handed to its channel: one
    /// whose process stopped after it was written and before it was sent. Sends it once, however many
    /// callers ask. One whose alert is by then resolved, acknowledged, snoozed or silenced is not sent
    /// and settles as <c>expired</c>.
    /// </summary>
    Task DispatchFallbackAsync(Guid deliveryId, CancellationToken ct);
}
