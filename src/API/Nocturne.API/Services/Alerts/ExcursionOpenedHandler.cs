using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The work an excursion's opening owes (docs/alerts/engine-semantics.md §7): its instance, its
/// dispatch behind Do Not Disturb, and the auto-acknowledge of an info rule; then the record that
/// the work is done (<see cref="IAlertRepository.SettleTransitionAsync"/>). An opening the engine
/// found silent raises its instance and sends nothing (§6.5.6). The opening of a rule that supersedes
/// others then runs <see cref="IAlertSupersessionCheck"/>, which silences the alerts it reaches.
/// </summary>
/// <remarks>
/// Safe to run again for an opening a run that died left unsettled, which is how
/// <see cref="AlertSweepJob"/> re-dispatches it, and for a snooze's re-notification that died,
/// which holds the opening owed (<see cref="IAlertSnoozeService.ResumeAsync"/>): the instance is
/// the one the first run raised (<see cref="IAlertRepository.EnsureInstanceAsync"/>), an instance
/// that run silenced stays silent and is not dispatched, one that reached a channel is not silenced
/// by a scope begun since (<see cref="IAlertRepository.MarkInstanceSuppressedAsync"/>) and stays owed
/// under it while a channel has given no answer, the
/// dispatch sends only the channels still owed
/// (<see cref="IAlertDeliveryService.DispatchAsync"/>), and acknowledging an acknowledged excursion
/// changes nothing. So a re-run of an opening whose dispatch and info acknowledgement both finished
/// sends nothing, acknowledges nothing new, and settles. The payload is built from the context as
/// it is at the run, so a re-dispatch carries the reading it found then, with that reading's time.
/// <para>
/// A close that lands while the sends run has resolved, archived and cleared only what existed
/// before them, so once they return an excursion found ended has its close run again
/// (<see cref="IExcursionResolutionHandler.CloseAgainIfEndedAsync"/>). A late opening that finds its
/// excursion ended does the same, since a run that died after its sends may have left them standing.
/// </para>
/// </remarks>
public interface IExcursionOpenedHandler
{
    /// <remarks>
    /// <c>metBy</c> is what the opening evaluation's true forecast and loop conditions met, stored with the
    /// instance and sent from there (<see cref="AlertPayload.MetBy"/>). A late opening has no evaluation and
    /// passes none; it sends what the instance holds, when the run that died had raised it. <c>late</c> is the sweep finishing an opening its evaluation left owed. A late opening whose
    /// excursion has ended by the time its instance is taken is settled without a send. The
    /// evaluation that opened the excursion sends it even when the same evaluation's auto-resolve
    /// has already closed it; <c>callerCloses</c> is that evaluation, whose close runs once this
    /// returns and so after the sends, and the close is then not run here as well. <c>owedAt</c> is the
    /// stamp the caller recorded or took up the opening's work at, which this settles.
    /// </remarks>
    Task HandleOpenedAsync(
        AlertRuleSnapshot rule, Guid excursionId, DateTime owedAt, SensorContext context, Guid tenantId, bool late,
        IReadOnlyList<AlertMetPoint> metBy, bool callerCloses, CancellationToken ct);
}

internal sealed class ExcursionOpenedHandler(
    IAlertRepository repository,
    IAlertRuleRepository ruleRepository,
    IAlertDeliveryService deliveryService,
    IAlertAcknowledgementService acknowledgementService,
    IExcursionResolutionHandler resolutionHandler,
    IAlertSupersessionCheck supersessionCheck,
    TimeProvider timeProvider,
    ILogger<ExcursionOpenedHandler> logger)
    : IExcursionOpenedHandler
{
    /// <inheritdoc cref="AlertExcursion.AutoAcknowledgedBy"/>
    internal const string AutoAcknowledgedBy = AlertExcursion.AutoAcknowledgedBy;

    public async Task HandleOpenedAsync(
        AlertRuleSnapshot rule, Guid excursionId, DateTime owedAt, SensorContext context, Guid tenantId, bool late,
        IReadOnlyList<AlertMetPoint> metBy, bool callerCloses, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var staysOwed = false;
        var instance = await repository.EnsureInstanceAsync(excursionId, now, whileOpen: late, metBy, ct);

        if (instance is null)
        {
            logger.LogWarning(
                "Excursion {ExcursionId} ended before its late dispatch raised an instance; it is not sent",
                excursionId);
            await resolutionHandler.CloseAgainIfEndedAsync(excursionId, tenantId, ct);
        }
        else if (instance.Silenced)
        {
            logger.LogInformation(
                "Alert instance {InstanceId} for excursion {ExcursionId} is silent while a rule that supersedes it is open; not dispatched",
                instance.Id, excursionId);
        }
        else if (instance.Suppressed)
        {
            logger.LogInformation(
                "Alert instance {InstanceId} for excursion {ExcursionId} was silenced by Do Not Disturb; not dispatched again",
                instance.Id, excursionId);
        }
        else
        {
            var inputs = await RuleSendInputs.ReadAsync(rule.Id, tenantId, repository, ruleRepository, ct);
            var payload = AlertPayloads.Build(
                rule, context, tenantId, excursionId, instance.Id, inputs.Tenant, inputs.ActiveExcursionCount, now);

            (var suppressingScope, staysOwed) = await DndGatedDispatch.DispatchAsync(
                rule, context.ActiveDndScopes, instance.Id, inputs.Channels, payload, repository, deliveryService, logger, ct);

            if (staysOwed)
                logger.LogInformation(
                    "Alert instance {InstanceId} for excursion {ExcursionId} has a send with no answer, which Do Not Disturb (scope {Scope}) holds back; it stays owed",
                    instance.Id, excursionId, suppressingScope);
            else
                logger.LogInformation(
                    "Alert instance {InstanceId} dispatched for excursion {ExcursionId}, rule {RuleName}",
                    instance.Id, excursionId, rule.Name);

            // Info severity is fire-and-forget: deliver once, then acknowledge so the alert
            // renders as acknowledged. broadcast=false avoids racing the alert_acknowledged event
            // against the alert_dispatch just emitted. A silenced instance had no dispatch to
            // follow up, and an acknowledgement would race its suppression history row.
            if (rule.Severity == AlertRuleSeverity.Info && suppressingScope is null)
            {
                await acknowledgementService.AcknowledgeExcursionAsync(
                    tenantId, excursionId, AutoAcknowledgedBy, AlertAcknowledgementAuthority.System,
                    broadcast: false, ct);
            }

            if (!callerCloses)
                await resolutionHandler.CloseAgainIfEndedAsync(excursionId, tenantId, ct);
        }

        if (!staysOwed)
            await repository.SettleTransitionAsync(excursionId, ExcursionTransitionType.ExcursionOpened, owedAt, ct);
        if (rule.Supersedes is { Count: > 0 })
            await supersessionCheck.CheckAsync(ct);
    }
}
