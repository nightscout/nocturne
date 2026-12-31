using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Whether a person still has access through a grant, for work that sends something to their app or phone with no request
/// of theirs to authenticate.
/// </summary>
public sealed class GrantAccess(
    IOAuthGrantRepository grants, ITenantMembershipRepository members, ITenantAccessor tenant, TimeProvider time)
{
    /// <summary>
    /// Whether <paramref name="grantId"/> is in force, belongs to <paramref name="subjectId"/> and gives
    /// <paramref name="scope"/>, and the person's account and membership of the current site give it too. A request with
    /// the grant is held to the same. It reads the database each time, and says nothing of an inactive site.
    /// </summary>
    public async Task<bool> StillGivesAsync(Guid grantId, Guid subjectId, string scope, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return await grants.GetAsync(grantId, ct) is { RevokedAt: null } grant
            && grant.SubjectId == subjectId
            && !OAuthGrantState.IsExpiredAt(grant.ExpiresAt, now)
            && await members.ReadSubjectMembershipAsync(subjectId, tenant.TenantId, now, ct)
                is { IsActive: true, Membership.Access.EffectivePermissions: { } permissions }
            && Gives(permissions, grant.Scopes, scope);
    }

    /// <summary>Whether a grant with <paramref name="grantScopes"/> gives <paramref name="scope"/> to a member with <paramref name="memberPermissions"/>.</summary>
    public static bool Gives(IReadOnlySet<string> memberPermissions, IEnumerable<string> grantScopes, string scope) =>
        Scope.Satisfies(
            MemberScopeResolver.Resolve(memberPermissions, AuthType.OAuthAccessToken, Scope.Normalize(grantScopes)), scope);
}
