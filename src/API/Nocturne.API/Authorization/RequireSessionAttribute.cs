using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Extensions;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// Refuses an authenticated request whose credential is not a session
/// (<see cref="SessionCredentials.IsSession"/>).
/// </summary>
/// <remarks>
/// Wider than <see cref="RequireInteractiveSessionAttribute"/>: a remote person's session and one
/// opened from a sign-in link pass, since each may end itself and the others of its account. A
/// delegated credential has no session, and what it was given is not the person's sign-ins. Neither
/// has a platform-access visit: the operator sees to their own sign-ins on their own site.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireSessionAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (context.HttpContext.GetAuthContext() is { IsAuthenticated: true } auth
            && !SessionCredentials.IsSession(auth.AuthType))
            context.Result = new ForbidResult();
    }
}
