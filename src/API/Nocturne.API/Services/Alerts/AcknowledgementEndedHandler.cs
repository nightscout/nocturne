using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Sends an open alert again whose acknowledgement a long gap in the data ended
/// (docs/alerts/engine-semantics.md §6.5.8), through <see cref="AlertRenotifier"/>.
/// </summary>
/// <remarks>
/// The evaluation's write has ended the acknowledgement, recorded the send and held the opening owed
/// (<see cref="Nocturne.Core.Contracts.Repositories.IAlertTrackerRepository.EndAcknowledgementAsync"/>),
/// so the sweep finishes a run that dies here. A send Do Not Disturb stops owes nothing more.
/// </remarks>
public interface IAcknowledgementEndedHandler
{
    Task HandleEndedAsync(
        AlertRuleSnapshot rule, Guid excursionId, OwedRenotification owed, Guid tenantId, CancellationToken ct);
}

internal sealed class AcknowledgementEndedHandler(
    IAlertRepository repository,
    AlertRenotifier renotifier,
    IExcursionResolutionHandler resolutionHandler,
    ILogger<AcknowledgementEndedHandler> logger)
    : IAcknowledgementEndedHandler
{
    public async Task HandleEndedAsync(
        AlertRuleSnapshot rule, Guid excursionId, OwedRenotification owed, Guid tenantId, CancellationToken ct)
    {
        var sent = await renotifier.RenotifyAsync(
            rule, excursionId, owed.InstanceId, owed.At,
            async (renotifyAt, _) =>
            {
                if (renotifyAt is null)
                    await repository.SettleTransitionAsync(
                        excursionId, ExcursionTransitionType.ExcursionOpened, owed.At, ct);
                return QuietEnd.EndedHoldingOpening;
            },
            ct,
            recorded: true);
        if (sent == Renotification.EndedWhileSending)
            await resolutionHandler.CloseAgainIfEndedAsync(excursionId, tenantId, ct);
        if (sent != Renotification.NotSent)
            logger.LogInformation(
                "Excursion {ExcursionId} of rule {RuleName} still holds after a gap in its data; re-notified",
                excursionId, rule.Name);
    }
}
