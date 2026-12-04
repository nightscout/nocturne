using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Controllers.V4.Wrapped;

/// <summary>
/// The tenant's public year-in-review links: list them, make a link to the whole story or to one slide's card,
/// and delete one. A link serves a snapshot the server composes from the caller's own story when the link is made,
/// at <c>https://wrapped.{baseDomain}/{token}</c>, until the window ends.
/// </summary>
/// <remarks>
/// Only a person's own session with <see cref="Scope.SharingManage"/>, the permission that already makes public
/// links. Making a link also needs <see cref="Scope.ReportsRead"/> and glucose read, checked in the action since a
/// write gate may not name a read scope, and is refused to a share, a history-clamped reader and team staff (whose
/// access ends with the team's), so no one can publish more than they may read. Holders of <see cref="Scope.SharingManage"/> may delete any of the tenant's links.
/// <para>
/// A create refusal is a problem response whose <c>code</c> is one of <see cref="WrappedLinkProblemCodes"/>: 400 for
/// <see cref="WrappedLinkProblemCodes.InvalidImage"/>; 403 for the story's access reasons (history limited, public
/// share, no glucose access); 409 for the rest. Team staff get the shared caller-access-from-team problem (403),
/// and a credential that is not the person's own sign-in or the demo member gets 403 from the class attributes.
/// </para>
/// </remarks>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/wrapped/links")]
[ErrorEnvelope]
[Produces("application/json")]
[RequireScope(Scope.SharingManage)]
[RequireInteractiveSession]
[DenyDemoSubject]
[ClientPropertyName("wrappedLinks")]
public class WrappedLinksController : ControllerBase
{
    /// <summary>The largest request a create takes: two images of at most 2 MB each, and the form's fields.</summary>
    public const long MaxCreateRequestBytes = 6 * 1024 * 1024;

    /// <summary>Every link of the tenant, newest first, including links deleted in the last 30 days.</summary>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(WrappedLinkList), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public ActionResult<WrappedLinkList> GetLinks() => StatusCode(StatusCodes.Status501NotImplemented);

    /// <summary>
    /// Make a public link to the caller's whole story of <paramref name="year"/>, or return the caller's link to it
    /// that still works. <paramref name="card"/> is the coda's summary card as a 1080x1350 PNG and
    /// <paramref name="preview"/> its 1200x630 link preview; the server checks and re-encodes both.
    /// </summary>
    /// <response code="201">A new link.</response>
    /// <response code="200">The caller's link to this story that still works; the uploads are not used.</response>
    // No remote attribute: the generator binds one file named "file" only, and a command cannot carry a File.
    // The web app submits through a hand-written form remote that calls WrappedLinksClient.createStoryLink.
    [HttpPost("story")]
    [RequestSizeLimit(MaxCreateRequestBytes)]
    [ProducesResponseType(typeof(WrappedLinkDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(WrappedLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public ActionResult<WrappedLinkDto> CreateStoryLink(
        [FromForm] int year,
        IFormFile card,
        IFormFile preview) =>
        StatusCode(StatusCodes.Status501NotImplemented);

    /// <summary>
    /// Make a public link to the card of the <paramref name="slideKind"/> slide of the caller's story of
    /// <paramref name="year"/>, or return the caller's link to it that still works. The slide is taken from the
    /// story the server composes, never from the request. <paramref name="card"/> is the slide's 1080x1350 PNG card
    /// and <paramref name="preview"/> its 1200x630 link preview.
    /// </summary>
    /// <response code="201">A new link.</response>
    /// <response code="200">The caller's link to this card that still works; the uploads are not used.</response>
    // No remote attribute, as for CreateStoryLink.
    [HttpPost("card")]
    [RequestSizeLimit(MaxCreateRequestBytes)]
    [ProducesResponseType(typeof(WrappedLinkDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(WrappedLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public ActionResult<WrappedLinkDto> CreateCardLink(
        [FromForm] int year,
        [FromForm] WrappedSlideKind slideKind,
        IFormFile card,
        IFormFile preview) =>
        StatusCode(StatusCodes.Status501NotImplemented);

    /// <summary>
    /// Delete a link. It stops working at once; an image an edge cache holds can still show for up to 10 minutes.
    /// The link stays in the list as deleted for 30 days.
    /// </summary>
    [HttpDelete("{id:guid}")]
    [RemoteCommand(Invalidates = ["GetLinks"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult DeleteLink(Guid id) => StatusCode(StatusCodes.Status501NotImplemented);
}
