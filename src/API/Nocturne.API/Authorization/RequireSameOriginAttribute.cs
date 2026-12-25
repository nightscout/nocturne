using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Extensions;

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

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (IsFromAnotherOrigin(context.HttpContext))
            context.Result = new ForbidResult();
    }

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
