using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>An event of an alarm's timeline as a read returns it, its actor named.</summary>
/// <param name="ExcursionId">The excursion the event belongs to.</param>
/// <param name="Kind">What happened to the excursion.</param>
/// <param name="OccurredAt">When it happened.</param>
/// <param name="ActorKind">Who did it, as a kind of actor.</param>
/// <param name="ActorId">
/// The actor as <see cref="AlertActor.Id"/> names it, for matching against the receipts; never
/// returned to a caller, since a clock face's id is its public link.
/// </param>
/// <param name="ActorName">
/// The member's name (from their subject, or as it was then when the subject is gone), the guest
/// link's or app's grant label (an app's client name when the grant has none), the clock face's or alert screen's name
/// or the credential's fingerprint; null for the public link, a Nightscout client and the system.
/// </param>
/// <param name="SnoozedUntil">When a snooze or its extension ends; null for any other event.</param>
/// <param name="EndedAt">When a long gap ended the acknowledgement or mute; null while it stands, and for any other event.</param>
/// <param name="SupersededBy">The name the rule that silenced the alarm, or reached nobody, had then; null for any other event.</param>
public sealed record AlertExcursionEvent(
    Guid ExcursionId,
    AlertExcursionEventKind Kind,
    DateTime OccurredAt,
    AlertActorKind ActorKind,
    Guid? ActorId,
    string? ActorName,
    DateTime? SnoozedUntil,
    DateTime? EndedAt = null,
    string? SupersededBy = null);

/// <summary>
/// Thrown when a change to an alarm is made in a scope that names no one to record it as: an
/// unauthenticated scope, or a guest session without its grant.
/// </summary>
public sealed class UnattributedAlertChangeException(string message) : InvalidOperationException(message);

/// <summary>
/// Appends to an alarm's timeline (<see cref="AlertExcursionEventEntity"/>): each writer adds the
/// event to the context that makes the change, so the two are saved together.
/// </summary>
public static class AlertExcursionEventLog
{
    /// <summary>
    /// Who a change made in a scope with <paramref name="audit"/> is done by: the credential the
    /// mutation audit names, or the system for a job.
    /// </summary>
    /// <remarks>
    /// <paramref name="actingSubject"/> names the member a change is made for when that is not the
    /// credential's own subject: a chat bot authenticates with the instance key and acknowledges for
    /// the member linked to the chat user. A guest is named by its grant, never by its subject, which
    /// is the data owner it acts as.
    /// </remarks>
    /// <exception cref="UnattributedAlertChangeException">
    /// The scope is not authenticated, or is a guest session with no grant.
    /// </exception>
    public static AlertActor ActorOf(IAuditContext? audit, Guid? actingSubject = null)
    {
        if (audit.IsSystemMutation())
            return actingSubject is { } member ? new(AlertActorKind.Member, member) : AlertActor.System(audit?.Endpoint);

        if (audit!.AuthType is null or nameof(AuthType.None))
            throw new UnattributedAlertChangeException(
                "A change to an alarm needs an authenticated caller to record it as; this scope has none.");

        if (actingSubject is { } subject && subject != audit.SubjectId)
            return new(AlertActorKind.Member, subject);

        if (audit.AuthType == nameof(AuthType.Guest))
            return audit.GrantId() is { } guestGrant
                ? new(AlertActorKind.Guest, guestGrant)
                : throw new UnattributedAlertChangeException(
                    "A change to an alarm by a guest is recorded by its grant; this guest session has none.");

        if (audit.SubjectId is { } own)
            return new(AlertActorKind.Member, own, audit.SubjectName, audit.GrantId());

        if (audit.GrantId() is { } grant)
            return new(AlertActorKind.App, grant);

        return new(AlertActorKind.Credential, null, audit.CredentialFingerprint);
    }

    /// <summary>Adds an event to <paramref name="db"/>, to be saved with the change it records.</summary>
    public static AlertExcursionEventEntity Add(
        NocturneDbContext db,
        Guid tenantId,
        Guid excursionId,
        AlertExcursionEventKind kind,
        AlertActor actor,
        DateTime occurredAt,
        Guid? instanceId = null,
        DateTime? snoozedUntil = null) =>
        db.AlertExcursionEvents.Add(new AlertExcursionEventEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            AlertExcursionId = excursionId,
            AlertInstanceId = instanceId,
            Kind = kind,
            OccurredAt = occurredAt,
            ActorKind = actor.Kind,
            ActorId = actor.Id,
            ActorLabel = actor.Label,
            GrantId = actor.GrantId,
            SnoozedUntil = snoozedUntil,
        }).Entity;

    /// <summary>
    /// Adds the event of a silence that began at <paramref name="at"/> while <paramref name="higherRuleId"/>
    /// was open, naming that rule as it is now, to be saved with the silence. Only a job decides a silence.
    /// </summary>
    public static async Task AddSupersededAsync(
        NocturneDbContext db, Guid excursionId, DateTime at, Guid? higherRuleId, CancellationToken ct)
    {
        var name = await NameOfAsync(db, higherRuleId, ct);
        AddBySystem(db, excursionId, AlertExcursionEventKind.Superseded, at).SupersededBy = name;
    }

    /// <summary>
    /// Whether the last thing the timeline says of what silences the alarm is that the open rule
    /// <paramref name="higherRuleId"/>, by its name now, reaches nobody.
    /// </summary>
    public static async Task<bool> SaysSupersederUnheardAsync(
        NocturneDbContext db, Guid excursionId, Guid higherRuleId, CancellationToken ct)
    {
        var name = await NameOfAsync(db, higherRuleId, ct);
        var events = db.AlertExcursionEvents.AsNoTracking().Where(e => e.AlertExcursionId == excursionId);
        return await events.AnyAsync(
            e => e.Kind == AlertExcursionEventKind.SupersederUnheard && e.SupersededBy == name
                 && !events.Any(later => later.OccurredAt > e.OccurredAt
                                         && (later.Kind == AlertExcursionEventKind.Superseded
                                             || later.Kind == AlertExcursionEventKind.SupersessionEnded
                                             || later.Kind == AlertExcursionEventKind.SupersederUnheard)), ct);
    }

    /// <summary>
    /// Adds the event that the open rule <paramref name="higherRuleId"/> reaches nobody and so did not silence
    /// the alarm, unless the timeline says it (<see cref="SaysSupersederUnheardAsync"/>). Whether it was added.
    /// </summary>
    public static async Task<bool> AddSupersederUnheardAsync(
        NocturneDbContext db, Guid excursionId, DateTime at, Guid higherRuleId, CancellationToken ct)
    {
        if (await SaysSupersederUnheardAsync(db, excursionId, higherRuleId, ct))
            return false;
        AddBySystem(db, excursionId, AlertExcursionEventKind.SupersederUnheard, at).SupersededBy =
            await NameOfAsync(db, higherRuleId, ct);
        return true;
    }

    private static Task<string?> NameOfAsync(NocturneDbContext db, Guid? ruleId, CancellationToken ct) =>
        db.AlertRules.AsNoTracking().Where(r => r.Id == ruleId).Select(r => r.Name).FirstOrDefaultAsync(ct);

    /// <summary>Adds the event of a silence that ended at <paramref name="at"/> with the alarm still open, to be saved with it.</summary>
    public static void AddSupersessionEnded(NocturneDbContext db, Guid excursionId, DateTime at) =>
        AddBySystem(db, excursionId, AlertExcursionEventKind.SupersessionEnded, at);

    /// <summary>The system as the scope of <paramref name="db"/> names it: the job or endpoint that ran the engine.</summary>
    public static AlertActor SystemOf(NocturneDbContext db) => AlertActor.System(db.AuditContext?.Endpoint);

    private static AlertExcursionEventEntity AddBySystem(
        NocturneDbContext db, Guid excursionId, AlertExcursionEventKind kind, DateTime at) =>
        Add(db, db.TenantId, excursionId, kind, SystemOf(db), at);

    /// <summary>
    /// The events of <paramref name="excursionIds"/>, oldest first, read in a batch with the names of
    /// their actors.
    /// </summary>
    public static async Task<IReadOnlyList<AlertExcursionEvent>> ReadAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> excursionIds, CancellationToken ct)
    {
        var events = await db.AlertExcursionEvents.AsNoTracking()
            .Where(e => excursionIds.Contains(e.AlertExcursionId))
            .OrderBy(e => e.OccurredAt).ThenBy(e => e.Id)
            .ToListAsync(ct);

        var memberIds = IdsOf(events, AlertActorKind.Member);
        var memberNames = memberIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Subjects.AsNoTracking()
                .Where(s => memberIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        var grantIds = IdsOf(events, AlertActorKind.Guest, AlertActorKind.App);
        var grantNames = grantIds.Count == 0
            ? new Dictionary<Guid, string?>()
            : (await db.ReadGrantClientsAsync(grantIds, ct)).ToDictionary(
                g => g.Key, g => g.Value.Label ?? g.Value.Client?.DisplayName ?? g.Value.Client?.ClientName);

        // A job's label and the system's are for the store alone: the reader names Nocturne itself.
        string? NameOf(AlertExcursionEventEntity e) => (e.ActorKind, e.ActorId) switch
        {
            (AlertActorKind.Member, { } subject) when memberNames.TryGetValue(subject, out var name) => name,
            // Only an alert screen's event stores a label with an app: the screen's own name, as it was then.
            (AlertActorKind.App, { }) when e.ActorLabel is { } screen => screen,
            (AlertActorKind.Guest or AlertActorKind.App, { } grant) => grantNames.GetValueOrDefault(grant),
            (AlertActorKind.Guest or AlertActorKind.App or AlertActorKind.PublicLink
                or AlertActorKind.NightscoutClient or AlertActorKind.System, _) => null,
            _ => e.ActorLabel,
        };

        return events
            .Select(e => new AlertExcursionEvent(
                e.AlertExcursionId, e.Kind, e.OccurredAt, e.ActorKind, e.ActorId, NameOf(e), e.SnoozedUntil, e.EndedAt,
                e.SupersededBy))
            .ToList();
    }

    private static List<Guid> IdsOf(IEnumerable<AlertExcursionEventEntity> events, params AlertActorKind[] kinds) =>
        events.Where(e => kinds.Contains(e.ActorKind) && e.ActorId is not null)
            .Select(e => e.ActorId!.Value)
            .Distinct()
            .ToList();
}
