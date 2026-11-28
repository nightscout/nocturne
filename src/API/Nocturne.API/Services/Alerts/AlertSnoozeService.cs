using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Services.Alerts;

/// <inheritdoc cref="IAlertSnoozeService"/>
/// <remarks>
/// Suppression itself is not enforced here: <see cref="AlertDeliveryService.DispatchAsync"/> is
/// the gate every delivery passes, and the continuous surfaces (the device active-intents
/// snapshot, the Home Assistant reconnect replay) read <see cref="AlertSnooze"/> directly. The
/// engine decides every snooze and every lapse (<see cref="ExcursionLifecycle"/>); Do Not Disturb,
/// the rule being disabled or unreadable, and the payload stay with the host and gate the send.
/// </remarks>
internal sealed class AlertSnoozeService(
    INocturneDbContextFactory contextFactory,
    ITenantAccessor tenantAccessor,
    IAlertRepository repository,
    IAlertRuleRepository ruleRepository,
    IAlertDeliveryService deliveryService,
    ISensorContextEnricher contextEnricher,
    ICanonicalGlucoseService canonicalGlucose,
    ISignalRBroadcastService broadcastService,
    IEngineAlarmRelay alarmRelay,
    IExcursionResolutionHandler resolutionHandler,
    ExcursionLifecycle lifecycle,
    TimeProvider timeProvider,
    ILogger<AlertSnoozeService> logger)
    : IAlertSnoozeService
{
    public async Task<SnoozeOutcome> SnoozeAsync(Guid instanceId, int minutes, CancellationToken ct)
    {
        var tenantId = tenantAccessor.TenantId;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        await using var db = await contextFactory.CreateAsync(ct);

        var instance = await db.AlertInstances
            .Include(i => i.AlertExcursion)
                .ThenInclude(e => e!.AlertRule)
            .OfCondition(includeTest: true)
            .FirstOrDefaultAsync(i => i.Id == instanceId, ct);

        if (instance is null)
            return new SnoozeOutcome(SnoozeResult.NotFound);

        var response = lifecycle.Act(
            TrackerOf(instance, now),
            new RustLifecycleAction
            {
                Type = RustLifecycleActionType.Snooze,
                Minutes = minutes,
                ClientConfiguration = instance.AlertExcursion?.AlertRule?.ClientConfiguration,
            },
            now);
        switch (response.Transition!.Refusal)
        {
            case RustLifecycleRefusal.NoOpenExcursion:
                return new SnoozeOutcome(SnoozeResult.NotActive);
            case RustLifecycleRefusal.SnoozeLimit:
                return new SnoozeOutcome(SnoozeResult.LimitReached);
        }

        ExcursionLifecycle.Store(response, instance);
        var until = instance.SnoozedUntil!.Value;
        await db.SaveChangesAsync(ct);

        // A chat-bot delivery still pending would otherwise be picked up by the bot's poll
        // mid-snooze; the resume dispatch creates fresh rows.
        await repository.ExpirePendingDeliveriesAsync([instanceId], ct);

        await broadcastService.BroadcastAlertEventAsync("alert_snoozed", new
        {
            tenantId,
            excursionId = instance.AlertExcursionId,
            instanceId,
            snoozedUntil = until,
        });

        await alarmRelay.ClearIfQuietAsync([instance.AlertExcursionId], ct);

        logger.LogInformation(
            "Alert instance {InstanceId} snoozed until {SnoozedUntil} (count {Count})",
            instanceId, until, instance.SnoozeCount);

        return new SnoozeOutcome(SnoozeResult.Snoozed, until);
    }

    public async Task<bool> ResumeAsync(Guid instanceId, CancellationToken ct)
    {
        var tenantId = tenantAccessor.TenantId;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        AlertInstanceEntity? instance;
        await using (var db = await contextFactory.CreateAsync(ct))
        {
            instance = await db.AlertInstances
                .AsNoTracking()
                .Include(i => i.AlertExcursion)
                    .ThenInclude(e => e!.AlertRule)
                .OfCondition(includeTest: true)
                .FirstOrDefaultAsync(i => i.Id == instanceId, ct);
        }

        if (instance?.SnoozedUntil is not { } lapsed || AlertSnooze.IsSnoozed(lapsed, now))
            return false;

        var excursion = instance.AlertExcursion;
        var ruleEntity = excursion?.AlertRule;
        if (excursion is null || ruleEntity is null)
        {
            await repository.EndLapsedSnoozeAsync(instance.Id, lapsed, renotifyAt: null, ct);
            return false;
        }

        // The caller has decided against extending the snooze, so the lapse is decided under the
        // default policy, which never extends: what is left is whether the alert still stands.
        var lapse = lifecycle.Act(
            TrackerOf(instance, now),
            new RustLifecycleAction
            {
                Type = RustLifecycleActionType.SnoozeLapsed,
                ConditionType = AlertConditionTypeNames.ToWireString(AlertRuleMapper.Readable(ruleEntity.ConditionType)),
            },
            now);
        if (lapse.Transition!.Type == RustLifecycleOutcome.None)
            return false;

        if (lapse.Transition.Type != RustLifecycleOutcome.Renotify
            || !ruleEntity.IsEnabled
            || !AlertRuleMapper.IsReadable(ruleEntity))
        {
            await repository.EndLapsedSnoozeAsync(instance.Id, lapsed, renotifyAt: null, ct);
            return false;
        }

        // Same freshness bar as the sweep's snooze context: a stale value would describe a patient
        // who may have moved on, so the re-notification carries no reading instead.
        var latest = (await AlertReadings.SelectAsync(canonicalGlucose, now, ct)).Selected;
        var fresh = latest is not null && now - latest.Timestamp <= AlertRuleGlucoseFreshness.Default
            ? latest
            : null;
        var trend = fresh is null ? default : await ReadingTrend.ForAsync(fresh, canonicalGlucose, ct);
        var baseContext = new SensorContext
        {
            LatestValue = fresh?.Mgdl.ToDecimal(),
            LatestTimestamp = fresh?.Timestamp,
            TrendRate = trend.Rate,
            TrendBucket = trend.Bucket,
            LastReadingAt = latest?.Timestamp,
            LatestSource = fresh is null ? null : ReadingSource.Of(fresh),
        };

        var rule = AlertRuleMapper.ToSnapshot(ruleEntity);

        // The enricher is only consulted for the active DND scopes. If the store cannot be read the
        // alert is delivered: missing a still-standing alert is the worse error.
        var context = baseContext;
        try
        {
            context = await contextEnricher.EnrichAsync(baseContext, [rule], ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogError(ex,
                "Failed to enrich context for snooze resume of instance {InstanceId}; delivering without DND check",
                instanceId);
        }

        if (DndSuppressionGate.SuppressingScope(rule, context.ActiveDndScopes) is { } scope)
        {
            logger.LogInformation(
                "Snooze on alert instance {InstanceId} lapsed while DND (scope {Scope}) covers rule {RuleName}; not re-notifying",
                instanceId, scope, rule.Name);
            await repository.EndLapsedSnoozeAsync(instance.Id, lapsed, renotifyAt: null, ct);
            return false;
        }

        var inputs = await RuleSendInputs.ReadAsync(rule.Id, tenantId, repository, ruleRepository, ct);
        var payload = AlertPayloads.Build(
            rule, baseContext, tenantId, excursion.Id, instance.Id, inputs.Tenant, inputs.ActiveExcursionCount, now);

        var end = await repository.EndLapsedSnoozeAsync(instance.Id, lapsed, now, ct);
        if (end == LapsedSnoozeEnd.Lost)
        {
            logger.LogInformation(
                "The lapsed snooze on alert instance {InstanceId} was ended or replaced by another run or a new snooze; not re-notifying",
                instanceId);
            return false;
        }

        await deliveryService.RenotifyAsync(instance.Id, inputs.Channels, payload, ct);
        await resolutionHandler.CloseAgainIfEndedAsync(excursion.Id, tenantId, ct);
        if (end == LapsedSnoozeEnd.EndedHoldingOpening)
            await repository.SettleTransitionAsync(excursion.Id, ExcursionTransitionType.ExcursionOpened, now, ct);

        logger.LogInformation(
            "Snooze on alert instance {InstanceId} lapsed with rule {RuleName} still firing; re-notified",
            instanceId, rule.Name);
        return true;
    }

    /// <summary>
    /// The wire tracker of <paramref name="instance"/>'s excursion: open while neither the instance
    /// is resolved nor its excursion ended.
    /// </summary>
    private static RustTrackerState? TrackerOf(AlertInstanceEntity instance, DateTime now) =>
        ExcursionLifecycle.Tracker(
            open: instance.ResolvedAt is null && instance.AlertExcursion is { EndedAt: null },
            instance.AlertExcursion?.HysteresisStartedAt,
            instance.AlertExcursion?.AcknowledgedAt,
            instance.SnoozedUntil,
            instance.SnoozeCount,
            now);
}
