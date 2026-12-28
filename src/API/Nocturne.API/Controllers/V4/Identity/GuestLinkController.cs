using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Microsoft.AspNetCore.RateLimiting;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using OpenApi.Remote.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Multitenancy;
using Nocturne.API.RateLimiting;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Identity;

/// <summary>
/// Temporary guest links that give a person read-only access to the tenant's data. A caller can
/// create, list, revoke and dismiss links, and read the scope options a link can grant. A guest
/// activates a link with its code, and can check whether a code is waiting to be activated.
/// </summary>
[ApiController]
[System.ComponentModel.DisplayName("Guest Links")]
[Tags("Identity")]
[Route("api/v4/guest-links")]
[Produces("application/json")]
public class GuestLinkController : ControllerBase
{
    private readonly IGuestLinkService _guestLinkService;
    private readonly GuestSessionHandler _guestSessionHandler;

    /// <summary>
    /// Initializes a new instance of <see cref="GuestLinkController"/>.
    /// </summary>
    public GuestLinkController(
        IGuestLinkService guestLinkService,
        GuestSessionHandler guestSessionHandler)
    {
        _guestLinkService = guestLinkService;
        _guestSessionHandler = guestSessionHandler;
    }

    /// <summary>
    /// Create a new guest link for temporary read-only data sharing.
    /// </summary>
    [HttpPost]
    [RequireInteractiveSession]
    [Authorize]
    [DenyDemoSubject]
    [RequireScope(Scope.SharingGuest)]
    [RemoteCommand(Invalidates = ["GetGuestLinks"])]
    [ProducesResponseType(typeof(GuestLinkCreationResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateGuestLink(
        [FromBody] CreateGuestLinkRequest request,
        CancellationToken ct)
    {
        var auth = HttpContext.GetAuthContext();
        if (auth is not { IsAuthenticated: true, SubjectId: not null })
            return Unauthorized();

        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return this.CallerAccessFromTeamProblem();

        var effectiveSubjectId = auth.EffectiveSubjectId!.Value;
        var baseUrl = HttpContext.PublicSiteOrigin();

        try
        {
            var result = await _guestLinkService.CreateGuestLinkAsync(
                effectiveSubjectId,
                new CredentialMaker(auth.SubjectId.Value, ceiling.AccessEndsAt, HttpContext.IsCallerMember()),
                request.Label,
                baseUrl,
                ceiling.Scopes,
                HttpContext.MemberCaller(),
                request.Scopes,
                limitTo24Hours: ceiling.HistoryClamped,
                ct: ct);

            return Ok(result);
        }
        catch (CallerAccessLoweredException lowered)
        {
            return await this.JudgeAgainAsync(lowered, Scope.SharingGuest, () => CreateGuestLink(request, ct));
        }
        catch (MemberAccessChangedException)
        {
            return this.CallerAccessChangedProblem();
        }
        catch (GrantCeilingViolationException ex)
        {
            return Problem(
                detail: ex.Violation.Description,
                statusCode: StatusCodes.Status403Forbidden,
                title: ex.Violation.Code);
        }
    }

    /// <summary>
    /// The categories the caller may share on a new guest link, and the ones ticked by default.
    /// </summary>
    [HttpGet("scope-options")]
    [Authorize]
    [DenyDemoSubject]
    [RequireScope(Scope.SharingGuest)]
    [RemoteQuery]
    [ProducesResponseType(typeof(GuestLinkScopeOptions), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public ActionResult<GuestLinkScopeOptions> GetGuestLinkScopeOptions()
    {
        return Ok(GuestLinkService.ScopeOptions((HttpContext.CallerGrantCeiling() ?? GrantCeiling.Nothing).Scopes));
    }

    /// <summary>
    /// List guest links for the current user's effective subject.
    /// </summary>
    [HttpGet]
    [Authorize]
    [DenyDemoSubject]
    [RemoteQuery]
    [ProducesResponseType(typeof(IReadOnlyList<GuestLinkInfo>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetGuestLinks(
        [FromQuery] bool includeDismissed = false,
        CancellationToken ct = default)
    {
        // SubjectId excludes a guest session, whose EffectiveSubjectId resolves to the data owner
        // and would otherwise list the owner's links — labels, scopes and each guest's ActivatedIp.
        var auth = HttpContext.GetAuthContext();
        if (auth is not { IsAuthenticated: true, SubjectId: not null })
            return Unauthorized();

        var effectiveSubjectId = auth.EffectiveSubjectId;
        if (effectiveSubjectId is null)
            return Unauthorized();

        var links = await _guestLinkService.GetGuestLinksAsync(effectiveSubjectId.Value, includeDismissed, ct);
        return Ok(links);
    }

    /// <summary>
    /// Revoke an active guest link.
    /// </summary>
    [HttpDelete("{grantId:guid}")]
    [Authorize]
    [DenyDemoSubject]
    [RemoteCommand(Invalidates = ["GetGuestLinks"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RevokeGuestLink(Guid grantId, CancellationToken ct)
    {
        var auth = HttpContext.GetAuthContext();
        if (auth is not { IsAuthenticated: true, SubjectId: not null })
            return Unauthorized();

        var result = await _guestLinkService.RevokeAsync(grantId, auth.SubjectId.Value, ct);
        if (!result)
            return NotFound();

        return NoContent();
    }

    /// <summary>
    /// Dismiss a terminal (revoked or expired) guest link from the UI.
    /// </summary>
    [HttpPatch("{grantId:guid}/dismiss")]
    [Authorize]
    [DenyDemoSubject]
    [RemoteCommand(Invalidates = ["GetGuestLinks"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DismissGuestLink(Guid grantId, CancellationToken ct)
    {
        var auth = HttpContext.GetAuthContext();
        if (auth is not { IsAuthenticated: true, SubjectId: not null })
            return Unauthorized();

        var result = await _guestLinkService.DismissAsync(grantId, auth.SubjectId.Value, ct);
        if (!result)
            return NotFound();

        return NoContent();
    }

    /// <summary>
    /// Activate a guest link by code and receive a session cookie.
    /// </summary>
    [HttpPost("activate")]
    [AllowAnonymous]
    [EnableRateLimiting("guest-activate")]
    [LimitGuestActivationsPerTenant]
    [ProducesResponseType(typeof(ActivateGuestLinkResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ActivateGuestLink(
        [FromBody] ActivateGuestLinkRequest request,
        CancellationToken ct)
    {
        var ip = HttpContext.GetClientAddress();
        var userAgent = Request.Headers.UserAgent.FirstOrDefault();

        var result = await _guestLinkService.ActivateAsync(request.Code, ip, userAgent, ct);

        if (!result.Success || result.Session is null)
            return this.BadRequestProblem(result.Error ?? "That code could not be redeemed.");

        _guestSessionHandler.SetGuestSessionCookie(
            HttpContext,
            result.Session.GrantId,
            result.Session.ExpiresAt);

        return Ok(new ActivateGuestLinkResponse(result.Session.ExpiresAt));
    }

    /// <summary>
    /// Whether this tenant has a guest code waiting to be redeemed, so the sign-in page can open
    /// on code entry. Answers only yes or no: nothing about the code, its label or its owner.
    /// </summary>
    [HttpGet("pending")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(GuestCodePendingResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetGuestCodePending(CancellationToken ct)
    {
        var pending = await _guestLinkService.HasRedeemableCodeAsync(ct);
        return Ok(new GuestCodePendingResponse(pending));
    }
}

/// <summary>
/// Request body for creating a guest link.
/// </summary>
public record CreateGuestLinkRequest(string Label, List<string>? Scopes = null);

/// <summary>
/// Request body for activating a guest link.
/// </summary>
public record ActivateGuestLinkRequest(string Code);

/// <summary>
/// Response from a successful guest link activation. A refusal answers with
/// <see cref="ProblemDetails"/>, so the caller reads the status rather than
/// sniffing this shape for an error field.
/// </summary>
public record ActivateGuestLinkResponse(DateTime? ExpiresAt);

/// <summary>
/// Whether the tenant has an unredeemed guest code.
/// </summary>
public record GuestCodePendingResponse(bool Pending);
