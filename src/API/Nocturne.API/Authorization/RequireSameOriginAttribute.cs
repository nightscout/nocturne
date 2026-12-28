using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Extensions;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// Refuses a request another site's page sent from the person's browser.
/// </summary>
/// <remarks>
/// The default CORS policy (<see cref="Nocturne.API.Multitenancy.CorsOriginPolicy"/>) lets a page on any host of the base
/// domain send this API a JSON body with the person's cookies, and a SameSite cookie does not stop it,
/// since those hosts are one site. That suits reads and ordinary writes between a person's own
/// tenants. An action that gives someone a way in to the account answers only to the page of its own
/// host.
/// <para>
/// A browser names the relation in <c>Sec-Fetch-Site</c>, which a page cannot set, and the page's own
/// address in <c>Origin</c>. Each is checked when it is there, and a caller that sends neither is no
/// browser. The web app's server passes the browser's <c>Origin</c> on, with the host and scheme it
/// browsed to in the <c>X-Forwarded-*</c> headers.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireSameOriginAttribute : Attribute, IAuthorizationFilter
{
    private const string FetchSiteHeader = "Sec-Fetch-Site";
    private const string FetchDestinationHeader = "Sec-Fetch-Dest";

    /// <summary>
    /// Checks only a caller the browser signed in on its own, by a cookie. For an action that clients on
    /// other origins call with a secret or token of their own, as Nightscout's do.
    /// </summary>
    public bool CookieCallersOnly { get; init; }

    /// <summary>
    /// Takes the request from a page's script alone, not from a picture, a frame or a link. The browser
    /// names what it asks for in <c>Sec-Fetch-Dest</c>, which is <c>empty</c> for a script's request.
    /// </summary>
    public bool ScriptRequestsOnly { get; init; }

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (CookieCallersOnly && !IsCookieCaller(context.HttpContext))
            return;

        if (IsFromAnotherOrigin(context.HttpContext) || (ScriptRequestsOnly && !IsScriptRequest(context.HttpContext)))
            context.Result = new ForbidResult();
    }

    private static bool IsScriptRequest(HttpContext httpContext) =>
        httpContext.Request.Headers[FetchDestinationHeader].ToString() is not { Length: > 0 } destination
        || destination.Equals("empty", StringComparison.OrdinalIgnoreCase);

    /// <summary>Any type but those only a header or query can present, so a new one is checked until it is named here.</summary>
    private static bool IsCookieCaller(HttpContext httpContext) =>
        httpContext.GetAuthContext()?.AuthType is not
            (null or AuthType.None or AuthType.LegacyJwt or AuthType.ApiKey or AuthType.OAuthAccessToken or AuthType.DirectGrant
            or AuthType.InstanceKey);

    /// <summary>Whether the page of another host sent the request from a browser.</summary>
    internal static bool IsFromAnotherOrigin(HttpContext httpContext)
    {
        var request = httpContext.Request;
        if (request.Headers[FetchSiteHeader].ToString() is { Length: > 0 } site
            && !site.Equals("same-origin", StringComparison.OrdinalIgnoreCase))
            return true;

        return request.Headers.Origin.ToString() is { Length: > 0 } origin && !IsOwnOrigin(origin, request);
    }

    private static bool IsOwnOrigin(string origin, HttpRequest request) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var from)
        && Uri.TryCreate($"{request.PublicScheme()}://{request.Host}", UriKind.Absolute, out var own)
        && Uri.Compare(
            from, own, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0;
}
