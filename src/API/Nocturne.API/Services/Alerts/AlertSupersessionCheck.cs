using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Asks the engine whether each open alert that can be silent is silent now, and acts on its answer
/// (docs/alerts/engine-semantics.md §6.5.6). A silence that began is stored, the alert's pending chat
/// deliveries expire and its alarm clears. A silence that ended is cleared, and re-notified at once
/// when the engine says so (<see cref="AlertRenotifier"/>).
/// </summary>
/// <remarks>
/// The open set can change only when an excursion opens or closes, and a release in hysteresis waits
/// for the excursion to resume, so the opened handler, an evaluation pass that closed or resumed an
/// excursion and a retired rule run the check, and every sweep runs it last, for a check a run did not
/// finish and for a relation an edit changed. Each write holds only while its row is as the engine read it, so
/// overlapping checks act once. A failure is logged and left to the next check.
/// </remarks>
public interface IAlertSupersessionCheck
{
    Task CheckAsync(CancellationToken ct);
}

internal sealed class AlertSupersessionCheck(
    IAlertRepository repository,
    ExcursionLifecycle lifecycle,
    AlertRenotifier renotifier,
    IExcursionResolutionHandler resolutionHandler,
    ISignalRBroadcastService broadcastService,
    IEngineAlarmRelay alarmRelay,
    ITenantAccessor tenantAccessor,
    TimeProvider timeProvider,
    ILogger<AlertSupersessionCheck> logger)
    : IAlertSupersessionCheck
{
    private readonly HashSet<Guid> _refusedPolicies = [];

    public async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            var supersession = await repository.GetSupersessionAsync(ct);
            var candidates = await repository.GetSupersessionCandidatesAsync(supersession.Superseded, ct);
            var wire = RustEnvelopeMapper.BuildSupersession(supersession)!;
            foreach (var candidate in candidates)
                await ActAsync(candidate, wire, ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex) || ex is RustAlertEngineException)
        {
            logger.LogWarning(ex, "The supersession check of tenant {TenantId} did not finish; the sweep runs it again",
                tenantAccessor.TenantId);
        }
    }

    private async Task ActAsync(SupersessionCandidate alert, RustSupersession supersession, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var response = lifecycle.ActUnderStoredPolicy(
            ExcursionLifecycle.Tracker(
                open: true, alert.HysteresisStartedAt, alert.AcknowledgedAt, alert.SnoozedUntil, alert.SnoozeCount,
                now, alert.SilencedAt, alert.RenotifyCount),
            new RustLifecycleAction { Type = RustLifecycleActionType.Supersession, Supersession = supersession },
            now,
            alert.AlertRuleId,
            alert.Renotify,
            out var refused);
        if (refused && _refusedPolicies.Add(alert.AlertRuleId))
            logger.LogWarning(
                "The engine refuses the stored repeat policy of rule {AlertRuleId}; its alerts are released without it until the rule is saved again",
                alert.AlertRuleId);

        switch (response.Transition!.Type)
        {
            case RustLifecycleOutcome.Silenced:
                if (await repository.SilenceExcursionAsync(
                        alert.ExcursionId, new ExcursionSilence(now, response.SupersededBy), ct))
                    await SilencedAsync(alert, ct);
                break;

            case RustLifecycleOutcome.SilenceEnded:
                if (await repository.EndSilenceAsync(
                        alert.ExcursionId, alert.SilencedAt!.Value, now, alert.HysteresisStartedAt, renotifyAt: null, level: 0,
                        renotifyFrom: null, mutedBy: null, ct)
                    != QuietEnd.Lost)
                    await BroadcastAsync("alert_released", alert);
                break;

            case RustLifecycleOutcome.Renotify:
                await ReleaseAsync(alert, response.Transition.Level, response.Tracker?.RenotifyFrom, now, ct);
                break;
        }
    }

    private async Task SilencedAsync(SupersessionCandidate alert, CancellationToken ct)
    {
        if (alert.InstanceId is { } instanceId)
            await repository.ExpirePendingDeliveriesAsync([instanceId], ct);
        await alarmRelay.ClearIfQuietAsync([alert.ExcursionId], ct);
        await BroadcastAsync("alert_silenced", alert);
        logger.LogInformation(
            "Excursion {ExcursionId} of rule {AlertRuleId} is silent while a rule that supersedes it is open",
            alert.ExcursionId, alert.AlertRuleId);
    }

    /// <summary>
    /// A release of an alert whose rule is gone, off or unreadable, or whose opening has raised no
    /// instance yet, ends the silence without a send: the owed opening sends a new alert itself.
    /// </summary>
    private async Task ReleaseAsync(
        SupersessionCandidate alert, int level, DateTime? renotifyFrom, DateTime now, CancellationToken ct)
    {
        var silencedSince = alert.SilencedAt!.Value;
        var rule = await repository.GetRuleAsync(alert.AlertRuleId, ct);
        if (alert.InstanceId is not { } instanceId
            || rule is null
            || !rule.IsEnabled
            || rule.Unreadable != AlertRuleUnreadableValues.None)
        {
            if (await repository.EndSilenceAsync(
                    alert.ExcursionId, silencedSince, now, alert.HysteresisStartedAt, renotifyAt: null, level: 0,
                    renotifyFrom: null, mutedBy: null, ct) != QuietEnd.Lost)
                await BroadcastAsync("alert_released", alert);
            return;
        }

        var sent = await renotifier.RenotifyAsync(
            rule.Rule, alert.ExcursionId, instanceId, now,
            (renotifyAt, mutedBy) => repository.EndSilenceAsync(
                alert.ExcursionId, silencedSince, now, alert.HysteresisStartedAt, renotifyAt, level, renotifyFrom, mutedBy, ct),
            ct);
        await BroadcastAsync("alert_released", alert);
        if (sent == Renotification.EndedWhileSending)
            await resolutionHandler.CloseAgainIfEndedAsync(alert.ExcursionId, tenantAccessor.TenantId, ct);
        if (sent != Renotification.NotSent)
        {
            logger.LogInformation(
                "Excursion {ExcursionId} of rule {RuleName} is no longer silent; re-notified",
                alert.ExcursionId, rule.Rule.Name);
        }
    }

    private Task BroadcastAsync(string eventName, SupersessionCandidate alert) =>
        broadcastService.BroadcastAlertEventAsync(eventName, new
        {
            tenantId = tenantAccessor.TenantId,
            excursionId = alert.ExcursionId,
            instanceId = alert.InstanceId,
            alertRuleId = alert.AlertRuleId,
        });
}
