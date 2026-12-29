using System.Text.Json.Serialization;
using Nocturne.API.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Identity;
using OpenApi.Remote.Attributes;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Extensions;

namespace Nocturne.API.Controllers.V4.Identity;

/// <summary>
/// The tenant's public share link. A caller can read the link state, reveal the link, rotate the
/// link, turn sharing off, choose full history or the last 24 hours, and set the scopes the link
/// shares. All operations require the <c>sharing.manage</c> permission.
/// </summary>
/// <remarks>
/// The link is served at {token}.share.{baseDomain}.
/// </remarks>
[ApiController]
[Tags("Identity")]
[Route("api/v4/share")]
[Produces("application/json")]
[Authorize]
public class ShareLinkController : ControllerBase
{
    private readonly IShareLinkService _shareLinkService;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly IAuthAuditService _auditService;

    public ShareLinkController(
        IShareLinkService shareLinkService,
        ITenantAccessor tenantAccessor,
        IAuthAuditService auditService)
    {
        _shareLinkService = shareLinkService;
        _tenantAccessor = tenantAccessor;
        _auditService = auditService;
    }

    /// <summary>Get the current public share link state.</summary>
    [HttpGet]
    [RequireScope(Scope.SharingManage)]
    [RemoteQuery]
    [ProducesResponseType(typeof(ShareLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ShareLinkDto>> GetShareLink(CancellationToken ct)
    {
        var link = await _shareLinkService.GetAsync(_tenantAccessor.TenantId, ct);
        var ceiling = HttpContext.CallerGrantCeiling();
        link.CallerAccessEndsAt = ceiling?.AccessEndsAt;
        link.CallerMayNotAddScopes = link.FullHistory && ceiling is { HistoryClamped: true };
        if (ceiling is not null)
        {
            link.CallerMayNotShareScopes = link.ShareableScopes
                .Where(scope => Scope.ValidateDelegation([scope], ceiling.Scopes) is not null)
                .ToList();
        }

        return Ok(link);
    }

    /// <summary>
    /// Show the live link in the clear. A command rather than a query so the secret travels only
    /// when the owner asks for it, instead of on every read of the sharing settings. Succeeds
    /// with a null URL and <c>canReveal</c> false in the cases
    /// <see cref="TenantRecord.ShareTokenEncrypted"/> lists. Refused (403) to a caller who cannot read every
    /// category the link shares, or who is limited to the last 24 hours while it shares full history.
    /// </summary>
    [HttpPost("reveal")]
    [RequireInteractiveSession]
    [RequireScope(Scope.SharingManage)]
    [RemoteCommand]
    [ProducesResponseType(typeof(ShareLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ShareLinkDto>> RevealShareLink(CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (HttpContext.CallerGrantCeiling() is null)
            return this.CallerAccessFromTeamProblem();

        ObjectResult? Refusal(ShareLinkDto shown) => this.SharingRefusal(SharedNow(shown), shown.FullHistory);

        if (Refusal(await _shareLinkService.GetAsync(_tenantAccessor.TenantId, ct)) is { } refusal)
            return refusal;

        // Judged again on what was read with the token, which can have changed since the read above.
        var link = await _shareLinkService.RevealAsync(_tenantAccessor.TenantId, ct);
        if (Refusal(link) is { } changed)
            return changed;

        // Logged on the outcome, not the request: a reveal that produced nothing gave nothing away.
        // Why it is audited at all: <see cref="AuthAuditEventType.ShareLinkRevealed"/>.
        if (link.Url != null)
        {
            await _auditService.LogAsync(
                AuthAuditEventType.ShareLinkRevealed,
                HttpContext.GetSubjectId(),
                success: true,
                ipAddress: HttpContext.GetClientAddress(),
                userAgent: Request.Headers.UserAgent.ToString());
        }

        return Ok(link);
    }

    /// <summary>
    /// Mint a new share token — enables sharing, or rotates an existing link. The previous link
    /// stops working immediately. Refused (403) to a caller who cannot read every category the new link
    /// shares, or who is limited to the last 24 hours while it shares full history.
    /// </summary>
    /// <param name="replace">
    /// What the caller means to do. True replaces a link that is on: refused (409, <c>share_link_off</c>) while the
    /// link is off, so a link that was turned off meanwhile stays off. False turns on a link that is off: refused (409,
    /// <c>share_link_on</c>) while the link is on, so a link that was turned on meanwhile keeps working. Without it, a
    /// link that is off is turned on and a link that is on is replaced.
    /// </param>
    /// <param name="linkCreatedAt">
    /// The <see cref="ShareLinkDto.LinkCreatedAt"/> of the link the caller means to replace, which makes
    /// <paramref name="replace"/> true unless it is given. While a link made at another time is on, the change is
    /// refused (409, <c>share_link_replaced</c>), so a link the caller has not read keeps working. Without it,
    /// whichever link is on is replaced.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("rotate")]
    [RequireInteractiveSession]
    [RequireScope(Scope.SharingManage)]
    [RemoteCommand(Invalidates = ["GetShareLink"])]
    [ProducesResponseType(typeof(ShareLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ShareLinkDto>> RotateShareLink(
        [FromQuery] bool? replace = null,
        [FromQuery] DateTime? linkCreatedAt = null,
        CancellationToken ct = default)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (this.PublicSharingEndDateRefusal() is { } dated)
            return dated;

        return await ChangeAsync(
            link => IntentRefusal(link, replace, linkCreatedAt)
                ?? this.SharingRefusal(link.Enabled ? link.Scopes : link.NewLinkScopes, link.FullHistory),
            allows => _shareLinkService.RotateAsync(_tenantAccessor.TenantId, allows, HttpContext.MemberCaller(), ct),
            () => RotateShareLink(replace, linkCreatedAt, ct), ct);
    }

    /// <summary>Disable public sharing and invalidate the current link.</summary>
    [HttpDelete]
    [RequireScope(Scope.SharingManage)]
    [RemoteCommand(Invalidates = ["GetShareLink"])]
    [ProducesResponseType(typeof(ShareLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ShareLinkDto>> DisableShareLink(CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (this.PublicSharingEndDateRefusal() is { } dated)
            return dated;

        return await ChangeAsync(
            refusal: null,
            async _ => await _shareLinkService.DisableAsync(_tenantAccessor.TenantId, HttpContext.MemberCaller(), ct),
            () => DisableShareLink(ct), ct);
    }

    /// <summary>
    /// Choose whether the public view shows full history or only the last 24 hours. Full history is refused (403) to
    /// a caller limited to the last 24 hours, and to one who cannot read every category the link shares. Refused
    /// (409, <c>share_link_off</c>) while the link is off, since a new link starts with the last 24 hours.
    /// </summary>
    [HttpPut("full-history")]
    [RequireInteractiveSession]
    [RequireScope(Scope.SharingManage)]
    [RemoteCommand(Invalidates = ["GetShareLink"])]
    [ProducesResponseType(typeof(ShareLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ShareLinkDto>> SetShareLinkFullHistory(
        [FromBody] SetShareFullHistoryRequest request, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (this.PublicSharingEndDateRefusal() is { } dated)
            return dated;

        return await ChangeAsync(
            link => LinkOffRefusal(link, ShareLinkProblemCodes.ChangeWhileOffDetail)
                ?? (request.FullHistory ? this.SharingRefusal(link.Scopes, fullHistory: true) : null),
            allows => _shareLinkService.SetFullHistoryAsync(
                _tenantAccessor.TenantId, request.FullHistory, allows, HttpContext.MemberCaller(), ct),
            () => SetShareLinkFullHistory(request, ct), ct);
    }

    /// <summary>
    /// Set which data categories anonymous viewers can see. Scopes must be read-permission atoms
    /// drawn from <c>Scope.PublicShareScopes</c>; an empty list keeps the link live but
    /// shares nothing. A caller limited to the last 24 hours cannot add one to a link that shares full
    /// history (403), but may take one away. Refused (409, <c>share_link_off</c>) while the link is off, since a new
    /// link starts with its own categories.
    /// </summary>
    [HttpPut("scopes")]
    [RequireInteractiveSession]
    [RequireScope(Scope.SharingManage)]
    [RemoteCommand(Invalidates = ["GetShareLink"])]
    [ProducesResponseType(typeof(ShareLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<ShareLinkDto>> SetShareLinkScopes(
        [FromBody] SetShareScopesRequest request, CancellationToken ct) =>
        ChangeScopesAsync(
            _ => request.Scopes,
            allows => _shareLinkService.SetScopesAsync(
                _tenantAccessor.TenantId, request.Scopes, allows, HttpContext.MemberCaller(), ct),
            () => SetShareLinkScopes(request, ct), ct);

    /// <summary>
    /// Turn one data category of the link on or off, and leave the others as they are stored, whatever the caller last
    /// read. Judged on what the link then shares, and refused, as the full list is (<c>PUT /api/v4/share/scopes</c>).
    /// A category that is already as asked for stays so.
    /// </summary>
    /// <param name="scope">The category, one of <c>shareableScopes</c>.</param>
    /// <param name="request">Whether the link shares it.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("scopes/{scope}")]
    [RequireInteractiveSession]
    [RequireScope(Scope.SharingManage)]
    [RemoteCommand(Invalidates = ["GetShareLink"])]
    [ProducesResponseType(typeof(ShareLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<ShareLinkDto>> SetShareLinkScope(
        string scope, [FromBody] SetShareScopeRequest request, CancellationToken ct) =>
        ChangeScopesAsync(
            link => ShareLinkService.Switched(link.Scopes, scope, request.Shared),
            allows => _shareLinkService.SwitchScopeAsync(
                _tenantAccessor.TenantId, scope, request.Shared, allows, HttpContext.MemberCaller(), ct),
            () => SetShareLinkScope(scope, request, ct), ct);

    /// <summary>
    /// <see cref="ChangeAsync"/> for a change after which the link shares <paramref name="result"/> of the link it
    /// changes.
    /// </summary>
    private async Task<ActionResult<ShareLinkDto>> ChangeScopesAsync(
        Func<ShareLinkDto, IReadOnlyList<string>> result,
        Func<Func<ShareLinkDto, bool>?, Task<ShareLinkDto?>> change,
        Func<Task<ActionResult<ShareLinkDto>>> again,
        CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (this.PublicSharingEndDateRefusal() is { } dated)
            return dated;

        try
        {
            return await ChangeAsync(
                link => LinkOffRefusal(link, ShareLinkProblemCodes.ChangeWhileOffDetail)
                    ?? this.SharingRefusal(result(link), link.FullHistory && result(link).Except(link.Scopes).Any()),
                change, again, ct);
        }
        catch (ArgumentException)
        {
            return this.BadRequestProblem("Some of the chosen sharing options aren't available. Reload the page and choose again.");
        }
    }

    /// <summary>
    /// Answers with the link <paramref name="change"/> wrote, or with what <paramref name="refusal"/> says of the link:
    /// as it is now, before any lock is taken, and as the change read it under its locks. <paramref name="refusal"/> is null
    /// for a change that shares nothing more. A caller who held less by
    /// then is judged by <paramref name="again"/>, the action itself (<see cref="CallerUnderLocks"/>).
    /// </summary>
    private async Task<ActionResult<ShareLinkDto>> ChangeAsync(
        Func<ShareLinkDto, ObjectResult?>? refusal,
        Func<Func<ShareLinkDto, bool>?, Task<ShareLinkDto?>> change,
        Func<Task<ActionResult<ShareLinkDto>>> again,
        CancellationToken ct)
    {
        if (refusal?.Invoke(await _shareLinkService.GetAsync(_tenantAccessor.TenantId, ct)) is { } refused)
            return refused;

        ObjectResult? refusedUnderLocks = null;
        try
        {
            var link = await change(refusal is null ? null : read => (refusedUnderLocks = refusal(read)) is null);
            return link is not null ? Ok(link) : refusedUnderLocks!;
        }
        catch (CallerAccessLoweredException lowered)
        {
            return (ActionResult)await this.JudgeAgainAsync(
                lowered, Scope.SharingManage, async () => (await again()).Result!);
        }
    }

    /// <summary>The 409 for a change that needs a link that is on, or null while it is on.</summary>
    private ObjectResult? LinkOffRefusal(ShareLinkDto link, string detail) =>
        link.Enabled
            ? null
            : this.ProblemWithCode(ShareLinkProblemCodes.LinkOff, detail, StatusCodes.Status409Conflict);

    /// <summary>
    /// The 409 for a caller of rotate who takes the link for on while it is off, for off while it is on, or for another
    /// link than the one that is on.
    /// </summary>
    private ObjectResult? IntentRefusal(ShareLinkDto link, bool? replace, DateTime? linkCreatedAt)
    {
        if (!link.Enabled)
            return replace ?? linkCreatedAt is not null
                ? LinkOffRefusal(link, "Public access is off, so there is no link to replace.")
                : null;

        // A link read with its URL is the one this request made (IShareLinkService.RotateAsync).
        if (link.Url is not null)
            return null;

        if (replace == false)
            return this.ProblemWithCode(
                ShareLinkProblemCodes.LinkOn, "Public access is already on, so the link was not replaced.",
                StatusCodes.Status409Conflict);

        // In milliseconds, since a caller may have read the time into a type that holds no more.
        return linkCreatedAt is { } meant && link.LinkCreatedAt?.ToMills() != meant.ToMills()
            ? this.ProblemWithCode(
                ShareLinkProblemCodes.LinkReplaced, "The link was replaced elsewhere, so the link that is on now was not changed.",
                StatusCodes.Status409Conflict)
            : null;
    }

    /// <summary>What the link shows anyone who has it: nothing while it is off.</summary>
    private static IReadOnlyList<string> SharedNow(ShareLinkDto link) => link.Enabled ? link.Scopes : [];
}

/// <summary>
/// The problem codes of the share routes, and of the member routes for the Public member, which the web app words itself.
/// </summary>
public static class ShareLinkProblemCodes
{
    /// <summary>The change is to the link or to what it shares, and the link is off.</summary>
    public const string LinkOff = "share_link_off";

    /// <summary>The caller turns the link on, and it is on.</summary>
    public const string LinkOn = "share_link_on";

    /// <summary>The caller replaces a link, and another link is on.</summary>
    public const string LinkReplaced = "share_link_replaced";

    /// <summary>The detail of <see cref="LinkOff"/> for a change to what the link shares.</summary>
    public const string ChangeWhileOffDetail = "Public access is off. Turn it on before you change what the link shares.";
}

public record SetShareFullHistoryRequest(bool FullHistory);

public record SetShareScopesRequest(List<string> Scopes);

public record SetShareScopeRequest([property: JsonRequired] bool Shared);
