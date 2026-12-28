using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// How the dev-only snapshot import removes and restores memberships: through
/// <see cref="MembershipReasons"/>, so a restored member has its direct reason.
/// </summary>
/// <remarks>
/// It takes no owners lock, checks no last owner and writes no audit row but the joined and removed
/// rows <see cref="MembershipReasons"/> writes for every membership, so only the dev snapshot import
/// may call it; <c>MembershipWriteGuardTests</c> pins that.
/// </remarks>
public static class DevSnapshotMemberships
{
    /// <summary>
    /// Takes the lock of every membership <paramref name="tenantIds"/> hold and of every one in
    /// <paramref name="restored"/>, in one call inside the import's transaction: tenant by tenant, a later one's
    /// could come before an earlier one's (<see cref="LockRank.Membership"/>). It leaves the context pinned to
    /// the last tenant.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    public static async Task LockMembersAsync(
        NocturneDbContext db, IEnumerable<Guid> tenantIds, IEnumerable<(Guid TenantId, Guid SubjectId)> restored,
        CancellationToken ct)
    {
        var memberships = restored.ToList();
        foreach (var tenantId in tenantIds)
        {
            await db.PinTenantAsync(tenantId, ct);
            var subjectIds = await db.TenantMembers.AsNoTracking()
                .Where(m => m.TenantId == tenantId)
                .Select(m => m.SubjectId)
                .ToListAsync(ct);
            memberships.AddRange(subjectIds.Select(subjectId => (tenantId, subjectId)));
        }

        await db.LockMembershipsAsync(memberships, ct);
    }

    /// <summary>
    /// Removes every membership of <paramref name="tenantId"/> with its reasons and role links, and
    /// saves, in a transaction under their locks (<see cref="MembershipLock"/>): the caller's, when it
    /// has one open.
    /// </summary>
    public static Task RemoveMembersOfTenantAsync(NocturneDbContext db, Guid tenantId, CancellationToken ct) =>
        db.ExecuteInTransactionAsync(async token =>
        {
            var members = await db.TenantMembers.Where(m => m.TenantId == tenantId).ToListAsync(token);
            await db.LockMembershipsAsync(members.Select(m => (m.TenantId, m.SubjectId)), token);
            foreach (var member in members)
                await MembershipReasons.RemoveMemberAsync(db, member, MembershipEndHow.System, token);
            await db.SaveChangesAsync(token);
        }, ct);

    /// <summary>
    /// Restores <paramref name="member"/>, which carries only its row-only state, with a direct reason
    /// that gives <paramref name="direct"/>. The import holds its lock (<see cref="LockMembersAsync"/>), which
    /// <see cref="MembershipReasons.AddNewMemberAsync"/> asks for again when it gives a role to a subject not
    /// of this server or with no row.
    /// </summary>
    public static Task RestoreAsync(
        NocturneDbContext db, TenantMemberEntity member, MembershipGrant direct, Guid? createdFromInviteId,
        CancellationToken ct) =>
        MembershipReasons.AddNewMemberAsync(
            db, member, direct, createdFromInviteId, MembershipJoinHow.System, by: null, source: null, ct);
}
