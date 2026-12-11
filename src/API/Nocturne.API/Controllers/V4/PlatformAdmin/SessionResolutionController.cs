using Microsoft.AspNetCore.Authorization;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.PlatformAdmin;

/// <summary>
/// Tells an operator whose account a browser's session belongs to. An operator serving pages on
/// the base domain receives the session cookie Nocturne sets there, and resolves it here to the
/// account signed in, so that being signed in to a site can count as being signed in with the
/// operator. Only the instance key may call it.
/// </summary>
[ApiController]
[System.ComponentModel.DisplayName("Sessions")]
[Tags("PlatformAdmin")]
[Route("api/v4/admin/sessions")]
[Produces("application/json")]
[Authorize(Roles = "platform_admin")]
[ErrorEnvelope]
public class SessionResolutionController(
    IRefreshTokenService refreshTokens,
    ISubjectRepository subjects) : ControllerBase
{
    /// <summary>
    /// Resolves the refresh token from Nocturne's session cookie to the account it signs in. 404 for
    /// any token that is not a live session of a person's own sign-in: unknown, expired, revoked or
    /// replaced, one redeemed from an operator-issued login code, or one whose account is inactive,
    /// a demo visitor or a system account. Guest and recovery sessions are held in other cookies and
    /// are never a refresh token, so they are unknown here too.
    /// </summary>
    /// <remarks>
    /// Reading the token does not use it: it is not rotated, its last use is not stamped, and the
    /// browser's session is unaffected. The answer names no tenant; which sites the account belongs
    /// to is the operator's to look up.
    /// </remarks>
    [HttpPost("resolve")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(ResolvedSessionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Resolve([FromBody] ResolveSessionRequest request, CancellationToken ct)
    {
        // A platform admin's own session passes the role check; only the operator's key may read
        // other people's sessions.
        if (HttpContext.GetAuthContext() is not { IsPlatformAdmin: true, AuthType: AuthType.InstanceKey })
            return Forbid();

        if (string.IsNullOrWhiteSpace(request.SessionToken)
            || await refreshTokens.ValidateRefreshTokenAsync(request.SessionToken.Trim()) is not { HandedOff: false } session
            || await subjects.GetAsync(session.SubjectId, ct) is not { HoldsStanding: true } subject)
            return NoSession();

        return Ok(new ResolvedSessionDto(subject.Id));
    }

    private ObjectResult NoSession() => Problem(
        detail: "The token is not a live sign-in session.",
        statusCode: StatusCodes.Status404NotFound,
        title: "Not Found",
        extensions: new Dictionary<string, object?> { ["error"] = "NoSession" });
}

/// <param name="SessionToken">The value of the <c>.Nocturne.RefreshToken</c> session cookie, as the browser sent it.</param>
public record ResolveSessionRequest([property: StringLength(512)] string? SessionToken);

/// <param name="SubjectId">The account the session signs in.</param>
public record ResolvedSessionDto(Guid SubjectId);
