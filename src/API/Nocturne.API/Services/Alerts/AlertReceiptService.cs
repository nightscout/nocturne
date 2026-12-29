using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>A receipt as an alert read returns it.</summary>
public sealed record AlertReceipt(
    AlertActorKind ActorKind, Guid ActorId, string? ActorLabel, DateTime SeenAt);

/// <summary>
/// Records that someone saw an alarm, and reads those records back. A receipt changes nothing about
/// the alert: it neither acknowledges nor mutes, for the viewer or anyone else.
/// </summary>
public sealed class AlertReceiptService(
    INocturneDbContextFactory contexts, IOAuthGrantRepository grants, TimeProvider timeProvider)
{
    /// <summary>
    /// Records that <paramref name="actor"/> saw the excursion. Recording it twice keeps the first.
    /// False when no open excursion has that id. A member's own alert screen counts as itself, not as the member.
    /// </summary>
    /// <param name="excursionId">The excursion seen.</param>
    /// <param name="actor">A member, a guest link, the public link, or a clock face: one with an id.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task<bool> RecordAsync(Guid excursionId, AlertActor actor, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        if (actor.Kind == AlertActorKind.Member)
            actor = await AlertScreenActor.OfScopeAsync(db, ct) ?? actor;
        var actorId = actor.Id ?? throw new ArgumentException("A receipt names its actor by id.", nameof(actor));

        var excursion = await db.AlertExcursions
            .AsNoTracking()
            .OfCondition(includeTest: true)
            .Where(e => e.Id == excursionId && e.EndedAt == null)
            .Select(e => new { e.Id, e.TenantId })
            .FirstOrDefaultAsync(ct);
        if (excursion is null)
            return false;

        var exists = await db.AlertExcursionReceipts.AnyAsync(r =>
            r.AlertExcursionId == excursionId && r.ActorKind == actor.Kind && r.ActorId == actorId, ct);
        if (exists)
            return true;

        var label = actor.Kind == AlertActorKind.Guest
            ? (await grants.GetAsync(actorId, ct))?.Label
            : actor.Label;
        var seenAt = timeProvider.GetUtcNow().UtcDateTime;

        db.AlertExcursionReceipts.Add(new AlertExcursionReceiptEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = excursion.TenantId,
            AlertExcursionId = excursionId,
            ActorKind = actor.Kind,
            ActorId = actorId,
            ActorLabel = label,
            SeenAt = seenAt,
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // A concurrent press by the same viewer won the insert; the receipt stands either way.
            return true;
        }

        return true;
    }

    /// <summary>
    /// The receipts of <paramref name="excursionIds"/>, a member's named from their subject, and one for each
    /// alert screen where someone hid the alarm. With <paramref name="onlyFor"/>, only that actor's.
    /// </summary>
    public static async Task<ILookup<Guid, AlertReceipt>> ReadAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> excursionIds, AlertActor? onlyFor,
        CancellationToken ct)
    {
        var query = db.AlertExcursionReceipts.AsNoTracking()
            .Where(r => excursionIds.Contains(r.AlertExcursionId));
        if (onlyFor is not null)
            query = query.Where(r => r.ActorKind == onlyFor.Kind && r.ActorId == onlyFor.Id);

        var rows = await query.OrderBy(r => r.SeenAt).ToListAsync(ct);

        var memberIds = rows.Where(r => r.ActorKind == AlertActorKind.Member)
            .Select(r => r.ActorId).Distinct().ToList();
        var names = memberIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Subjects.AsNoTracking()
                .Where(s => memberIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        var atScreens = onlyFor is not null
            ? []
            : await db.AlertShowings.AsNoTracking()
                .Where(s => excursionIds.Contains(s.AlertExcursionId) && s.SeenAt != null)
                .ToListAsync(ct);

        return rows
            .Select(r => (r.AlertExcursionId, Receipt: new AlertReceipt(
                r.ActorKind,
                r.ActorId,
                r.ActorKind == AlertActorKind.Member ? names.GetValueOrDefault(r.ActorId) : r.ActorLabel,
                r.SeenAt)))
            .Concat(atScreens.Select(s => (s.AlertExcursionId, Receipt: new AlertReceipt(
                AlertActorKind.Screen, s.ClientDeviceId, s.DeviceLabel, s.SeenAt!.Value))))
            .OrderBy(r => r.Receipt.SeenAt)
            .ToLookup(r => r.AlertExcursionId, r => r.Receipt);
    }
}
