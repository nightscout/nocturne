using Microsoft.EntityFrameworkCore;
using Nocturne.API.Helpers;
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
/// Answering an alert is also seeing it, so the member who answered gets a receipt
/// (<see cref="AlertReceiptService"/>) whoever calls this, also for a mute and for an alert that was
/// answered already, but not for an answer from before the alert was sent again. The system, a clock
/// face, an alert screen and a credential with no member get none.
/// </summary>
/// <seealso cref="IAlertAcknowledgementService"/>
/// <seealso cref="ISignalRBroadcastService"/>
internal sealed class AlertAcknowledgementService(
    INocturneDbContextFactory contextFactory,
    ISignalRBroadcastService broadcastService,
    ITenantMemberService memberService,
    IEngineAlarmRelay alarmRelay,
    AlertReceiptService receipts,
    ExcursionLifecycle lifecycle,
    ILogger<AlertAcknowledgementService> logger,
    TimeProvider timeProvider,
    IRecordChangePublisher? changes = null,
    IWebhookFollowUps? followUps = null)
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
        var written = await db.ExecuteInTransactionJudgedByCommitAsync(
            token => WriteAcknowledgeAllAsync(db, tenantId, acknowledgedBy, origin, token),
            standsWithoutCheck: w => w.Acknowledged.Count == 0,
            ct: ct);
        if (written.Answered.Count == 0)
            return [];

        await RecordSeenAsync(written.Answered, AlertExcursionEventLog.ActorOf(db.AuditContext));

        if (written.Acknowledged.Count > 0)
        {
            await changes.PublishWrittenAsync([typeof(AlertExcursion)]);
            await BroadcastAcknowledgedAsync(tenantId, written.Acknowledged, acknowledgedBy, written.At);
        }

        await alarmRelay.ClearIfQuietAsync(written.Answered, CancellationToken.None);

        logger.LogInformation(
            "Acknowledged {ExcursionCount} excursions and {InstanceCount} instances for tenant {TenantId} by {AcknowledgedBy}",
            written.Answered.Count, written.InstanceCount, tenantId, LogText.Sanitize(acknowledgedBy));

        return [.. written.Answered];
    }

    private sealed record AcknowledgeAllWrite(
        HashSet<Guid> Answered, List<AlertExcursionEntity> Acknowledged, int InstanceCount, DateTime At);

    private async Task<AcknowledgeAllWrite> WriteAcknowledgeAllAsync(
        NocturneDbContext db, Guid tenantId, string acknowledgedBy, AcknowledgementOrigin? origin, CancellationToken ct)
    {
        await HoldOpenExcursionsAsync(db, tenantId, excursionId: null, ct);
        var now = timeProvider.GetUtcNow().UtcDateTime;

        // EndedAt > now matches the active-intents snapshot filter: a device_action test fire
        // keeps the tray flashing for its window, so it must be acknowledgeable during it.
        var active = await db.AlertExcursions
            .OfCondition(includeTest: true)
            .Where(e => e.TenantId == tenantId)
            .NotEndedBy(e => e.EndedAt, now)
            .ToListAsync(ct);
        var reopened = await ReopenedSinceAsync(db, active, origin, now, ct);
        var excursions = active
            .Where(e => origin?.GivenBefore(e.StartedAt) != true && !reopened.Contains(e.Id))
            .ToList();

        if (excursions.Count == 0)
        {
            logger.LogDebug(
                "No active excursions to acknowledge for tenant {TenantId}; {LaterCount} opened, or were reopened by a gap, after the acknowledgement was given",
                tenantId, active.Count);
            return new AcknowledgeAllWrite([], [], 0, now);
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
        return new AcknowledgeAllWrite(excursionIds, newlyAcknowledged, instances.Count, now);
    }

    /// <summary>
    /// Holds the rows of the tenant's open excursions, or of the one named, to the commit, as an UPDATE of them does. An
    /// evaluation that ends their answers after a gap writes the same rows, so an answer is judged and written
    /// wholly before that end or wholly after it.
    /// </summary>
    private async Task HoldOpenExcursionsAsync(NocturneDbContext db, Guid tenantId, Guid? excursionId, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
            return;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await db.Database.ExecuteSqlAsync(
            $"""
            SELECT 1 FROM alert_excursions
            WHERE tenant_id = {tenantId} AND ({excursionId}::uuid IS NULL OR id = {excursionId})
              AND (ended_at IS NULL OR ended_at > {now})
            ORDER BY id
            FOR NO KEY UPDATE
            """, ct);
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
        var screen = await ScreenOfAsync(db, caller, ct);
        if (screen is not null)
        {
            if (!Scope.Satisfies(caller.GrantedScopes, Scope.AlertsReadWrite))
                throw new AlertScreenOnlyShowsException();
            acknowledgedBy = screen.Label!;
        }

        var actor = screen ?? ActorOf(db, caller, acknowledgedBy);
        var forEveryone = await AcknowledgesForEveryoneAsync(db.TenantId, caller, ct);
        var written = await db.ExecuteInTransactionJudgedByCommitAsync(
            token => WriteAnswerAsync(db, tenantId, excursionId, acknowledgedBy, caller, actor, forEveryone, origin, token),
            standsWithoutCheck: w => !w.Saved,
            ct: ct);

        if (written.Outcome is AlertAcknowledgementOutcome.Acknowledged or AlertAcknowledgementOutcome.Muted)
            await RecordSeenAsync([excursionId], actor);

        if (written is { Outcome: AlertAcknowledgementOutcome.Muted, Excursion: { } muted })
        {
            await AnnounceMuteAsync(muted, caller.SubjectId!.Value);
            return AlertAcknowledgementOutcome.Muted;
        }

        if (written is not { Saved: true, Excursion: { } excursion })
            return written.Outcome;

        await changes.PublishWrittenAsync([typeof(AlertExcursion)]);

        await alarmRelay.ClearIfQuietAsync([excursionId], CancellationToken.None);

        if (broadcast)
        {
            await BroadcastAcknowledgedAsync(excursion.TenantId, [excursion], acknowledgedBy, written.At);
        }

        logger.LogInformation(
            "Acknowledged excursion {ExcursionId} ({InstanceCount} instances) by {AcknowledgedBy}",
            excursionId, written.InstanceCount, LogText.Sanitize(acknowledgedBy));

        return AlertAcknowledgementOutcome.Acknowledged;
    }

    /// <param name="Outcome">What the answer did.</param>
    /// <param name="Excursion">The excursion it answered; null for one that is not open.</param>
    /// <param name="Saved">Whether it wrote anything: not for an alert that was answered already, or needs a new answer.</param>
    /// <param name="InstanceCount">How many instances an acknowledgement silenced.</param>
    /// <param name="At">When it was written.</param>
    private sealed record AnswerWrite(
        AlertAcknowledgementOutcome Outcome, AlertExcursionEntity? Excursion, bool Saved, int InstanceCount, DateTime At);

    private async Task<AnswerWrite> WriteAnswerAsync(
        NocturneDbContext db,
        Guid tenantId,
        Guid excursionId,
        string acknowledgedBy,
        AlertAcknowledgementAuthority caller,
        AlertActor actor,
        bool forEveryone,
        AcknowledgementOrigin? origin,
        CancellationToken ct)
    {
        await HoldOpenExcursionsAsync(db, tenantId, excursionId, ct);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        AnswerWrite Unchanged(AlertAcknowledgementOutcome outcome, AlertExcursionEntity? of = null) =>
            new(outcome, of, Saved: false, InstanceCount: 0, now);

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
            return Unchanged(AlertAcknowledgementOutcome.Closed);
        }

        if (excursion.AcknowledgedAt is not null)
        {
            return Unchanged(AlertAcknowledgementOutcome.Acknowledged);
        }

        if (!forEveryone)
        {
            if (caller.SubjectId is not { } subjectId)
                throw new InvalidOperationException(
                    "An acknowledgement without alerts.readwrite needs a subject to mute for.");

            if (await db.AlertExcursionMutes.AnyAsync(
                    m => m.AlertExcursionId == excursion.Id && m.SubjectId == subjectId, ct))
                return Unchanged(AlertAcknowledgementOutcome.Muted, excursion);
            if ((await ReopenedSinceAsync(db, [excursion], origin, now, ct)).Count > 0)
                return Unchanged(AlertAcknowledgementOutcome.SentAgain);

            await SaveMuteAsync(db, excursion, subjectId, origin, now, ct);
            return new AnswerWrite(AlertAcknowledgementOutcome.Muted, excursion, Saved: true, InstanceCount: 0, now);
        }

        if ((await ReopenedSinceAsync(db, [excursion], origin, now, ct)).Count > 0)
            return Unchanged(AlertAcknowledgementOutcome.SentAgain);

        var instances = await db.AlertInstances
            .OfCondition(includeTest: true)
            .Where(i => i.AlertExcursionId == excursionId && i.ResolvedAt == null)
            .ToListAsync(ct);

        ApplyAcknowledgement(
            db, excursion, instances, acknowledgedBy, origin, actor, now);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // A concurrent acknowledgement won; its columns and its event stand.
            logger.LogDebug(ex, "Excursion {ExcursionId} was acknowledged by a concurrent request", excursionId);
            return Unchanged(AlertAcknowledgementOutcome.Acknowledged);
        }

        return new AnswerWrite(AlertAcknowledgementOutcome.Acknowledged, excursion, Saved: true, instances.Count, now);
    }

    private static AlertActor ActorOf(
        NocturneDbContext db, AlertAcknowledgementAuthority caller, string acknowledgedBy) =>
        ReferenceEquals(caller, AlertAcknowledgementAuthority.System)
            ? AlertActor.System(acknowledgedBy)
            : caller.Actor ?? AlertExcursionEventLog.ActorOf(db.AuditContext, caller.SubjectId);

    /// <summary>
    /// Records that <paramref name="actor"/>, if a member, saw the alerts they answered. It runs after the
    /// answer is committed and before it is broadcast, so a client that reads the alert again on the broadcast
    /// finds the receipt. The answer stands and is broadcast although the receipt fails or the caller is gone.
    /// </summary>
    private async Task RecordSeenAsync(IReadOnlyCollection<Guid> excursionIds, AlertActor actor)
    {
        if (actor is not { Kind: AlertActorKind.Member, Id: { } subjectId })
            return;

        try
        {
            foreach (var excursionId in excursionIds)
                await receipts.RecordAsync(
                    excursionId, new AlertActor(AlertActorKind.Member, subjectId), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to record that subject {SubjectId} saw the alerts they answered", subjectId);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// True when <paramref name="caller"/> holds <see cref="Scope.AlertsReadWrite"/>, on the
    /// credential or, failing that, on the membership behind it, so false for a caller with neither
    /// the scope nor a subject, such as a share. The membership is resolved as an
    /// interactive login would be, because a device grant is deliberately narrower than its
    /// member and must not demote an owner's acknowledgement to a mute. An alert screen is the exception
    /// (<see cref="IsScreenThatOnlyShowsAsync"/>).
    /// </remarks>
    public async Task<bool> AcknowledgesForEveryoneAsync(
        Guid tenantId, AlertAcknowledgementAuthority caller, CancellationToken ct)
    {
        if (Scope.Satisfies(caller.GrantedScopes, Scope.AlertsReadWrite))
            return true;

        if (caller.SubjectId is not { } subjectId || await IsScreenThatOnlyShowsAsync(tenantId, caller, ct))
            return false;

        var membership = await memberService.GetMemberAccessAsync(subjectId, tenantId, ct);
        if (membership is null)
            return false;

        return MemberScopeResolver.AcknowledgesForEveryone(membership.EffectivePermissions);
    }

    /// <inheritdoc/>
    public async Task<bool> IsScreenThatOnlyShowsAsync(
        Guid tenantId, AlertAcknowledgementAuthority caller, CancellationToken ct)
    {
        if (caller.GrantId is null || Scope.Satisfies(caller.GrantedScopes, Scope.AlertsReadWrite))
            return false;

        await using var db = await CreateContextForAsync(tenantId, ct);
        return await ScreenOfAsync(db, caller, ct) is not null;
    }

    /// <summary>
    /// The alert screen that <paramref name="caller"/>'s grant was given to, or null for any other caller. It is
    /// the actor of what is answered there, and not its owner: anyone in the room holds its remote. It is an
    /// <see cref="AlertActorKind.App"/> here, since an older version of Nocturne has to read the stored kind.
    /// </summary>
    private static async Task<AlertActor?> ScreenOfAsync(
        NocturneDbContext db, AlertAcknowledgementAuthority caller, CancellationToken ct)
    {
        if (caller.GrantId is not { } grantId)
            return null;

        var devices = await db.ClientDevices.AsNoTracking()
            .Where(d => d.GrantId == grantId)
            .Select(d => new { d.Kind, d.Label })
            .ToListAsync(ct);
        return devices.Find(d => DeviceKinds.IsAlertScreen(d.Kind)) is { } screen
            ? new AlertActor(AlertActorKind.App, grantId, screen.Label ?? "TV")
            : null;
    }

    /// <remarks>
    /// The first excursion's origin is that of all: <see cref="AcknowledgementOrigin.CredibleGivenAt"/> differs
    /// between excursions only for one that opened after the answer, which an acknowledge-all leaves out.
    /// </remarks>
    private async Task BroadcastAcknowledgedAsync(
        Guid tenantId, IReadOnlyList<AlertExcursionEntity> acknowledged, string acknowledgedBy, DateTime now)
    {
        await broadcastService.BroadcastAlertAcknowledgedAsync(new AlertAcknowledgedEvent
        {
            TenantId = tenantId,
            ExcursionIds = [.. acknowledged.Select(e => e.Id)],
            AcknowledgedBy = acknowledgedBy,
            AcknowledgedAt = now,
            AcknowledgedApp = acknowledged[0].AcknowledgedApp,
            AcknowledgementGivenAt = acknowledged[0].AcknowledgementGivenAt,
        });
        if (followUps is not null)
            await followUps.AcknowledgedAsync([.. acknowledged.Select(e => e.Id)], acknowledgedBy, now);
    }

    /// <summary>
    /// Those of <paramref name="excursions"/> whose acknowledgement or mute a long gap in the data ended after
    /// <paramref name="origin"/> was given (docs/alerts/engine-semantics.md §6.5.8). A time that cannot be true
    /// (<see cref="AcknowledgementOrigin.CredibleGivenAt"/>) says nothing about that.
    /// </summary>
    private static async Task<HashSet<Guid>> ReopenedSinceAsync(
        NocturneDbContext db, IReadOnlyCollection<AlertExcursionEntity> excursions, AcknowledgementOrigin? origin,
        DateTime now, CancellationToken ct)
    {
        if (origin?.GivenAt is not { } givenAt)
            return [];

        var ids = excursions.Where(e => origin.CredibleGivenAt(e.StartedAt, now) is not null).Select(e => e.Id).ToList();
        return await db.AlertExcursionEvents
            .Where(e => ids.Contains(e.AlertExcursionId) && e.EndedAt > givenAt)
            .Select(e => e.AlertExcursionId)
            .ToHashSetAsync(ct);
    }

    private static async Task SaveMuteAsync(
        NocturneDbContext db, AlertExcursionEntity excursion, Guid subjectId, AcknowledgementOrigin? origin,
        DateTime now, CancellationToken ct)
    {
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

    private async Task AnnounceMuteAsync(AlertExcursionEntity excursion, Guid subjectId)
    {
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
