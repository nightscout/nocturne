using Nocturne.Core.Models.Alerts;

namespace Nocturne.Core.Contracts.Alerts;

/// <summary>
/// Service for acknowledging active alert instances, silencing further escalation
/// until a new excursion begins.
/// </summary>
/// <seealso cref="IAlertOrchestrator"/>
public interface IAlertAcknowledgementService
{
    /// <summary>
    /// Acknowledges all active alert instances for the specified tenant, halting
    /// escalation delivery for those instances. An alert that opened after the acknowledgement was given
    /// (<see cref="AcknowledgementOrigin.GivenBefore"/>) is left as it is, because nobody has answered it. So is
    /// one whose earlier acknowledgement or mute a long gap in the data ended after that time.
    /// </summary>
    /// <param name="tenantId">The tenant whose alerts should be acknowledged.</param>
    /// <param name="acknowledgedBy">Identifier of the user or system performing the acknowledgement.</param>
    /// <param name="ct">Stops the acknowledgement.</param>
    /// <param name="origin">What the client said about where the acknowledgement came from, if anything.</param>
    /// <returns>The excursions the acknowledgement answers, including those someone had already acknowledged.</returns>
    Task<IReadOnlyList<Guid>> AcknowledgeAllAsync(
        Guid tenantId, string acknowledgedBy, CancellationToken ct, AcknowledgementOrigin? origin = null);

    /// <summary>
    /// The one acknowledgement decision for a single excursion. A caller whose authority includes
    /// <c>alerts.readwrite</c> acknowledges it for everyone: every unresolved instance is silenced and
    /// escalation stops, while the excursion stays open for hysteresis. Any other member mutes it for
    /// themselves: later deliveries skip that member's in-app notifications and registered client
    /// devices until the excursion closes, and nobody else's escalation changes.
    /// </summary>
    /// <remarks>
    /// Authority is the member behind the credential, not only the credential: a device grant carries
    /// <c>device.notify</c> but not <c>alerts.readwrite</c>, so a token that falls short is judged
    /// again on the subject's own membership, and an owner's Companion still acknowledges for
    /// everyone. <see cref="AlertAcknowledgementAuthority.System"/> always acknowledges for everyone.
    /// </remarks>
    /// <param name="tenantId">The tenant that owns the excursion (defence-in-depth check).</param>
    /// <param name="excursionId">The excursion to acknowledge or mute.</param>
    /// <param name="acknowledgedBy">
    /// Identifier of the user or system performing the acknowledgement. System
    /// callers use the <c>"system:&lt;reason&gt;"</c> convention so the audit
    /// trail can parse the source (e.g. <c>"system:auto-ack-on-trigger"</c>).
    /// </param>
    /// <param name="caller">The authority the acknowledgement is made with.</param>
    /// <param name="broadcast">
    /// When false, suppresses the <c>alert_acknowledged</c> SignalR broadcast — used by the
    /// auto-ack-on-trigger flow which immediately follows an <c>alert_dispatch</c> for the same
    /// excursion the FE has not yet rendered.
    /// </param>
    /// <param name="ct">Stops the acknowledgement.</param>
    /// <param name="origin">
    /// What the client said about where the acknowledgement came from, if anything. A mute keeps it too, for
    /// the member who muted.
    /// </param>
    /// <returns>
    /// Which outcome applied. An excursion someone already acknowledged reads as
    /// <see cref="AlertAcknowledgementOutcome.Acknowledged"/> whoever asks, and one the caller already muted as
    /// <see cref="AlertAcknowledgementOutcome.Muted"/>, however old the answer is.
    /// </returns>
    Task<AlertAcknowledgementOutcome> AcknowledgeExcursionAsync(
        Guid tenantId,
        Guid excursionId,
        string acknowledgedBy,
        AlertAcknowledgementAuthority caller,
        bool broadcast,
        CancellationToken ct,
        AcknowledgementOrigin? origin = null);

    /// <summary>
    /// Whether an acknowledgement made with <paramref name="caller"/> would acknowledge for everyone
    /// rather than mute for the caller: the decision <see cref="AcknowledgeExcursionAsync"/> applies,
    /// so a client can label the action before it is pressed.
    /// </summary>
    Task<bool> AcknowledgesForEveryoneAsync(
        Guid tenantId, AlertAcknowledgementAuthority caller, CancellationToken ct);

    /// <summary>
    /// Whether <paramref name="caller"/> is an alert screen, such as a TV, that was connected without
    /// <c>alerts.readwrite</c>, and so may not answer an alert at all. Anyone in the room holds
    /// its remote, so it acts with what it was given and not with what its owner may do.
    /// <see cref="AcknowledgeExcursionAsync"/> refuses it with an <see cref="AlertScreenOnlyShowsException"/>.
    /// </summary>
    Task<bool> IsScreenThatOnlyShowsAsync(
        Guid tenantId, AlertAcknowledgementAuthority caller, CancellationToken ct);
}
