using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.API.RateLimiting;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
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
/// links. A link gives its snapshot to anyone, so making one is bounded by what the caller may give
/// (<see cref="HttpContextExtensions.CallerGrantCeiling"/>), not by the sum of their reasons: it needs
/// <see cref="Scope.ReportsRead"/> and glucose read in that ceiling, checked in the action since a write gate may not
/// name a read scope; the story is composed from the ceiling's scopes; and it is refused to a share, a caller whose
/// ceiling is limited to 24 hours and team staff (whose access ends with the team's). Holders of
/// <see cref="Scope.SharingManage"/> may delete any of the tenant's links.
/// <para>
/// A create refusal is a problem response whose <c>code</c> is one of <see cref="WrappedLinkProblemCodes"/>: 400 for
/// <see cref="WrappedLinkProblemCodes.InvalidImage"/>; 403 for the caller's and the story's access reasons (history
/// limited, public share, access that ends, no glucose access); 409 for the rest. Team staff get the shared
/// caller-access-from-team problem (409), a caller without <see cref="Scope.ReportsRead"/> the missing-scope problem,
/// and a credential that is not the person's own sign-in or the demo member a bare 403 from the class attributes.
/// The list carries the refusal a create would get from the caller alone (<see cref="WrappedLinkList.CreateRefusal"/>),
/// and <see cref="GetSnapshot"/> the snapshot a create would store, which the browser draws the uploads from.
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
public class WrappedLinksController(
    IWrappedLinkService links,
    ICategoryReadContext readContext,
    IAuthAuditService audit) : ControllerBase
{
    /// <summary>The largest request a create takes: two images of at most 2 MB each, and the form's fields.</summary>
    public const long MaxCreateRequestBytes = 6 * 1024 * 1024;

    /// <summary>
    /// Every link of the tenant, newest first, including links deleted in the last 30 days, and why the caller may
    /// not make one, if they may not. Open to the demo member, so the web app can say why it makes none.
    /// </summary>
    [HttpGet]
    [RemoteQuery]
    [OpenToDemoSubject(DemoSubjectOpening.Read)]
    [ProducesResponseType(typeof(WrappedLinkList), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WrappedLinkList>> GetLinks(CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        var list = await links.ListAsync(HttpContext.GetSubjectId(), cancellationToken);
        var refusal = await CreateRefusalAsync(cancellationToken);
        return Ok(new WrappedLinkList
        {
            Links = list.Links,
            CreateRefusal = refusal is null ? null : WrappedLinkProblemCodes.ProblemOf(refusal),
        });
    }

    /// <summary>
    /// The snapshot a link to the caller's story of <paramref name="year"/>, or to its <paramref name="slideKind"/>
    /// card, would store if they made it now, composed exactly as the create composes it and saved nowhere; or why
    /// the create would be refused. The browser draws the link's card and preview from it.
    /// </summary>
    [HttpGet("snapshot")]
    [RemoteQuery]
    [ProducesResponseType(typeof(WrappedLinkSnapshot), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WrappedLinkSnapshot>> GetSnapshot(
        [FromQuery] int year,
        [FromQuery] WrappedLinkKind kind,
        [FromQuery] WrappedSlideKind? slideKind = null,
        CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        if ((kind == WrappedLinkKind.Card) != slideKind.HasValue)
            return BadRequest();
        if (HttpContext.GetSubjectId() is not { } subject)
            return Challenge();
        if (await CreateRefusalAsync(cancellationToken) is { } refusal)
            return Ok(new WrappedLinkSnapshot { Refusal = WrappedLinkProblemCodes.ProblemOf(refusal) });

        var composed = await links.ComposeAsync(kind, year, slideKind, CallerOf(subject), cancellationToken);
        return Ok(composed.Refusal is { } code
            ? new WrappedLinkSnapshot { Refusal = WrappedLinkProblemCodes.ProblemOf(code) }
            : new WrappedLinkSnapshot { Story = composed.Story, Card = composed.Card });
    }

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
    [LimitPerPerson<WrappedLinkCreateLimiter>]
    [ProducesResponseType(typeof(WrappedLinkDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(WrappedLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<ActionResult<WrappedLinkDto>> CreateStoryLink(
        [FromForm] int year,
        IFormFile card,
        IFormFile preview,
        CancellationToken cancellationToken = default) =>
        CreateAsync(WrappedLinkKind.Story, year, null, card, preview, cancellationToken);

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
    [LimitPerPerson<WrappedLinkCreateLimiter>]
    [ProducesResponseType(typeof(WrappedLinkDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(WrappedLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<ActionResult<WrappedLinkDto>> CreateCardLink(
        [FromForm] int year,
        [FromForm] WrappedSlideKind slideKind,
        IFormFile card,
        IFormFile preview,
        CancellationToken cancellationToken = default) =>
        CreateAsync(WrappedLinkKind.Card, year, slideKind, card, preview, cancellationToken);

    /// <summary>
    /// Delete a link. It stops working at once; an image an edge cache holds can still show for up to 10 minutes.
    /// The link stays in the list as deleted for 30 days.
    /// </summary>
    [HttpDelete("{id:guid}")]
    [RemoteCommand(Invalidates = ["GetLinks"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DeleteLink(Guid id, CancellationToken cancellationToken = default)
    {
        if (HttpContext.GetSubjectId() is not { } subject)
            return Challenge();
        if (!await links.DeleteAsync(id, subject, cancellationToken))
            return NotFound();

        await AuditAsync(AuthAuditEventType.WrappedLinkDeleted, id);
        return NoContent();
    }

    private async Task<ActionResult<WrappedLinkDto>> CreateAsync(
        WrappedLinkKind kind, int year, WrappedSlideKind? slideKind, IFormFile card, IFormFile preview, CancellationToken ct)
    {
        if (HttpContext.GetSubjectId() is not { } subject || await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();
        if (await CreateRefusalAsync(ct) is { } refusal)
            return RefusalOf(refusal);

        if (card.Length > WrappedLinkImages.MaxBytes || preview.Length > WrappedLinkImages.MaxBytes)
            return Refuse(WrappedLinkProblemCodes.InvalidImage);

        var uploads = new WrappedLinkUploads(await ReadAsync(card, ct), await ReadAsync(preview, ct));
        WrappedLinkResult result;
        try
        {
            result = await links.CreateAsync(kind, year, slideKind, uploads, CallerOf(subject), HttpContext.MemberCaller(), ct);
        }
        catch (CallerAccessLoweredException lowered)
        {
            return (ActionResult)await this.JudgeAgainAsync(
                lowered, Scope.SharingManage,
                async () => (await CreateAsync(kind, year, slideKind, card, preview, ct)).Result!);
        }

        if (result.Refusal is { } code)
            return Refuse(code);

        var link = result.Link!;
        if (!result.Created)
            return Ok(link);

        await AuditAsync(AuthAuditEventType.WrappedLinkCreated, link.Id);
        return StatusCode(StatusCodes.Status201Created, link);
    }

    /// <summary>
    /// The caller as a link's story is composed for: the scopes of what they may give
    /// (<see cref="HttpContextExtensions.CallerGrantCeiling"/>), which <see cref="CreateRefusalAsync"/> has found.
    /// </summary>
    private WrappedCaller CallerOf(Guid subject) => new(
        subject, HttpContext.CallerGrantCeiling()!.Scopes, HasAccount, HistoryClamped: false);

    private bool HasAccount => !DenyNoAccountViewerAttribute.Refuses(HttpContext);

    /// <summary>
    /// The problem code a create would get from the caller alone, or null when they may make a link. A link gives its
    /// snapshot to anyone, so it reads what the caller may give (<see cref="HttpContextExtensions.CallerGrantCeiling"/>):
    /// a caller with no direct reason (team staff), one whose access ends, or one limited to 24 hours makes none, and
    /// one who may give no glucose data has no story to give.
    /// </summary>
    private async Task<string?> CreateRefusalAsync(CancellationToken ct)
    {
        if (readContext.IsShare)
            return WrappedLinkProblemCodes.PublicShare;
        if (await DenyDemoSubjectAttribute.RefusesAsync(HttpContext))
            return WrappedLinkProblemCodes.DemoMember;
        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return CallerAccessFromTeam.Code;
        if (ceiling.AccessEndsAt is not null)
            return WrappedLinkProblemCodes.AccessEnds;
        if (ceiling.HistoryClamped)
            return WrappedLinkProblemCodes.HistoryLimited;
        if (!Scope.Satisfies(ceiling.Scopes, Scope.ReportsRead))
            return ScopeForbiddenResult.MissingScopeCode;
        if (!WrappedAccess.Of(ceiling.Scopes, HasAccount).Glucose)
            return WrappedLinkProblemCodes.NoGlucoseAccess;
        return null;
    }

    private ObjectResult RefusalOf(string code) => code switch
    {
        CallerAccessFromTeam.Code => this.CallerAccessFromTeamProblem(),
        ScopeForbiddenResult.MissingScopeCode => this.ForbiddenForScope(Scope.ReportsRead),
        _ => Refuse(code),
    };

    private ObjectResult Refuse(string code) => this.ProblemWithCode(code, Details.GetValueOrDefault(code), StatusOf(code));

    public static int StatusOf(string code) => code switch
    {
        WrappedLinkProblemCodes.InvalidImage => StatusCodes.Status400BadRequest,
        WrappedLinkProblemCodes.HistoryLimited or WrappedLinkProblemCodes.PublicShare or WrappedLinkProblemCodes.NoGlucoseAccess
            or WrappedLinkProblemCodes.AccessEnds or WrappedLinkProblemCodes.DemoMember
            => StatusCodes.Status403Forbidden,
        _ => StatusCodes.Status409Conflict,
    };

    private static readonly Dictionary<string, string> Details = new()
    {
        [WrappedLinkProblemCodes.NotInWindow] = "The year in review is not open.",
        [WrappedLinkProblemCodes.NotEnoughData] = "The year does not have enough data for a year in review.",
        [WrappedLinkProblemCodes.HistoryLimited] = "You can see the last 24 hours only.",
        [WrappedLinkProblemCodes.PublicShare] = "A public share link cannot make a public link.",
        [WrappedLinkProblemCodes.NoGlucoseAccess] = "You cannot see glucose data.",
        [WrappedLinkProblemCodes.NoTimeZone] = "The site has no time zone.",
        [WrappedLinkProblemCodes.TooManyLinks] = "The site has the most public links that it can have.",
        [WrappedLinkProblemCodes.SlideNotInStory] = "Your year in review does not have this slide.",
        [WrappedLinkProblemCodes.InvalidImage] = "An image is not a PNG of the correct size.",
        [WrappedLinkProblemCodes.SnapshotTooLarge] = "The year in review is too large for a public link.",
        [WrappedLinkProblemCodes.AccessEnds] = "Your access ends on a date, so you cannot make a public link.",
        [WrappedLinkProblemCodes.DemoMember] = "The demo account cannot make a public link.",
        [WrappedLinkProblemCodes.AccessFromTeam] = "Your access to this site comes only from a team.",
        [WrappedLinkProblemCodes.MissingScope] = "You cannot see reports.",
    };

    private static async Task<byte[]> ReadAsync(IFormFile file, CancellationToken ct)
    {
        using var buffer = new MemoryStream((int)file.Length);
        await file.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private Task AuditAsync(string eventType, Guid linkId) => audit.LogAsync(
        eventType,
        HttpContext.GetSubjectId(),
        success: true,
        ipAddress: HttpContext.GetClientAddress(),
        userAgent: Request.Headers.UserAgent.ToString(),
        detailsJson: JsonSerializer.Serialize(new { linkId }));
}
