using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Asks the engine whether an interval repeat is due on each open alert nobody has answered, and
/// sends the ones that are (docs/alerts/engine-semantics.md §6.5.7) through
/// <see cref="AlertRenotifier"/>, at the level the engine gave each.
/// </summary>
/// <remarks>
/// The repeat is owed work, as a lapse's and a release's re-notification are: the write that advances
/// the count records the send and holds the opening owed, and holds only while the rows are as the
/// engine read them, so overlapping checks send once. Every sweep runs the check; a repeat that is not
/// sent stays due for the next. A clock the engine starts on an alert that had none is stored with
/// nothing sent. An alert whose rule's stored policy the engine refuses is skipped, with one warning
/// for the rule each sweep; any other failure is logged and left to the next sweep.
/// </remarks>
public interface IAlertRepeatCheck
{
    Task CheckAsync(CancellationToken ct);
}

internal sealed class AlertRepeatCheck(
    IAlertRepository repository,
    ExcursionLifecycle lifecycle,
    AlertRenotifier renotifier,
    IExcursionResolutionHandler resolutionHandler,
    ITenantAccessor tenantAccessor,
    TimeProvider timeProvider,
    ILogger<AlertRepeatCheck> logger)
    : IAlertRepeatCheck
{
    public async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            var refused = new HashSet<Guid>();
            foreach (var candidate in await repository.GetRepeatCandidatesAsync(ct))
                await RepeatIfDueAsync(candidate, refused, ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex) || ex is RustAlertEngineException)
        {
            logger.LogWarning(ex, "The repeat check of tenant {TenantId} did not finish; the sweep runs it again",
                tenantAccessor.TenantId);
        }
    }

    /// <summary>
    /// Repeats <paramref name="alert"/> when it is due. <paramref name="refused"/> collects the rules whose stored policy
    /// the engine refused in this check, so that each is warned of once.
    /// </summary>
    private async Task RepeatIfDueAsync(RepeatCandidate alert, HashSet<Guid> refused, CancellationToken ct)
    {
        if (AlertRenotify.FromStored(alert.Renotify) is not { } renotify)
            return;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        RustTrackerActResponse response;
        try
        {
            response = lifecycle.Act(
                ExcursionLifecycle.Tracker(
                    open: true, alert.HysteresisStartedAt, acknowledgedAt: null, alert.SnoozedUntil, alert.SnoozeCount,
                    now, silencedAt: null, alert.RenotifyCount, alert.RenotifyFrom),
                new RustLifecycleAction { Type = RustLifecycleActionType.Repeat },
                now,
                alert.AlertRuleId,
                RustEnvelopeMapper.BuildRenotify(renotify));
        }
        catch (RustAlertEngineException ex) when (ex.IsRenotifyRejection)
        {
            if (refused.Add(alert.AlertRuleId))
                logger.LogWarning(ex,
                    "The engine refuses the stored repeat policy of rule {AlertRuleId}; its alerts are not repeated until the rule is saved again",
                    alert.AlertRuleId);
            return;
        }
        var renotifyFrom = response.Tracker?.RenotifyFrom;
        if (response.Transition!.Type != RustLifecycleOutcome.Renotify)
        {
            if (alert.RenotifyFrom is null && renotifyFrom is { } started)
                await repository.StartRepeatClockAsync(alert, started, ct);
            return;
        }

        var rule = await repository.GetRuleAsync(alert.AlertRuleId, ct);
        if (rule is null || !rule.IsEnabled || rule.Unreadable != AlertRuleUnreadableValues.None)
            return;

        var (count, level) = (response.Transition.Count, response.Transition.Level);
        var sent = await renotifier.RenotifyAsync(
            rule.Rule, alert.ExcursionId, alert.InstanceId, now,
            async (renotifyAt, _) => renotifyAt is { } at
                ? await repository.RecordRepeatAsync(alert, count, level, at, renotifyFrom ?? at, ct)
                : QuietEnd.Ended,
            ct,
            repeat: true);
        if (sent == Renotification.EndedWhileSending)
            await resolutionHandler.CloseAgainIfEndedAsync(alert.ExcursionId, tenantAccessor.TenantId, ct);
        if (sent != Renotification.NotSent)
        {
            logger.LogInformation(
                "Excursion {ExcursionId} of rule {RuleName} is unanswered; sent repeat {Count} at level {Level}",
                alert.ExcursionId, rule.Rule.Name, count, level);
        }
    }
}
