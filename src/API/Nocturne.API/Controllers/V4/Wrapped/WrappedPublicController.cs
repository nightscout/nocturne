using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Controllers.V4.Wrapped;

/// <summary>
/// A public year-in-review link, read by anyone who holds its token: the frozen snapshot and its two images.
/// Served only on the reserved host <c>wrapped.{baseDomain}</c>, which carries no tenant, no share and no caller.
/// </summary>
/// <remarks>
/// <para>
/// A token is checked for shape (16 Crockford base32 characters) before any lookup. An unknown, expired or
/// deleted token, or any request on another host, gets the same empty 404.
/// </para>
/// <para>
/// This is the one controller that sets <c>Cache-Control: public</c> on data a person published, by hand rather
/// than through <c>[ResponseCache]</c>. The rule that tenant reads are never cached publicly is about reads that
/// differ per caller; every caller of a token gets the same bytes here. Images are <c>public, max-age=600</c> with
/// <c>X-Robots-Tag: noindex, nofollow, noarchive</c>, so a deleted link's images can show at the edge for up to 10
/// minutes. The server's own response cache skips this controller's paths (<c>Program</c>), so a delete stops them
/// at the origin at once and multi-megabyte images do not push tenant entries out of it. The snapshot is
/// <c>private, no-store</c>.
/// </para>
/// </remarks>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/public/wrapped/{token}")]
[ErrorEnvelope]
[AllowAnonymous]
[EnableRateLimiting(ServiceRegistrationExtensions.WrappedPublicRateLimitPolicy)]
[ClientPropertyName("wrappedPublic")]
public class WrappedPublicController(WrappedPublicReader reader) : ControllerBase
{
    public const string ImageCacheControl = "public, max-age=600";

    public const string RobotsTag = "noindex, nofollow, noarchive";

    /// <summary>The snapshot the link serves.</summary>
    [HttpGet]
    [RemoteQuery]
    [Produces("application/json")]
    [ProducesResponseType(typeof(WrappedPublicLink), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WrappedPublicLink>> GetPublicLink(
        [CredentialRouteValue] string token, CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!HttpContext.IsWrappedPublicAccess() || await reader.ReadAsync(token, cancellationToken) is not { } link)
            return Missing();

        Response.Headers["X-Robots-Tag"] = RobotsTag;
        return Ok(link);
    }

    /// <summary>
    /// One of the link's images as <c>image/png</c>, with its SHA-256 as the <c>ETag</c>. A request whose
    /// <c>If-None-Match</c> holds that tag gets 304.
    /// </summary>
    [HttpGet("images/{format}")]
    [HttpHead("images/{format}")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, "image/png")]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetImage(
        [CredentialRouteValue] string token, WrappedCardFormat format, CancellationToken cancellationToken = default)
    {
        if (!HttpContext.IsWrappedPublicAccess()
            || await reader.ReadImageAsync(token, format, KnownTags(), cancellationToken) is not { } image)
        {
            Response.Headers.CacheControl = "private, no-store";
            return Missing();
        }

        Response.Headers.CacheControl = ImageCacheControl;
        Response.Headers["X-Robots-Tag"] = RobotsTag;
        Response.Headers.ETag = $"\"{image.Sha256}\"";
        return image.Data is null
            ? StatusCode(StatusCodes.Status304NotModified)
            : File(image.Data, image.ContentType);
    }

    /// <summary>
    /// A bare 404, the same for every miss, so a token cannot be told apart from another by the answer; the
    /// status-code pages fill it in as they do the 404 of every path the wrapped host does not serve.
    /// </summary>
    private EmptyResult Missing()
    {
        Response.StatusCode = StatusCodes.Status404NotFound;
        return new EmptyResult();
    }

    /// <summary>The bare SHA-256 tags of <c>If-None-Match</c>; weak tags count, since the bytes of a tag never change.</summary>
    private IReadOnlyCollection<string> KnownTags() =>
        EntityTagHeaderValue.TryParseList(Request.Headers.IfNoneMatch, out var tags)
            ? [.. tags.Select(t => t.Tag.ToString().Trim('"'))]
            : [];
}
