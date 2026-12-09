using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// Keeps what a member made from outlasting their access. A write that lowers a membership's end, or
/// gives it one, calls <see cref="CapAsync"/> at that end on the unit that commits it; the reason
/// projection (<see cref="Services.MembershipReasons"/>) reports the end it lowered. A new kind of
/// thing a member can make is capped here. A lapse never moves an end
/// (<see cref="Core.Models.Identity.MembershipSum"/>), so nothing caps on one. It also stops the typed
/// channels anyone made that point at a member's chat links when those links go
/// (<see cref="StopTypedDestinationsLinkedToAsync"/>).
/// </summary>
/// <remarks>
/// It caps the guest links and device credentials the member made
/// (<see cref="OAuthGrantRepository.CapGrantsCreatedByAsync"/>, one audit row each) and the alert
/// channels they added (<see cref="Core.Models.AlertRuleChannelSnapshot.StopsAt"/>), and the end their
/// live Nightscout imports stamp on the tokens they have still to adopt
/// (<see cref="Entities.MigrationRunEntity.StarterAccessEndsAt"/>), the alert invites they made that are
/// still unredeemed (their expiry), and the public year-in-review links they
/// made with their routes (one audit row each). A cap only
/// lowers: what already ends sooner keeps its end, so a later end never lengthens anything.
/// The member invites they made are not capped: a membership's end is read at accept
/// (<see cref="MemberInviteRepository.TryClaimUseAsync"/>), and only removal revokes them, with an
/// unstage when the removal is refused, so removal does that itself. Removal deletes the live alert
/// invites they made (<see cref="StageRevokeAlertInvitesAsync"/>), as the invite's own revoke does.
/// </remarks>
public static class MemberCreations
{
    /// <summary>
    /// Stages on <paramref name="unit"/>, without saving, the cap at <paramref name="end"/> of
    /// everything <paramref name="subjectId"/> made: the grants and public links live at <paramref name="now"/>,
    /// every alert channel that stops later or never, and every live import they started. The unit
    /// must be pinned to the membership's tenant, and a revocation already staged on it is respected.
    /// </summary>
    /// <returns>What it lowered, for the caller to evict once the unit commits.</returns>
    public static async Task<MemberCreationsCap> CapAsync(
        DbUnitOfWork unit, Guid subjectId, DateTime end, DateTime now, CancellationToken ct)
    {
        var lowered = await new OAuthGrantRepository(unit).CapGrantsCreatedByAsync(subjectId, end, now, ct);
        await CapAlertChannelsAsync(unit.Context, subjectId, end, ct);
        await CapImportsAsync(unit.Context, subjectId, end, ct);
        await CapAlertInvitesAsync(unit.Context, subjectId, end, ct);
        var routes = await CapWrappedLinksAsync(unit.Context, subjectId, end, now, ct);
        return new MemberCreationsCap(lowered, routes);
    }

    /// <summary>
    /// Lowers to <paramref name="end"/> the expiry of each public link <paramref name="subjectId"/> made that is
    /// live at <paramref name="now"/> and ends later, and of its route, with one
    /// <see cref="Core.Contracts.Auth.AuthAuditEventType.WrappedLinkCapped"/> row each. The routes are updated at
    /// once on the unit's transaction; the links are staged.
    /// </summary>
    /// <returns>The hashes of the routes lowered.</returns>
    private static async Task<IReadOnlyList<string>> CapWrappedLinksAsync(
        NocturneDbContext db, Guid subjectId, DateTime end, DateTime now, CancellationToken ct)
    {
        var tenantId = db.TenantId;
        var made = await db.WrappedLinks
            .Where(l => l.TenantId == tenantId && l.CreatedBySubjectId == subjectId
                        && l.RevokedAt == null && l.ExpiresAt > now && l.ExpiresAt > end)
            .OrderBy(l => l.CreatedAt)
            .ToListAsync(ct);
        // A revoke staged earlier on the unit is not saved yet, so the store still reads its link as live.
        var capped = made.Where(l => l.RevokedAt == null).ToList();
        if (capped.Count == 0)
            return [];

        foreach (var link in capped)
        {
            link.ExpiresAt = end;
            MemberAccessAudit.StageWrappedLinkCapped(db, tenantId, subjectId, link.Id, end);
        }

        var ids = capped.Select(l => l.Id).ToList();
        var routes = await db.WrappedLinkRoutes
            .Where(r => ids.Contains(r.LinkId) && r.ExpiresAt > end)
            .Select(r => r.TokenHash)
            .ToListAsync(ct);
        await db.WrappedLinkRoutes
            .Where(r => ids.Contains(r.LinkId) && r.ExpiresAt > end)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.ExpiresAt, end), ct);
        return routes;
    }

    /// <summary>
    /// Lowers to <paramref name="end"/> the expiry of each alert invite <paramref name="subjectId"/> made that has
    /// not been redeemed and expires later. An invite whose deletion is already staged is left alone.
    /// </summary>
    private static async Task CapAlertInvitesAsync(NocturneDbContext db, Guid subjectId, DateTime end, CancellationToken ct)
    {
        var tenantId = db.TenantId;
        var invites = await db.AlertInvites
            .Where(i => i.TenantId == tenantId && i.CreatedBy == subjectId && !i.IsUsed && i.ExpiresAt > end)
            .ToListAsync(ct);
        foreach (var invite in invites.Where(i => db.Entry(i).State != EntityState.Deleted))
            invite.ExpiresAt = end;
    }

    /// <summary>
    /// Stages on <paramref name="db"/>, without saving, the deletion of every alert invite
    /// <paramref name="subjectId"/> made on the pinned tenant that has not been redeemed or expired at
    /// <paramref name="now"/>. A redeemed invite has done its work, so it stays.
    /// </summary>
    /// <returns>The invites it staged, for <see cref="UnstageRevokeAlertInvites"/> when the removal is refused.</returns>
    public static async Task<IReadOnlyList<Entities.AlertInviteEntity>> StageRevokeAlertInvitesAsync(
        NocturneDbContext db, Guid subjectId, DateTime now, CancellationToken ct)
    {
        var tenantId = db.TenantId;
        var live = await db.AlertInvites
            .Where(i => i.TenantId == tenantId && i.CreatedBy == subjectId && !i.IsUsed && i.ExpiresAt > now)
            .ToListAsync(ct);
        db.AlertInvites.RemoveRange(live);
        return live;
    }

    /// <summary>Takes back what <see cref="StageRevokeAlertInvitesAsync"/> staged.</summary>
    public static void UnstageRevokeAlertInvites(NocturneDbContext db, IEnumerable<Entities.AlertInviteEntity> invites)
    {
        foreach (var invite in invites)
            db.Entry(invite).State = EntityState.Detached;
    }

    private static async Task CapImportsAsync(NocturneDbContext db, Guid subjectId, DateTime end, CancellationToken ct)
    {
        var tenantId = db.TenantId;
        var runs = await db.MigrationRuns
            .Where(r => r.TenantId == tenantId
                        && r.StartedBySubjectId == subjectId
                        && r.CompletedAt == null
                        && (r.StarterAccessEndsAt == null || r.StarterAccessEndsAt > end))
            .ToListAsync(ct);
        foreach (var run in runs)
            run.StarterAccessEndsAt = end;
    }

    private static async Task CapAlertChannelsAsync(NocturneDbContext db, Guid subjectId, DateTime end, CancellationToken ct)
    {
        var channels = await db.AlertRuleChannels
            .Where(c => c.AddedBySubjectId == subjectId && (c.StopsAt == null || c.StopsAt > end))
            .ToListAsync(ct);
        foreach (var channel in channels)
            StopNoLaterThan(channel, end);
    }

    /// <summary>
    /// Stages on <paramref name="db"/>, without saving, the stop at <paramref name="end"/> of every alert channel
    /// of the pinned tenant whose typed destination is a chat account <paramref name="subjectId"/> linked to it,
    /// whoever added the channel. Called where those links go. Such a channel is judged by its link while one is
    /// reachable, and by its own stop once none is (<see cref="ChannelDestinations.IsTypedIn"/>), so without this
    /// it would go on reaching that account under the stamps of whoever typed it. A stop that is sooner is kept.
    /// </summary>
    public static async Task StopTypedDestinationsLinkedToAsync(
        NocturneDbContext db, Guid subjectId, DateTime end, CancellationToken ct)
    {
        var tenantId = db.TenantId;
        var links = (await db.ChatIdentityDirectory
                .Where(d => d.TenantId == tenantId && d.NocturneUserId == subjectId)
                .Select(d => new { d.Platform, d.PlatformUserId })
                .ToListAsync(ct))
            .Select(d => (d.Platform, d.PlatformUserId))
            .ToHashSet();
        if (links.Count == 0)
            return;

        var types = ChannelDestinations.Offered
            .Where(t => ChannelDestinations.ResolvesFromLinkedIdentity(t) && ChannelDestinations.IsTypedIn(t, null))
            .ToList();
        var channels = await db.AlertRuleChannels
            .Where(c => types.Contains(c.ChannelType) && c.RecipientSubjectId == null && (c.StopsAt == null || c.StopsAt > end))
            .ToListAsync(ct);
        foreach (var channel in channels.Where(c => links.Contains(
                     (ChannelDestinations.PlatformOf(c.ChannelType)!, ChannelDestinations.LinkKey(c.ChannelType, c.Destination)))))
            StopNoLaterThan(channel, end);
    }

    private static void StopNoLaterThan(Entities.AlertRuleChannelEntity channel, DateTime end)
    {
        // The queries filter on the stored stop; a stop staged earlier on the context is only on the tracked entity.
        if (channel.StopsAt is not { } stops || stops > end)
            channel.StopsAt = end;
    }
}

/// <summary>
/// What <see cref="MemberCreations.CapAsync"/> lowered, for the owner of the unit once it commits: the grants whose
/// sessions it evicts, and the hashes of the public year-in-review routes it evicts.
/// </summary>
public sealed record MemberCreationsCap(IReadOnlyList<OAuthGrantRecord> Grants, IReadOnlyList<string> RouteHashes)
{
    public static readonly MemberCreationsCap None = new([], []);

    public MemberCreationsCap Plus(MemberCreationsCap other) =>
        new([.. Grants, .. other.Grants], [.. RouteHashes, .. other.RouteHashes]);
}
