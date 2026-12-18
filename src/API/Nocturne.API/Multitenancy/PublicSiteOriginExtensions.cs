using Microsoft.Extensions.Options;
using Nocturne.API.Extensions;

namespace Nocturne.API.Multitenancy;

/// <summary>
/// The address a person, browser or device opens for the site a request resolved to.
/// </summary>
public static class PublicSiteOriginExtensions
{
    /// <summary>
    /// The origin of the site <paramref name="context"/> resolved to, for an address handed to a
    /// person or a device.
    /// </summary>
    /// <remarks>
    /// A site answers on its own host. The apex answers only as the sole site of a single-site
    /// install, which may serve no subdomain, so a request there keeps the apex. The request host
    /// only chooses between the two: the origin is the configured base domain and the resolved
    /// site's slug, never a header the caller sent. A public share host names its site's origin
    /// too, since it honours no credential. The request's own scheme and host are used only when
    /// no base domain is configured.
    /// </remarks>
    public static string PublicSiteOrigin(this BaseDomainOptions options, HttpContext context)
    {
        var onSubdomain =
            SubdomainParser.Extract(context.Request.Host.Host, options.BaseDomain) is not null;
        var origin = onSubdomain && context.GetTenantContext() is { } site
            ? options.TenantOrigin(site.Slug)
            : options.PublicOrigin;

        return origin ?? $"{context.Request.PublicScheme()}://{context.Request.Host}";
    }

    /// <inheritdoc cref="PublicSiteOrigin(BaseDomainOptions, HttpContext)"/>
    public static string PublicSiteOrigin(this HttpContext context) =>
        context.RequestServices.GetRequiredService<IOptions<BaseDomainOptions>>()
            .Value.PublicSiteOrigin(context);
}
