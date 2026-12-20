using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The one predicate for "the people who own this tenant".
/// </summary>
/// <remarks>
/// Holding the owner role is not enough on its own. A deactivated subject cannot sign in, and the
/// Public subject a share link runs as is a system row with no person behind it — a caller that
/// reaches for "the owner" to notify them, or to read a setting of theirs, means neither of those.
/// Ordered by join time so a tenant with several owners resolves the same one on every call.
/// </remarks>
public static class TenantOwnerFilter
{
    /// <summary>
    /// The tenant's memberships held by a person: active and not a system subject. A person whose
    /// account is on another server is one of them.
    /// </summary>
    public static IQueryable<TenantMemberEntity> PeopleOf(
        this IQueryable<TenantMemberEntity> members, Guid tenantId) =>
        members.Where(m => m.TenantId == tenantId
            && !m.Subject!.IsSystemSubject
            && m.Subject.IsActive);

    /// <summary>
    /// Whether a membership owns its tenant: the SQL form of <see cref="TenantOwnership.Holds"/>, which
    /// <c>LocalAccountFilterPostgresTests</c> pins it to. A remote account is never an owner: a row that
    /// gives it the owner role is not read as one.
    /// </summary>
    public static readonly Expression<Func<TenantMemberEntity, bool>> Owns =
        m => AccountOfThisServer.Is(m.Subject!.Kind) && m.MemberRoles.Any(mr => mr.TenantRole!.Slug == RoleSeeds.Owner);

    /// <summary>The owning memberships (<see cref="Owns"/>), of any tenant and in force or not.</summary>
    public static IQueryable<TenantMemberEntity> Owning(this IQueryable<TenantMemberEntity> members) =>
        members.Where(Owns);

    /// <summary>The tenant's owning memberships held by a person, longest-standing first.</summary>
    public static IQueryable<TenantMemberEntity> OwnersOf(
        this IQueryable<TenantMemberEntity> members, Guid tenantId) =>
        members
            .PeopleOf(tenantId)
            .Owning()
            .InJoinOrder();

    /// <summary>Memberships ordered by when they joined, earliest first.</summary>
    public static IOrderedQueryable<TenantMemberEntity> InJoinOrder(
        this IQueryable<TenantMemberEntity> members) =>
        members
            .OrderBy(m => m.SysCreatedAt)
            .ThenBy(m => m.Id);

    /// <summary>
    /// A subject's memberships as they list them: the tenants they own first, then by when they joined,
    /// then by the tenant's slug, so a list read twice has one order.
    /// </summary>
    public static IOrderedQueryable<TenantMemberEntity> InSubjectListOrder(
        this IQueryable<TenantMemberEntity> members) =>
        members
            .OrderByDescending(Owns)
            .ThenBy(m => m.SysCreatedAt)
            .ThenBy(m => m.Tenant!.Slug);

    public const string LastOwnerRefusal = "Cannot remove the only owner, or the last owner who can sign in";

    /// <summary>
    /// Whether the member holds the owner role and stopping would leave the tenant with no active
    /// owner, or, when the member can sign in (<see cref="OrphanedSubjectFilter"/>), with no other
    /// owner who can. An owner whose only way in is Nocturne Relay counts as one who cannot
    /// (<see cref="OrphanedSubjectFilter.OrphanedWithoutRelayOf"/>): the relay stops when its plan ends.
    /// </summary>
    /// <remarks>
    /// An owner holds <see cref="Scope.FullAccess"/>, so an owner who can sign in is a member
    /// administrator who can, and while one remains the site is not in recovery mode
    /// (<see cref="Core.Models.Identity.SetupGate.RecoveryMode"/>). The guard keeps the last of them
    /// and the last owner of any kind. An owner who cannot sign in may go while another owner
    /// remains: that removes no way in.
    /// </remarks>
    /// <param name="db">The context the caller holds the owner lock on (<see cref="TenantOwnerLock"/>).</param>
    /// <param name="tenantId">The tenant whose owners are counted.</param>
    /// <param name="memberId">The membership that would stop being an owner.</param>
    /// <param name="linkRoute">Decides who cannot sign in.</param>
    /// <param name="ct">Cancels the read.</param>
    public static async Task<bool> IsLastOwnerAsync(
        this NocturneDbContext db,
        Guid tenantId,
        Guid memberId,
        IAccountLinkRoute linkRoute,
        CancellationToken ct = default)
    {
        var stuck = db.OrphanedWithoutRelayOf(tenantId, linkRoute);
        var member = await db.TenantMembers.AsNoTracking()
            .Owning()
            .Where(m => m.Id == memberId && m.TenantId == tenantId)
            .Select(m => new { CanSignIn = !stuck.Any(s => s.Id == m.SubjectId) })
            .FirstOrDefaultAsync(ct);
        if (member is null)
            return false;

        var otherOwners = db.TenantMembers.AsNoTracking().OwnersOf(tenantId).Where(m => m.Id != memberId);
        if (!await otherOwners.AnyAsync(ct))
            return true;
        return member.CanSignIn && !await otherOwners.AnyAsync(m => !stuck.Any(s => s.Id == m.SubjectId), ct);
    }
}
