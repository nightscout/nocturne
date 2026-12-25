using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// Stages a member's removal under the locks <c>DirectMembership</c> takes first, for a test that ends the
/// transaction itself: one that holds it open for another write to wait on, or rolls it back.
/// </summary>
internal static class MembershipRemovals
{
    /// <summary>
    /// <see cref="MembershipRemoval.StageAsync"/> for the member <paramref name="subjectId"/> is, read under the
    /// locks. <paramref name="unit"/> is pinned to <paramref name="tenantId"/>, with a transaction open.
    /// </summary>
    public static async Task<(OwnerGuardedChange Outcome, IReadOnlyList<OAuthGrantRecord> Grants)> StageAsync(
        DbUnitOfWork unit, GrantRevocationService grantRevocation, Guid tenantId, Guid subjectId, DateTime now,
        CancellationToken ct)
    {
        await TenantMembershipRepository.LockOwnerChangeAsync(unit, tenantId, subjectId, ct);
        await unit.LockMembershipAsync(tenantId, subjectId, ct);
        var members = new TenantMembershipRepository(unit, AccountLinkRoutes.Off);
        var member = (await members.FindMemberAsync(tenantId, subjectId, ct))!;
        return await MembershipRemoval.StageAsync(
            unit, members, grantRevocation, tenantId, member, MembershipEndHow.Removed, now, ct);
    }
}
