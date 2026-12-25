using Microsoft.AspNetCore.Http;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>A request as <see cref="MemberScopeMiddleware"/> leaves it for a member, from what the start of the request read.</summary>
internal static class MemberRequests
{
    public static DefaultHttpContext Start(
        IServiceProvider services, RequestMembership read, AuthType authType = AuthType.SessionCookie,
        IReadOnlyCollection<string>? credentialScopes = null, bool credentialLimitTo24Hours = false)
    {
        var auth = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = authType,
            SubjectId = read.SubjectId,
            TenantId = read.TenantId,
            SessionId = authType == AuthType.SessionCookie ? LiveSession.Id : null,
            LimitTo24Hours = credentialLimitTo24Hours,
        };
        var context = new DefaultHttpContext { RequestServices = services };
        context.SetAuthContext(auth);
        read.StoreOn(context);
        if (read.Membership is not { } membership)
            return context;

        var ownScopes = (credentialScopes ?? []).ToHashSet();
        var permissions = membership.Access.EffectivePermissions;
        var resolved = MemberScopeResolver.Resolve(permissions, authType, ownScopes);
        var clamped = MemberScopeResolver.IsHistoryClamped(
            credentialLimitTo24Hours, membership.Access.LimitTo24Hours, permissions, authType);
        context.SetGrantedScopes(resolved);
        context.SetGrantCeiling(GrantCeiling.Of(
            membership.Access, membership.Direct, resolved, clamped, authType, ownScopes, credentialLimitTo24Hours));
        auth.FoldMembershipLimit(clamped);
        return context;
    }
}
