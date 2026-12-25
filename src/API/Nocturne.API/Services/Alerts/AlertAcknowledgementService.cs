using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Events;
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
/// (<see cref="ExcursionLifecycle"/>); a mute and the instances' status stay with the host. A committed
/// acknowledgement is announced (<see cref="IRecordChangePublisher"/>) as <see cref="AlertExcursion"/>,
/// naming no record; a mute is not, since no alert fact reads it.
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
    TimeProvider timeProvider,
    IRecordChangePublisher? changes = null)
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
    /// and broadcasts an <c>alert_acknowledged</c> event naming only the excursions it newly
    /// acknowledged, whose stored acknowledgement is then this caller's at this instant, through
    /// <see cref="ISignalRBroadcastService.BroadcastAlertAcknowledgedAsync"/>; none when every one
    /// already was.
    /// Broadcast failures are swallowed and logged so the acknowledgement is not rolled back.
    /// </remarks>
    public async Task<IReadOnlyList<Guid>> AcknowledgeAllAsync(
        Guid tenantId, string acknowledgedBy, CancellationToken ct, AcknowledgementOrigin? origin = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await AcknowledgeAllOnceAsync(tenantId, acknowledgedBy, origin, ct);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation() && attempt < MaxAcknowledgeAllAttempts)
            {
                // Another acknowledgement of one of the excursions won; the next attempt leaves it be.
                logger.LogDebug(ex, "Acknowledge-all for tenant {TenantId} lost a race; retrying", tenantId);
            }
        }
    }

    /// <summary>
    /// How many times <see cref="AcknowledgeAllAsync"/> starts again after losing an excursion to a
    /// concurrent acknowledgement. Each loss acknowledges at least one excursion for good, so a
    /// retry only fails again when yet another acknowledgement lands in its few milliseconds.
    /// </summary>
    private const int MaxAcknowledgeAllAttempts = 3;

    private async Task<IReadOnlyList<Guid>> AcknowledgeAllOnceAsync(
        Guid tenantId, string acknowledgedBy, AcknowledgementOrigin? origin, CancellationToken ct)
    {
        await using var db = await CreateContextForAsync(tenantId, ct);
        var now = timeProvider.GetUtcNow().UtcDateTime;

        // EndedAt > now matches the active-intents snapshot filter: a device_action test fire
        // keeps the tray flashing for its window, so it must be acknowledgeable during it.
        var active = await db.AlertExcursions
            .OfCondition(includeTest: true)
            .Where(e => e.TenantId == tenantId)
            .NotEndedBy(e => e.EndedAt, now)
            .ToListAsync(ct);
        var reopened = await ReopenedSinceAsync(db, [.. active.Select(e => e.Id)], origin, ct);
        var excursions = active
            .Where(e => origin?.GivenBefore(e.StartedAt) != true && !reopened.Contains(e.Id))
            .ToList();

        if (excursions.Count == 0)
        {
            logger.LogDebug(
                "No active excursions to acknowledge for tenant {TenantId}; {LaterCount} opened, or were reopened by a gap, after the acknowledgement was given",
                tenantId, active.Count);
            return [];
        }

        var excursionIds = excursions.Select(e => e.Id).ToHashSet();
        var instances = await db.AlertInstances
            .OfCondition(includeTest: true)
            .Where(i => excursionIds.Contains(i.AlertExcursionId) && i.ResolvedAt == null)
            .ToListAsync(ct);

        var instancesByExcursion = instances
            .GroupBy(i => i.AlertExcursionId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var actor = AlertExcursionEventLog.ActorOf(db.AuditContext);
        var newlyAcknowledged = new List<AlertExcursionEntity>();
        foreach (var excursion in excursions)
        {
            instancesByExcursion.TryGetValue(excursion.Id, out var excursionInstances);
            if (ApplyAcknowledgement(db, excursion, excursionInstances, acknowledgedBy, origin, actor, now))
                newlyAcknowledged.Add(excursion);
        }

        await db.SaveChangesAsync(ct);

        if (newlyAcknowledged.Count > 0)
        {
            await changes.PublishWrittenAsync([typeof(AlertExcursion)]);
            await BroadcastAcknowledgedAsync(tenantId, newlyAcknowledged, acknowledgedBy, now);
        }

        await alarmRelay.ClearIfQuietAsync(excursionIds, ct);

        logger.LogInformation(
            "Acknowledged {ExcursionCount} excursions and {InstanceCount} instances for tenant {TenantId} by {AcknowledgedBy}",
            excursions.Count, instances.Count, tenantId, acknowledgedBy);

        return [.. excursionIds];
    }

    /// <inheritdoc/>
    public async Task<AlertAcknowledgementOutcome> AcknowledgeExcursionAsync(
        Guid tenantId,
        Guid excursionId,
        string acknowledgedBy,
        AlertAcknowledgementAuthority caller,
        bool broadcast,
        CancellationToken ct,
        AcknowledgementOrigin? origin = null)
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
            if (caller.SubjectId is not { } subjectId)
                throw new InvalidOperationException(
                    "An acknowledgement without alerts.readwrite needs a subject to mute for.");

            return await MuteAsync(db, excursion, subjectId, origin, now, ct);
        }

        if ((await ReopenedSinceAsync(db, [excursionId], origin, ct)).Count > 0)
            return AlertAcknowledgementOutcome.SentAgain;

        var instances = await db.AlertInstances
            .OfCondition(includeTest: true)
            .Where(i => i.AlertExcursionId == excursionId && i.ResolvedAt == null)
            .ToListAsync(ct);

        var actor = ReferenceEquals(caller, AlertAcknowledgementAuthority.System)
            ? AlertActor.System(acknowledgedBy)
            : caller.Actor ?? AlertExcursionEventLog.ActorOf(db.AuditContext, caller.SubjectId);
        ApplyAcknowledgement(db, excursion, instances, acknowledgedBy, origin, actor, now);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // A concurrent acknowledgement won; its columns and its event stand.
            logger.LogDebug(ex, "Excursion {ExcursionId} was acknowledged by a concurrent request", excursionId);
            return AlertAcknowledgementOutcome.Acknowledged;
        }

        await changes.PublishWrittenAsync([typeof(AlertExcursion)]);

        await alarmRelay.ClearIfQuietAsync([excursionId], ct);

        if (broadcast)
        {
            await BroadcastAcknowledgedAsync(excursion.TenantId, [excursion], acknowledgedBy, now);
        }

        logger.LogInformation(
            "Acknowledged excursion {ExcursionId} ({InstanceCount} instances) by {AcknowledgedBy}",
            excursionId, instances.Count, acknowledgedBy);

        return AlertAcknowledgementOutcome.Acknowledged;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// True when <paramref name="caller"/> holds <see cref="Scope.AlertsReadWrite"/>, on the
    /// credential or, failing that, on the membership behind it, so false for a caller with neither
    /// the scope nor a subject, such as a share. The membership is resolved as an
    /// interactive login would be, because a device grant is deliberately narrower than its
    /// member and must not demote an owner's acknowledgement to a mute.
    /// </remarks>
    public async Task<bool> AcknowledgesForEveryoneAsync(
        Guid tenantId, AlertAcknowledgementAuthority caller, CancellationToken ct)
    {
        if (Scope.Satisfies(caller.GrantedScopes, Scope.AlertsReadWrite))
            return true;

        if (caller.SubjectId is not { } subjectId)
            return false;

        var membership = await memberService.GetMemberAccessAsync(subjectId, tenantId, ct);
        if (membership is null)
            return false;

        return MemberScopeResolver.AcknowledgesForEveryone(membership.EffectivePermissions);
    }

    /// <remarks>
    /// The first excursion's origin is that of all: <see cref="AcknowledgementOrigin.CredibleGivenAt"/> differs
    /// between excursions only for one that opened after the answer, which an acknowledge-all leaves out.
    /// </remarks>
    private Task BroadcastAcknowledgedAsync(
        Guid tenantId, IReadOnlyList<AlertExcursionEntity> acknowledged, string acknowledgedBy, DateTime now) =>
        broadcastService.BroadcastAlertAcknowledgedAsync(new AlertAcknowledgedEvent
        {
            TenantId = tenantId,
            ExcursionIds = [.. acknowledged.Select(e => e.Id)],
            AcknowledgedBy = acknowledgedBy,
            AcknowledgedAt = now,
            AcknowledgedApp = acknowledged[0].AcknowledgedApp,
            AcknowledgementGivenAt = acknowledged[0].AcknowledgementGivenAt,
        });

    /// <summary>
    /// Those of <paramref name="excursionIds"/> whose acknowledgement or mute a long gap in the data ended after
    /// <paramref name="origin"/> was given (docs/alerts/engine-semantics.md §6.5.8).
    /// </summary>
    private static async Task<HashSet<Guid>> ReopenedSinceAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> excursionIds, AcknowledgementOrigin? origin, CancellationToken ct)
    {
        if (origin?.GivenAt is not { } givenAt)
            return [];

        return await db.AlertExcursionEvents
            .Where(e => excursionIds.Contains(e.AlertExcursionId) && e.EndedAt > givenAt)
            .Select(e => e.AlertExcursionId)
            .ToHashSetAsync(ct);
    }

    private async Task<AlertAcknowledgementOutcome> MuteAsync(
        NocturneDbContext db, AlertExcursionEntity excursion, Guid subjectId, AcknowledgementOrigin? origin,
        DateTime now, CancellationToken ct)
    {
        var alreadyMuted = await db.AlertExcursionMutes
            .AnyAsync(m => m.AlertExcursionId == excursion.Id && m.SubjectId == subjectId, ct);

        if (!alreadyMuted)
        {
            if ((await ReopenedSinceAsync(db, [excursion.Id], origin, ct)).Count > 0)
                return AlertAcknowledgementOutcome.SentAgain;

            db.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = excursion.TenantId,
                SubjectId = subjectId,
                AlertExcursionId = excursion.Id,
                CreatedAt = now,
                App = origin?.AppName,
                GivenAt = origin?.CredibleGivenAt(excursion.StartedAt, now),
            });
            AlertExcursionEventLog.Add(
                db, excursion.TenantId, excursion.Id, AlertExcursionEventKind.Muted,
                AlertExcursionEventLog.ActorOf(db.AuditContext, subjectId), now);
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
        return AlertAcknowledgementOutcome.Muted;
    }

    /// <summary>
    /// Acknowledges <paramref name="excursion"/>, which the caller loaded as not ended, through the
    /// engine, and marks its unresolved instances acknowledged. An acknowledgement the engine makes
    /// goes on the alarm's timeline as <paramref name="actor"/>'s, in the same save, whose
    /// one-acknowledgement-per-excursion index refuses the save of a request that lost a race.
    /// </summary>
    private bool ApplyAcknowledgement(
        NocturneDbContext db,
        AlertExcursionEntity excursion,
        List<AlertInstanceEntity>? instances,
        string acknowledgedBy,
        AcknowledgementOrigin? origin,
        AlertActor actor,
        DateTime now)
    {
        var tracker = ExcursionLifecycle.Tracker(
            open: true, excursion.HysteresisStartedAt, excursion.AcknowledgedAt,
            snoozedUntil: null, snoozeCount: 0, now);
        var response = lifecycle.Act(
            tracker, new RustLifecycleAction { Type = RustLifecycleActionType.Acknowledge }, now);
        ExcursionLifecycle.Store(response, excursion, acknowledgedBy, origin);

        foreach (var instance in instances ?? [])
            instance.Status = "acknowledged";

        var acknowledged = response.Transition!.Type == RustLifecycleOutcome.Acknowledged;
        if (acknowledged)
            AlertExcursionEventLog.Add(
                db, excursion.TenantId, excursion.Id, AlertExcursionEventKind.Acknowledged, actor, now);
        return acknowledged;
    }
}
