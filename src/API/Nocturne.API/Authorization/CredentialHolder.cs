using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// The member a credential belongs to, for a rule that asks what they may do rather than what they granted the
/// credential. A token imported from Nightscout belongs to the site's device account, which holds every scope.
/// </summary>
internal static class CredentialHolder
{
    /// <summary>Whether the holder's membership of the site holds <paramref name="scope"/>.</summary>
    public static bool Holds(HttpContext httpContext, string scope) =>
        httpContext.GetAuthContext() is { SubjectId: { } holder }
        && httpContext.GetTenantContext() is { TenantId: var tenant }
        && RequestMembership.Of(httpContext, holder, tenant)?.Membership is { } membership
        && Scope.Satisfies(Scope.NormalizeMemberPermissions(membership.Access.EffectivePermissions), scope);
}
