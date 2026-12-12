using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Services.Identity;

/// <summary>
/// Stops, on one tenant unit, what a subject made there: every live guest link they made, whoever the
/// link's data owner is, every live public year-in-review link they made and every live member invite
/// they made, each audited, every live alert invite they made, which is deleted without an audit row,
/// and, when asked, the device credentials and alert channels they made
/// (<see cref="MemberCreations"/>). It also stops the typed channels others made that point at the
/// subject's chat links (<see cref="MemberCreations.StopTypedDestinationsLinkedToAsync"/>).
/// <see cref="MembershipRemoval"/> and <see cref="SubjectDeletion"/> both stop them through it.
/// </summary>
/// <remarks>
/// A guest link's grant belongs to its data owner, so it is found by the subject who made it. The
/// audited revocations are staged first (<see cref="StageAsync"/>) so a removal that is then refused
/// can take them back (<see cref="Unstage"/>), and the guest links are revoked before the cap
/// (<see cref="FinishAsync"/>), which respects a revocation already staged on the unit. The public links
/// are revoked there too, by the link service's own revoke (<see cref="WrappedLinkService.StageRevokeAsync"/>),
/// which deletes their routes and images at once and so cannot be taken back; their routes are evicted
/// with the sessions (<see cref="GrantRevocationService.StageRouteEviction"/>).
/// </remarks>
internal sealed class MadeByStop
{
    private readonly DbUnitOfWork _unit;
    private readonly MemberInviteRepository _invites;
    private readonly AlertInviteRepository _alertInviteRepository;
    private readonly Guid _subjectId;
    private readonly DateTime _now;
    private readonly IReadOnlyList<OAuthGrantRecord> _guestLinks;
    private readonly IReadOnlyList<AuthAuditLogEntity> _auditRows;
    private readonly IReadOnlyList<Guid> _revokedInvites;
    private readonly IReadOnlyList<Guid> _wrappedLinks;
    private readonly IReadOnlyList<Guid> _alertInvites;

    private MadeByStop(
        DbUnitOfWork unit,
        MemberInviteRepository invites,
        AlertInviteRepository alertInviteRepository,
        Guid subjectId,
        DateTime now,
        IReadOnlyList<OAuthGrantRecord> guestLinks,
        IReadOnlyList<AuthAuditLogEntity> auditRows,
        IReadOnlyList<Guid> revokedInvites,
        IReadOnlyList<Guid> wrappedLinks,
        IReadOnlyList<Guid> alertInvites)
    {
        _unit = unit;
        _invites = invites;
        _alertInviteRepository = alertInviteRepository;
        _subjectId = subjectId;
        _now = now;
        _guestLinks = guestLinks;
        _auditRows = auditRows;
        _revokedInvites = revokedInvites;
        _wrappedLinks = wrappedLinks;
        _alertInvites = alertInvites;
    }

    /// <summary>
    /// Stages and saves on <paramref name="unit"/>, inside its commit, the whole stop of what
    /// <paramref name="subjectId"/> made on <paramref name="tenantId"/>, device credentials and alert
    /// channels included, and returns the grants it revoked or capped for
    /// <see cref="GrantRevocationService.EvictSessions"/> once the unit commits.
    /// </summary>
    public static async Task<IReadOnlyList<OAuthGrantRecord>> StopAsync(
        DbUnitOfWork unit,
        GrantRevocationService grantRevocation,
        Guid tenantId,
        Guid subjectId,
        DateTime now,
        CancellationToken ct)
    {
        var stop = await StageAsync(unit, tenantId, subjectId, now, ct);
        var chatLinks = await ChatLinks.OfMemberInTenant(unit.Context, tenantId, subjectId).ToListAsync(ct);
        var revoked = await stop.FinishAsync(grantRevocation, [], chatLinks, capAt: now, ct);
        await unit.Context.SaveChangesAsync(ct);
        return revoked;
    }

    /// <summary>
    /// Finds the guest links and public year-in-review links <paramref name="subjectId"/> made that are
    /// live at <paramref name="now"/> and stages their audit rows, and stages the audited revocation of the
    /// invites they made on <paramref name="tenantId"/> and the deletion of their live alert invites. Saves nothing.
    /// </summary>
    public static async Task<MadeByStop> StageAsync(
        DbUnitOfWork unit, Guid tenantId, Guid subjectId, DateTime now, CancellationToken ct)
    {
        var context = unit.Context;
        var grants = new OAuthGrantRepository(unit);
        var guestLinks = await grants.GetLiveGuestLinksCreatedByAsync(subjectId, now, ct);
        var before = AddedAuditRows(context);
        grants.StageMemberRemovalGuestLinkAudit(guestLinks, subjectId);
        var wrappedLinks = await WrappedLinksMadeBy.StageMemberRemovalAuditAsync(unit, tenantId, subjectId, now, ct);
        var invites = new MemberInviteRepository(unit);
        var revokedInvites = await invites.StageRevokeLiveMadeByAsync(tenantId, subjectId, now, ct);
        var alertInviteRepository = new AlertInviteRepository(unit);
        var alertInvites = await alertInviteRepository.StageRevokeLiveMadeByAsync(subjectId, now, ct);
        var auditRows = AddedAuditRows(context).Except(before).ToList();
        return new MadeByStop(unit, invites, alertInviteRepository, subjectId, now, guestLinks, auditRows, revokedInvites, wrappedLinks, alertInvites);
    }

    /// <summary>Takes back everything <see cref="StageAsync"/> staged.</summary>
    public void Unstage()
    {
        foreach (var row in _auditRows)
            _unit.Context.Entry(row).State = EntityState.Detached;
        _invites.UnstageRevokeLiveMadeBy(_revokedInvites.ToHashSet());
        _alertInviteRepository.UnstageRevokeLiveMadeBy(_alertInvites);
    }

    /// <summary>
    /// Stages the revocation of <paramref name="alsoRevoke"/> and the guest links with every
    /// consequence, revokes the public links, then, when <paramref name="capAt"/> is set, stages the cap
    /// of what else the subject made at that instant. Whatever <paramref name="capAt"/> is, it stops at once
    /// the channels typed to <paramref name="chatLinks"/>, the subject's chat accounts linked to the tenant
    /// (<see cref="MemberCreations.StopTypedDestinationsLinkedToAsync"/>), since every caller takes them away.
    /// Saves nothing but the public links' routes and images, which go at once.
    /// </summary>
    /// <returns>
    /// The grants it revoked and the grants the cap lowered, for
    /// <see cref="GrantRevocationService.EvictSessions"/> once the unit commits.
    /// </returns>
    public async Task<IReadOnlyList<OAuthGrantRecord>> FinishAsync(
        GrantRevocationService grantRevocation,
        IReadOnlyCollection<OAuthGrantRecord> alsoRevoke,
        IReadOnlyCollection<ChatIdentityDirectoryEntry> chatLinks,
        DateTime? capAt,
        CancellationToken ct)
    {
        var revoked = alsoRevoke.Concat(_guestLinks.ExceptBy(alsoRevoke.Select(g => g.Id), g => g.Id)).ToList();
        await grantRevocation.StageAsync(_unit, revoked, _now, ct);
        await RevokeWrappedLinksAsync(grantRevocation, ct);
        await MemberCreations.StopTypedDestinationsLinkedToAsync(_unit.Context, chatLinks, _now, ct);
        var capped = capAt is { } end
            ? await MemberCreations.CapAsync(_unit, _subjectId, end, _now, ct)
            : MemberCreationsCap.None;
        grantRevocation.StageRouteEviction(capped.RouteHashes);
        return [.. revoked, .. capped.Grants];
    }

    private async Task RevokeWrappedLinksAsync(GrantRevocationService grantRevocation, CancellationToken ct)
    {
        if (_wrappedLinks.Count == 0)
            return;

        var links = await _unit.Context.WrappedLinks.Where(l => _wrappedLinks.Contains(l.Id)).ToListAsync(ct);
        foreach (var link in links)
            grantRevocation.StageRouteEviction(await WrappedLinkService.StageRevokeAsync(_unit.Context, link, by: null, _now, ct));
    }

    private static List<AuthAuditLogEntity> AddedAuditRows(NocturneDbContext context) =>
        context.ChangeTracker.Entries<AuthAuditLogEntity>()
            .Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToList();
}
