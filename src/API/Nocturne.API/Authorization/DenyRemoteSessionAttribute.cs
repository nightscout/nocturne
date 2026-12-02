using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Extensions;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// Refuses a remote person's session (<see cref="AuthType.RemoteSession"/>) at an action an account
/// holder of this server takes for themselves: making a site, or joining one by an invite, a
/// creation link or a request.
/// </summary>
/// <remarks>
/// No scope gates these, because the caller is not yet a member of what they ask for, and
/// <see cref="RequireInteractiveSessionAttribute"/> is not on them, because a session opened from a
/// sign-in link may take them. A remote account reaches a site only through the link between its
/// home server and this one, which ends when that link does; a membership joined here would not.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class DenyRemoteSessionAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (Refuses(context.HttpContext))
            context.Result = new ForbidResult();
    }

    /// <summary>Whether the filter refuses the request's caller.</summary>
    public static bool Refuses(HttpContext httpContext) =>
        httpContext.GetAuthContext() is { IsAuthenticated: true, AuthType: AuthType.RemoteSession };
}
