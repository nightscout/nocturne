using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Extensions;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// Refuses a remote person's session (<see cref="AuthType.RemoteSession"/>) at an action an account
/// holder of this server takes for themselves: making a site, joining one by an invite, a creation
/// link or a request, registering a device to be sent alerts, or setting or removing their picture.
/// </summary>
/// <remarks>
/// No scope refuses these: the caller is not yet a member of what they ask for, or, for a device, any
/// member holds the device scopes. <see cref="RequireInteractiveSessionAttribute"/> is not on them,
/// because a session opened from a sign-in link may take them. A remote account reaches a site only
/// through the link between its home server and this one, which ends when that link does; a
/// membership joined here would not. Where a remote person is sent alerts is not decided here, and a
/// remote account's name and picture belong to its home server. Listing and revoking the sessions it
/// holds here stay open to it.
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
