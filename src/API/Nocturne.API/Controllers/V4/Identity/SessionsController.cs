using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Identity;

/// <summary>
/// The web login sessions of the signed-in account. Each session is one login on one device. A
/// caller can list sessions, revoke a session and revoke all other sessions. A revoked session
/// cannot be renewed, and it ends when its current access token expires. Revoking all other
/// sessions also ends the trust of every other trusted device.
/// </summary>
/// <remarks>
/// A session is a refresh-token rotation chain sharing a single OIDC session ID. A session opened from a sign-in link
/// (<see cref="AuthContext.IsHandedOff"/>) ends itself only: ending the person's other sessions asks for a sign-in.
/// </remarks>
/// <seealso cref="IRefreshTokenService"/>
[ApiController]
[Tags("Identity")]
[Route("api/v4/account/sessions")]
[Authorize]
[RequireSession]
[Produces("application/json")]
public class SessionsController : ControllerBase
{
    private readonly IRefreshTokenService _refreshTokenService;
    private readonly IAuthAuditService _auditService;
    private readonly OidcOptions _options;
    private readonly ILogger<SessionsController> _logger;

    /// <summary>
    /// Creates a new instance of SessionsController.
    /// </summary>
    public SessionsController(
        IRefreshTokenService refreshTokenService,
        IAuthAuditService auditService,
        IOptions<OidcOptions> options,
        ILogger<SessionsController> logger)
    {
        _refreshTokenService = refreshTokenService;
        _auditService = auditService;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// List the authenticated user's active login sessions, most recently active first.
    /// </summary>
    /// <inheritdoc cref="IRefreshTokenService.GetActiveSessionsForSubjectAsync"/>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<SessionDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<SessionDto>>> List(CancellationToken ct)
    {
        var subjectId = HttpContext.GetSubjectId();
        if (subjectId is null)
        {
            return Unauthorized();
        }

        var currentSessionId = await GetCurrentSessionIdAsync();
        var sessions = await _refreshTokenService.GetActiveSessionsForSubjectAsync(subjectId.Value);

        var result = sessions
            .Select(s => new SessionDto
            {
                SessionId = s.OidcSessionId!,
                DeviceDescription = s.DeviceDescription,
                IpAddress = s.IpAddress,
                LastActiveAt = s.LastUsedAt ?? s.IssuedAt,
                ExpiresAt = s.ExpiresAt,
                IsCurrent = s.OidcSessionId == currentSessionId,
            })
            .ToList();

        return Ok(result);
    }

    /// <summary>
    /// Revoke a login session, logging that device out. Revoking the current
    /// session is allowed and acts as a logout.
    /// The demo's shared visitor cannot call it (403).
    /// </summary>
    /// <remarks>
    /// The demo's subject is shared, so these sessions belong to other visitors and revoking one
    /// logs a stranger out. A visitor ending their own session uses
    /// <c>POST /api/auth/oidc/logout</c>, which stays open.
    /// </remarks>
    /// <inheritdoc cref="IRefreshTokenService.RevokeSessionForSubjectAsync"/>
    [HttpDelete("{sessionId}")]
    [DenyDemoSubject]
    [RemoteCommand(Invalidates = ["List"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Revoke(string sessionId, CancellationToken ct)
    {
        var subjectId = HttpContext.GetSubjectId();
        if (subjectId is null)
        {
            return Unauthorized();
        }

        if (IsHandedOff && sessionId != HttpContext.GetAuthContext()?.SessionId)
        {
            return RequireInteractiveSessionAttribute.SignInRequired(HttpContext);
        }

        // The revoke is subject-scoped, so a session ID belonging to another subject
        // matches nothing and reports 404 rather than leaking existence.
        var revoked = await _refreshTokenService.RevokeSessionForSubjectAsync(
            subjectId.Value, sessionId, "Revoked by user");

        if (revoked == 0)
        {
            return NotFound();
        }

        _logger.LogInformation(
            "Session revoked: session_id={SessionId} subject_id={SubjectId} tokens={Count}",
            LogText.Sanitize(sessionId), subjectId, revoked);

        return NoContent();
    }

    /// <summary>
    /// Revoke every session except the current one (log out everywhere else). Every trusted device except the current one stops being trusted.
    /// The demo's shared visitor cannot call it (403).
    /// </summary>
    /// <remarks>
    /// On the shared demo subject, "everything else" is every other visitor currently using it.
    /// </remarks>
    /// <inheritdoc cref="IRefreshTokenService.EndOthersForSubjectAsync"/>
    [HttpPost("revoke-others")]
    [DenyDemoSubject]
    [RemoteCommand(Invalidates = ["List", "TrustedDevices_List"])]
    [ProducesResponseType(typeof(RevokeOthersResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<RevokeOthersResultDto>> RevokeOthers()
    {
        var subjectId = HttpContext.GetSubjectId();
        if (subjectId is null)
        {
            return Unauthorized();
        }

        if (IsHandedOff)
        {
            return RequireInteractiveSessionAttribute.SignInRequired(HttpContext);
        }

        // Without a resolvable current session (e.g. bearer-token caller with no session
        // cookie), "everything else" would include every session — refuse instead.
        var currentSessionId = await GetCurrentSessionIdAsync();
        if (currentSessionId is null)
        {
            return this.BadRequestProblem("Current session could not be determined.");
        }

        // Someone signing every other device out has usually lost one. A trust left on it would
        // let its next sign-in skip the authenticator code.
        var ended = await _refreshTokenService.EndOthersForSubjectAsync(
            subjectId.Value, currentSessionId, Request.Cookies[SessionCookieExtensions.TrustedDeviceCookieName],
            "Revoked by user (logout everywhere else)");

        _logger.LogInformation(
            "Other sessions revoked: subject_id={SubjectId} tokens={Count}",
            subjectId, ended.Tokens);

        if (ended.TrustedDevices > 0)
        {
            await _auditService.LogAsync(AuthAuditEventType.DeviceTrustRevoked, subjectId, success: true,
                ipAddress: HttpContext.GetClientAddress(),
                userAgent: Request.Headers.UserAgent.ToString(),
                detailsJson: JsonSerializer.Serialize(new { others = true, count = ended.TrustedDevices, reason = "sessions_revoked" }));
        }

        return Ok(new RevokeOthersResultDto { RevokedTokenCount = ended.Tokens });
    }

    private bool IsHandedOff => HttpContext.GetAuthContext() is { IsHandedOff: true };

    /// <summary>
    /// Resolves the session key of the request's refresh-token cookie, or null when
    /// the request carries no known refresh token.
    /// </summary>
    private async Task<string?> GetCurrentSessionIdAsync()
    {
        var refreshToken = Request.Cookies[_options.Cookie.RefreshTokenName];
        if (string.IsNullOrEmpty(refreshToken))
        {
            return null;
        }

        return (await _refreshTokenService.FindOwnerAsync(refreshToken))?.SessionId;
    }
}

/// <summary>
/// Login session DTO returned by GET /api/v4/account/sessions.
/// </summary>
public class SessionDto
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = "";

    [JsonPropertyName("deviceDescription")]
    public string? DeviceDescription { get; set; }

    [JsonPropertyName("ipAddress")]
    public string? IpAddress { get; set; }

    [JsonPropertyName("lastActiveAt")]
    public DateTime LastActiveAt { get; set; }

    [JsonPropertyName("expiresAt")]
    public DateTime ExpiresAt { get; set; }

    [JsonPropertyName("isCurrent")]
    public bool IsCurrent { get; set; }
}

/// <summary>
/// Result of POST /api/v4/account/sessions/revoke-others.
/// </summary>
public class RevokeOthersResultDto
{
    [JsonPropertyName("revokedTokenCount")]
    public int RevokedTokenCount { get; set; }
}
