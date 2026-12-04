using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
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
/// This is the one controller that sets <c>Cache-Control: public</c>, by hand rather than through
/// <c>[ResponseCache]</c>. The rule that tenant reads are never cached publicly is about reads that differ per
/// caller; every caller of a token gets the same bytes here. Images are <c>public, max-age=600</c> with
/// <c>X-Robots-Tag: noindex, nofollow, noarchive</c>, so a deleted link's images can show at the edge for up to
/// 10 minutes. The snapshot is <c>private, no-store</c>.
/// </para>
/// </remarks>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/public/wrapped/{token}")]
[ErrorEnvelope]
[AllowAnonymous]
[ClientPropertyName("wrappedPublic")]
public class WrappedPublicController : ControllerBase
{
    /// <summary>The snapshot the link serves.</summary>
    [HttpGet]
    [RemoteQuery]
    [Produces("application/json")]
    [ProducesResponseType(typeof(WrappedPublicLink), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<WrappedPublicLink> GetPublicLink([CredentialRouteValue] string token) =>
        StatusCode(StatusCodes.Status501NotImplemented);

    /// <summary>
    /// One of the link's images as <c>image/png</c>, with its SHA-256 as the <c>ETag</c>. A request whose
    /// <c>If-None-Match</c> holds that tag gets 304.
    /// </summary>
    [HttpGet("images/{format}")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, "image/png")]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetImage([CredentialRouteValue] string token, WrappedCardFormat format) =>
        StatusCode(StatusCodes.Status501NotImplemented);
}
