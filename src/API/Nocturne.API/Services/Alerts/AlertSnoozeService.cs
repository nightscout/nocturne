using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Alerts.Engines;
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
    ISignalRBroadcastService broadcastService,
    IEngineAlarmRelay alarmRelay,
    AlertRenotifier renotifier,
    IExcursionResolutionHandler resolutionHandler,
    ExcursionLifecycle lifecycle,
    TimeProvider timeProvider,
    ILogger<AlertSnoozeService> logger)
    : IAlertSnoozeService
{
    /// <summary>
    /// How many times a snooze is decided again from a fresh read after another write changed the
    /// snooze it read (<see cref="IAlertRepository.RecordSnoozeAsync"/>). Each loss means another
    /// snooze, extension or resume landed, so losing every one is a storm the caller is told of as a
    /// failure: answering with an outcome no attempt stored would tell a person the alarm is quiet.
    /// </summary>
    private const int SnoozeAttempts = 3;

    private readonly HashSet<Guid> _refusedPolicies = [];

    public async Task<SnoozeOutcome> SnoozeAsync(
        Guid instanceId, int minutes, AlertActor? actingFor, DateTime? at, CancellationToken ct)
    {
        var tenantId = tenantAccessor.TenantId;
        var now = at ?? timeProvider.GetUtcNow().UtcDateTime;

        for (var attempt = 0; attempt < SnoozeAttempts; attempt++)
        {
            await using var db = await contextFactory.CreateAsync(ct);
            var instance = await ReadAsync(db, instanceId, ct);
            if (instance is null)
                return new SnoozeOutcome(SnoozeResult.NotFound);

            var response = lifecycle.Act(
                TrackerOf(instance, now),
                SnoozeAction(minutes, instance.AlertExcursion?.AlertRule?.ClientConfiguration),
                now);
            switch (response.Transition!.Refusal)
            {
                case RustLifecycleRefusal.NoOpenExcursion:
                    return new SnoozeOutcome(SnoozeResult.NotActive);
                case RustLifecycleRefusal.SnoozeLimit:
                    return new SnoozeOutcome(SnoozeResult.LimitReached);
            }

            var post = response.Tracker!;
            var until = post.SnoozedUntil!.Value;
            if (!await repository.RecordSnoozeAsync(
                    instanceId, instance.SnoozedUntil, instance.SnoozeCount, until, post.SnoozeCount,
                    actingFor ?? AlertExcursionEventLog.ActorOf(db.AuditContext), now, ct))
                continue;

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
                instanceId, until, post.SnoozeCount);

            return new SnoozeOutcome(SnoozeResult.Snoozed, until);
        }

        throw new DbUpdateConcurrencyException(
            $"The snooze of alert instance {instanceId} changed under each of {SnoozeAttempts} attempts; none was stored.");
    }

    public async Task<SnoozeOutcome> SnoozeTogetherAsync(
        IReadOnlyCollection<Guid> instanceIds, int minutes, AlertActor? actingFor, DateTime? at, CancellationToken ct)
    {
        var tenantId = tenantAccessor.TenantId;
        var now = at ?? timeProvider.GetUtcNow().UtcDateTime;
        var ids = instanceIds.Distinct().ToList();
        if (ids.Count == 0)
            return new SnoozeOutcome(SnoozeResult.NotFound);

        for (var attempt = 0; attempt < SnoozeAttempts; attempt++)
        {
            await using var db = await contextFactory.CreateAsync(ct);
            var instances = await Instances(db).Where(i => ids.Contains(i.Id)).ToListAsync(ct);
            if (instances.Count != ids.Count)
                return new SnoozeOutcome(SnoozeResult.NotFound);

            var claims = new List<SnoozeClaim>(instances.Count);
            foreach (var instance in instances)
            {
                var response = lifecycle.Act(
                    TrackerOf(instance, now),
                    SnoozeAction(minutes, instance.AlertExcursion?.AlertRule?.ClientConfiguration),
                    now);
                switch (response.Transition!.Refusal)
                {
                    case RustLifecycleRefusal.NoOpenExcursion:
                        return new SnoozeOutcome(SnoozeResult.NotActive);
                    case RustLifecycleRefusal.SnoozeLimit:
                        return new SnoozeOutcome(SnoozeResult.LimitReached);
                }
                var post = response.Tracker!;
                claims.Add(new SnoozeClaim(
                    instance.Id, instance.SnoozedUntil, instance.SnoozeCount, post.SnoozedUntil!.Value, post.SnoozeCount));
            }

            if (!await repository.RecordSnoozesAsync(
                    claims, actingFor ?? AlertExcursionEventLog.ActorOf(db.AuditContext), now, ct))
                continue;

            await repository.ExpirePendingDeliveriesAsync(ids, ct);

            foreach (var claim in claims)
            {
                var excursionId = instances.Single(i => i.Id == claim.InstanceId).AlertExcursionId;
                await broadcastService.BroadcastAlertEventAsync("alert_snoozed", new
                {
                    tenantId,
                    excursionId,
                    instanceId = claim.InstanceId,
                    snoozedUntil = claim.SnoozedUntil,
                });
                logger.LogInformation(
                    "Alert instance {InstanceId} snoozed until {SnoozedUntil} (count {Count})",
                    claim.InstanceId, claim.SnoozedUntil, claim.SnoozeCount);
            }

            await alarmRelay.ClearIfQuietAsync(instances.Select(i => i.AlertExcursionId).Distinct().ToList(), ct);

            return new SnoozeOutcome(SnoozeResult.Snoozed, claims.Max(c => c.SnoozedUntil));
        }

        throw new DbUpdateConcurrencyException(
            $"The snooze of {ids.Count} alert instances changed under each of {SnoozeAttempts} attempts; none was stored.");
    }

    public async Task<bool> ResumeAsync(Guid instanceId, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        AlertInstanceEntity? instance;
        await using (var db = await contextFactory.CreateAsync(ct))
            instance = await ReadAsync(db, instanceId, ct);

        if (instance?.SnoozedUntil is not { } lapsed || AlertSnooze.IsSnoozed(lapsed, now))
            return false;

        var excursion = instance.AlertExcursion;
        var ruleEntity = excursion?.AlertRule;
        if (excursion is null || ruleEntity is null)
        {
            await repository.EndLapsedSnoozeAsync(instance.Id, lapsed, silencedAt: null, renotifyAt: null, level: 0, renotifyFrom: null, ct);
            return false;
        }

        // The caller has decided against extending the snooze, so the lapse is decided under the
        // default policy, which never extends: what is left is whether the alert still stands and
        // is not silent.
        var lapse = lifecycle.ActUnderStoredPolicy(
            TrackerOf(instance, now),
            new RustLifecycleAction
            {
                Type = RustLifecycleActionType.SnoozeLapsed,
                ConditionType = AlertConditionTypeNames.ToWireString(AlertRuleMapper.Readable(ruleEntity.ConditionType)),
                Supersession = RustEnvelopeMapper.BuildSupersession(await repository.GetSupersessionAsync(ct)),
            },
            now,
            ruleEntity.Id,
            ruleEntity.Renotify,
            out var refused);
        if (refused && _refusedPolicies.Add(ruleEntity.Id))
            logger.LogWarning(
                "The engine refuses the stored repeat policy of rule {AlertRuleId}; its lapsed snoozes end without it until the rule is saved again",
                ruleEntity.Id);
        if (lapse.Transition!.Type == RustLifecycleOutcome.None)
            return false;

        if (lapse.Transition.Type != RustLifecycleOutcome.Renotify
            || !ruleEntity.IsEnabled
            || !AlertRuleMapper.IsReadable(ruleEntity))
        {
            await repository.EndLapsedSnoozeAsync(instance.Id, lapsed, silencedAt: null, renotifyAt: null, level: 0, renotifyFrom: null, ct);
            if (lapse.Tracker?.SilencedSince is { } silencedSince && excursion.SilencedAt is null)
                await repository.SilenceExcursionAsync(excursion.Id, silencedSince, ct);
            return false;
        }

        var rule = AlertRuleMapper.ToSnapshot(ruleEntity);
        var sent = await renotifier.RenotifyAsync(
            rule, excursion.Id, instance.Id, now,
            renotifyAt => repository.EndLapsedSnoozeAsync(
                instance.Id, lapsed, excursion.SilencedAt, renotifyAt, lapse.Transition.Level,
                lapse.Tracker?.RenotifyFrom, ct),
            ct);
        if (sent == Renotification.EndedWhileSending)
            await resolutionHandler.CloseAgainIfEndedAsync(excursion.Id, tenantAccessor.TenantId, ct);
        if (sent == Renotification.NotSent)
            return false;
        logger.LogInformation(
            "Snooze on alert instance {InstanceId} lapsed with rule {RuleName} still firing; re-notified",
            instanceId, rule.Name);
        return true;
    }

    private static Task<AlertInstanceEntity?> ReadAsync(NocturneDbContext db, Guid instanceId, CancellationToken ct) =>
        Instances(db).FirstOrDefaultAsync(i => i.Id == instanceId, ct);

    private static IQueryable<AlertInstanceEntity> Instances(NocturneDbContext db) =>
        db.AlertInstances
            .AsNoTracking()
            .Include(i => i.AlertExcursion)
                .ThenInclude(e => e!.AlertRule)
            .OfCondition(includeTest: true);

    private static RustTrackerState? TrackerOf(AlertInstanceEntity instance, DateTime now) =>
        TrackerOf(instance, instance.AlertExcursion, now);

    /// <summary>
    /// The wire tracker of <paramref name="instance"/> in <paramref name="excursion"/>: open while
    /// neither the instance is resolved nor its excursion ended.
    /// </summary>
    internal static RustTrackerState? TrackerOf(AlertInstanceEntity instance, AlertExcursionEntity? excursion, DateTime now) =>
        ExcursionLifecycle.Tracker(
            open: instance.ResolvedAt is null && excursion is { EndedAt: null },
            excursion?.HysteresisStartedAt,
            excursion?.AcknowledgedAt,
            instance.SnoozedUntil,
            instance.SnoozeCount,
            now,
            excursion?.SilencedAt,
            instance.RenotifyCount);

    /// <summary>A snooze of <paramref name="minutes"/> under the rule's client configuration, which holds its snooze limit.</summary>
    internal static RustLifecycleAction SnoozeAction(int minutes, string? clientConfiguration) => new()
    {
        Type = RustLifecycleActionType.Snooze,
        Minutes = minutes,
        ClientConfiguration = clientConfiguration,
    };
}
