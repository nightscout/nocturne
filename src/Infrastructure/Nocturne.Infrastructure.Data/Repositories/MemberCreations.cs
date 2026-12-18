using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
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
/// invites they made (<see cref="AlertInviteRepository.DeleteLiveMadeByAsync"/>), as the invite's own revoke does.
/// </remarks>
public static class MemberCreations
{
    /// <summary>
    /// Stages on <paramref name="unit"/>, without saving, the cap at <paramref name="end"/> of
    /// everything <paramref name="subjectId"/> made: the grants and public links live at <paramref name="now"/>,
    /// every alert channel that stops later or never, every live import they started, and the alert invites
    /// they made, whose expiry is lowered at once on the unit's transaction. The unit must be pinned to the
    /// membership's tenant, and a revocation already staged on it is respected.
    /// </summary>
    /// <returns>What it lowered, for the caller to evict once the unit commits.</returns>
    public static async Task<MemberCreationsCap> CapAsync(
        DbUnitOfWork unit, Guid subjectId, DateTime end, DateTime now, CancellationToken ct)
    {
        var lowered = await new OAuthGrantRepository(unit).CapGrantsCreatedByAsync(subjectId, end, now, ct);
        await CapAlertChannelsAsync(unit.Context, subjectId, end, ct);
        await CapImportsAsync(unit.Context, subjectId, end, ct);
        await new AlertInviteRepository(unit).CapLiveMadeByAsync(subjectId, end, ct);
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
    /// <paramref name="maker"/> with its end re-read on <paramref name="unit"/> under the maker's lock, for a
    /// device credential the unit is about to stage: the earlier of the end the caller read and the end of the
    /// maker's membership of the unit's tenant now. A maker with no membership there, such as a platform
    /// caller, keeps the end the caller read.
    /// </summary>
    /// <remarks>
    /// The lock is the membership lock <see cref="CapAsync"/> is called under, so a cap either commits first and
    /// its end is read here, or waits for the unit's commit and caps the credential. It is taken after the maker's
    /// row (<see cref="MembershipLock"/>), since the credential names them. Called inside the work of a unit
    /// pinned to the tenant, before the credential is staged.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No transaction is open on the unit.</exception>
    public static Task<CredentialMaker> LockMakerAsync(DbUnitOfWork unit, CredentialMaker maker, CancellationToken ct) =>
        LockMakerAsync(unit.Context, maker, ct);

    /// <inheritdoc cref="LockMakerAsync(DbUnitOfWork, CredentialMaker, CancellationToken)"/>
    internal static async Task<CredentialMaker> LockMakerAsync(NocturneDbContext db, CredentialMaker maker, CancellationToken ct)
    {
        var tenantId = db.TenantId;
        await LockMemberAsync(db, tenantId, maker.SubjectId, ct);
        var membership = await db.TenantMembers.AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.SubjectId == maker.SubjectId)
            .Select(m => new { m.AccessEndsAt })
            .FirstOrDefaultAsync(ct);
        return membership is null
            ? maker
            : maker with { AccessEndsAt = TimeBounds.Earlier(maker.AccessEndsAt, membership.AccessEndsAt) };
    }

    /// <summary>
    /// The maker that import <paramref name="runId"/>'s record holds for the next token it adopts, read on
    /// <paramref name="unit"/> under the starter's lock, as <see cref="LockMakerAsync(DbUnitOfWork, CredentialMaker, CancellationToken)"/> takes it. The record is
    /// read, not the starter's membership: a cap lowers the record (<see cref="CapImportsAsync"/>), and a resumed
    /// run stamps the end captured at start. Null, taking no lock, for a run that recorded no starter.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on the unit.</exception>
    public static async Task<CredentialMaker?> LockImportStarterAsync(DbUnitOfWork unit, Guid runId, CancellationToken ct)
    {
        var db = unit.Context;
        var tenantId = db.TenantId;
        var starter = await db.MigrationRuns.AsNoTracking()
            .Where(r => r.Id == runId && r.TenantId == tenantId)
            .Select(r => r.StartedBySubjectId)
            .FirstOrDefaultAsync(ct);
        if (starter is not { } subjectId)
            return null;

        await LockMemberAsync(db, tenantId, subjectId, ct);
        var end = await db.MigrationRuns.AsNoTracking()
            .Where(r => r.Id == runId && r.TenantId == tenantId)
            .Select(r => r.StarterAccessEndsAt)
            .FirstAsync(ct);
        return new CredentialMaker(subjectId, end);
    }

    /// <summary>
    /// Holds <paramref name="subjectId"/>'s row <c>FOR KEY SHARE</c>, then their membership lock of
    /// <paramref name="tenantId"/>, to the commit: what a write that inserts a row naming the subject takes before
    /// it reads their membership (<see cref="MembershipLock"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    internal static async Task LockMemberAsync(NocturneDbContext db, Guid tenantId, Guid subjectId, CancellationToken ct)
    {
        await db.LockSubjectRowSharedAsync(subjectId, ct);
        await db.LockMembershipAsync(tenantId, subjectId, ct);
    }

    /// <summary>
    /// Holds the locks of <paramref name="subjectId"/>, the maker of an invite about to be stored on the context's
    /// tenant (<see cref="LockMemberAsync"/>), to the commit, and says whether they are a member in force there at
    /// <paramref name="now"/>. An accept or a redeem claims an invite by the same test
    /// (<see cref="MembershipLiveness.MadeByMemberInForce{T}"/>), so one stored without it works again once its maker
    /// rejoins.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    internal static async Task<bool> LockMakerInForceAsync(
        NocturneDbContext db, Guid subjectId, DateTime now, CancellationToken ct)
    {
        await LockMemberAsync(db, db.TenantId, subjectId, ct);
        return await db.TenantMembers.IsMemberInForceAsync(db.TenantId, subjectId, now, ct);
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
    /// of the pinned tenant whose typed destination is one of <paramref name="chatLinks"/>, the chat accounts a
    /// subject linked to it (<see cref="ChatLinks.OfMemberInTenant"/>), whoever added the channel. Called where
    /// those links go. Such a channel is judged by its link while one is reachable, and by its own stop once none
    /// is (<see cref="ChannelDestinations.IsTypedIn"/>), so without this it would go on
    /// reaching that account under the stamps of whoever typed it. A stop that is sooner is kept.
    /// </summary>
    public static async Task StopTypedDestinationsLinkedToAsync(
        NocturneDbContext db, IReadOnlyCollection<ChatIdentityDirectoryEntry> chatLinks, DateTime end, CancellationToken ct)
    {
        var links = chatLinks.Select(d => (d.Platform, d.PlatformUserId)).ToHashSet();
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
