using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;

namespace Nocturne.API.Authorization;

/// <summary>
/// Refuses a request another site's page sent from the person's browser.
/// </summary>
/// <remarks>
/// The default CORS policy (<see cref="CorsOriginPolicy"/>) lets a page on any host of the base
/// domain send this API a JSON body with the person's cookies, and a SameSite cookie does not stop it,
/// since those hosts are one site. That suits reads and ordinary writes between a person's own
/// tenants. An action that gives someone a way in to the account answers only to the page of its own
/// host.
/// <para>
/// A browser names the relation in <c>Sec-Fetch-Site</c>, which a page cannot set. One too old to send
/// it is judged by <c>Origin</c>, against the hosts that policy lets through; any other origin's
/// preflight is already refused. The web app's server sends neither as another host of the domain, and
/// checks the browser's origin itself before it calls here.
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

    private static bool IsFromAnotherOrigin(HttpContext httpContext)
    {
        var request = httpContext.Request;
        if (request.Headers[FetchSiteHeader].ToString() is { Length: > 0 } site)
            return !site.Equals("same-origin", StringComparison.OrdinalIgnoreCase);

        var baseDomain = httpContext.RequestServices.GetRequiredService<IOptions<BaseDomainOptions>>().Value.BaseDomain;
        return request.Headers.Origin.ToString() is { Length: > 0 } origin
            && CorsOriginPolicy.IsAllowed(origin, baseDomain ?? "", allowLocalhost: false)
            && !new Uri(origin).Host.Equals(request.Host.Host, StringComparison.OrdinalIgnoreCase);
    }
}
