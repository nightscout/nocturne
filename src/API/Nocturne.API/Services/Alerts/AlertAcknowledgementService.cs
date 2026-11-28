using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.API.Services.Realtime;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Acknowledges active alert excursions either in bulk for a whole tenant
/// (<see cref="AcknowledgeAllAsync"/>) or one excursion at a time
/// (<see cref="AcknowledgeExcursionAsync"/>), which decides between acknowledging for everyone
/// and muting for the caller. Acknowledgement halts escalation but does not close the
/// excursion; hysteresis still runs. The engine decides each acknowledgement
/// (<see cref="ExcursionLifecycle"/>); a mute and the instances' status stay with the host.
/// </summary>
/// <seealso cref="IAlertAcknowledgementService"/>
/// <seealso cref="ISignalRBroadcastService"/>
internal sealed class AlertAcknowledgementService(
    INocturneDbContextFactory contextFactory,
    ISignalRBroadcastService broadcastService,
    ITenantMemberService memberService,
    IEngineAlarmRelay alarmRelay,
    ExcursionLifecycle lifecycle,
    ILogger<AlertAcknowledgementService> logger,
    TimeProvider timeProvider)
    : IAlertAcknowledgementService
{
    /// <summary>
    /// A context for <paramref name="tenantId"/>, or for the scope's tenant when it is empty.
    /// </summary>
    private async Task<NocturneDbContext> CreateContextForAsync(Guid tenantId, CancellationToken ct) =>
        tenantId == Guid.Empty
            ? await contextFactory.CreateAsync(ct)
            : await contextFactory.CreateForTenantAsync(tenantId, ct);

    /// <inheritdoc/>
    /// <remarks>
    /// Loads all still-active excursions (<c>EndedAt</c> null or in the future — device_action
    /// test fires carry a short future <c>EndedAt</c> so they surface in the active-intents
    /// snapshot; see <see cref="AlertDeliveryService.TestFireAsync"/>), applies the
    /// per-excursion mutation via <see cref="ApplyAcknowledgement"/>, saves once,
    /// leaves an excursion already acknowledged with its first acknowledgement,
    /// and broadcasts one <c>alert_acknowledged</c> event naming only the excursions it newly
    /// acknowledged, whose stored acknowledgement is then this caller's at this instant, through
    /// <see cref="ISignalRBroadcastService.BroadcastAlertAcknowledgedAsync"/>; none when every one
    /// already was. Broadcast failures are swallowed and logged so the acknowledgement is not rolled back.
    /// </remarks>
    public async Task AcknowledgeAllAsync(Guid tenantId, string acknowledgedBy, CancellationToken ct)
    {
        await using var db = await CreateContextForAsync(tenantId, ct);
        var now = timeProvider.GetUtcNow().UtcDateTime;

        // EndedAt > now matches the active-intents snapshot filter: a device_action test fire
        // keeps the tray flashing for its window, so it must be acknowledgeable during it.
        var excursions = await db.AlertExcursions
            .OfCondition(includeTest: true)
            .Where(e => e.TenantId == tenantId)
            .NotEndedBy(e => e.EndedAt, now)
            .ToListAsync(ct);

        if (excursions.Count == 0)
        {
            logger.LogDebug("No active excursions to acknowledge for tenant {TenantId}", tenantId);
            return;
        }

        var excursionIds = excursions.Select(e => e.Id).ToHashSet();
        var instances = await db.AlertInstances
            .OfCondition(includeTest: true)
            .Where(i => excursionIds.Contains(i.AlertExcursionId) && i.ResolvedAt == null)
            .ToListAsync(ct);

        var instancesByExcursion = instances
            .GroupBy(i => i.AlertExcursionId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var newlyAcknowledged = new List<Guid>();
        foreach (var excursion in excursions)
        {
            instancesByExcursion.TryGetValue(excursion.Id, out var excursionInstances);
            if (ApplyAcknowledgement(excursion, excursionInstances, acknowledgedBy, now))
                newlyAcknowledged.Add(excursion.Id);
        }

        await db.SaveChangesAsync(ct);

        if (newlyAcknowledged.Count > 0)
        {
            await broadcastService.BroadcastAlertAcknowledgedAsync(new AlertAcknowledgedEvent
            {
                TenantId = tenantId,
                ExcursionIds = newlyAcknowledged,
                AcknowledgedBy = acknowledgedBy,
                AcknowledgedAt = now,
            });
        }

        await alarmRelay.ClearIfQuietAsync(excursionIds, ct);

        logger.LogInformation(
            "Acknowledged {ExcursionCount} excursions and {InstanceCount} instances for tenant {TenantId} by {AcknowledgedBy}",
            excursions.Count, instances.Count, tenantId, acknowledgedBy);
    }

    /// <inheritdoc/>
    public async Task<AlertAcknowledgementOutcome> AcknowledgeExcursionAsync(
        Guid tenantId,
        Guid excursionId,
        string acknowledgedBy,
        AlertAcknowledgementAuthority caller,
        bool broadcast,
        CancellationToken ct)
    {
        await using var db = await CreateContextForAsync(tenantId, ct);
        var now = timeProvider.GetUtcNow().UtcDateTime;

        // Tenant filter is implicit via db.TenantId; the explicit TenantId == tenantId clause is
        // defence-in-depth so a passed tenantId of Guid.Empty (never matches a real row) cannot
        // leak across tenants. EndedAt > now matches the active-intents snapshot filter so a
        // device_action test fire (future EndedAt) is acknowledgeable during its window.
        var excursion = await db.AlertExcursions
            .OfCondition(includeTest: true)
            .Where(e => e.Id == excursionId && e.TenantId == tenantId)
            .NotEndedBy(e => e.EndedAt, now)
            .FirstOrDefaultAsync(ct);

        if (excursion is null)
        {
            logger.LogDebug("Excursion {ExcursionId} not found or already closed; nothing to acknowledge", excursionId);
            return AlertAcknowledgementOutcome.Closed;
        }

        if (excursion.AcknowledgedAt is not null)
        {
            return AlertAcknowledgementOutcome.Acknowledged;
        }

        if (!await AcknowledgesForEveryoneAsync(db.TenantId, caller, ct))
        {
            await MuteAsync(db, excursion, caller.SubjectId!.Value, now, ct);
            return AlertAcknowledgementOutcome.Muted;
        }

        var instances = await db.AlertInstances
            .OfCondition(includeTest: true)
            .Where(i => i.AlertExcursionId == excursionId && i.ResolvedAt == null)
            .ToListAsync(ct);

        ApplyAcknowledgement(excursion, instances, acknowledgedBy, now);

        await db.SaveChangesAsync(ct);

        await alarmRelay.ClearIfQuietAsync([excursionId], ct);

        if (broadcast)
        {
            await broadcastService.BroadcastAlertAcknowledgedAsync(new AlertAcknowledgedEvent
            {
                TenantId = excursion.TenantId,
                ExcursionIds = [excursionId],
                AcknowledgedBy = acknowledgedBy,
                AcknowledgedAt = now,
            });
        }

        logger.LogInformation(
            "Acknowledged excursion {ExcursionId} ({InstanceCount} instances) by {AcknowledgedBy}",
            excursionId, instances.Count, acknowledgedBy);

        return AlertAcknowledgementOutcome.Acknowledged;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// True when <paramref name="caller"/> holds <see cref="Scope.AlertsReadWrite"/>, on the
    /// credential or, failing that, on the membership behind it. The membership is resolved as an
    /// interactive login would be, because a device grant is deliberately narrower than its
    /// member and must not demote an owner's acknowledgement to a mute.
    /// </remarks>
    public async Task<bool> AcknowledgesForEveryoneAsync(
        Guid tenantId, AlertAcknowledgementAuthority caller, CancellationToken ct)
    {
        if (Scope.Satisfies(caller.GrantedScopes, Scope.AlertsReadWrite))
            return true;

        if (caller.SubjectId is not { } subjectId)
            throw new InvalidOperationException(
                "An acknowledgement without alerts.readwrite needs a subject to mute for.");

        var membership = await memberService.GetMemberAccessAsync(subjectId, tenantId, ct);
        if (membership is null)
            return false;

        var membershipScopes = MemberScopeResolver.Resolve(
            membership.EffectivePermissions, AuthType.SessionCookie, new HashSet<string>());
        return Scope.Satisfies(membershipScopes, Scope.AlertsReadWrite);
    }

    private async Task MuteAsync(
        NocturneDbContext db, AlertExcursionEntity excursion, Guid subjectId, DateTime now, CancellationToken ct)
    {
        var alreadyMuted = await db.AlertExcursionMutes
            .AnyAsync(m => m.AlertExcursionId == excursion.Id && m.SubjectId == subjectId, ct);

        if (!alreadyMuted)
        {
            db.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = excursion.TenantId,
                SubjectId = subjectId,
                AlertExcursionId = excursion.Id,
                CreatedAt = now,
            });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                // A concurrent mute by the same member won the insert; the mute stands either way.
            }
        }

        // Companion devices drop the payload and reconcile against the active-intents snapshot,
        // which now reports this excursion to the subject as acknowledged.
        await broadcastService.BroadcastDeviceActionToSubjectAsync(subjectId, new DeviceActionIntent
        {
            Intent = "acknowledged",
            ExcursionId = excursion.Id,
            Acknowledged = true,
            StartedAt = excursion.StartedAt,
        });

        logger.LogInformation(
            "Subject {SubjectId} muted excursion {ExcursionId} for themselves", subjectId, excursion.Id);
    }

    /// <summary>
    /// Acknowledges <paramref name="excursion"/>, which the caller loaded as not ended, through the
    /// engine, and marks its unresolved instances acknowledged.
    /// </summary>
    private bool ApplyAcknowledgement(
        AlertExcursionEntity excursion,
        List<AlertInstanceEntity>? instances,
        string acknowledgedBy,
        DateTime now)
    {
        var tracker = ExcursionLifecycle.Tracker(
            open: true, excursion.HysteresisStartedAt, excursion.AcknowledgedAt,
            snoozedUntil: null, snoozeCount: 0, now);
        var response = lifecycle.Act(
            tracker, new RustLifecycleAction { Type = RustLifecycleActionType.Acknowledge }, now);
        ExcursionLifecycle.Store(response, excursion, acknowledgedBy);

        foreach (var instance in instances ?? [])
            instance.Status = "acknowledged";

        return response.Transition!.Type == RustLifecycleOutcome.Acknowledged;
    }
}
