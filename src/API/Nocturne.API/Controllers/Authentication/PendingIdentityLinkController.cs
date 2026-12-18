using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Configuration;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.Authentication;

/// <summary>
/// The provider identity offered to an existing account by the cookie this browser holds
/// (<see cref="PendingIdentityLinkService"/>): what to tell a person who is not signed in yet, and the
/// question the account's owner answers once they are.
/// </summary>
[ApiController]
[Route("api/auth/oidc/pending-link")]
[Tags("Authentication")]
[ErrorEnvelope]
[Produces("application/json")]
public class PendingIdentityLinkController : ControllerBase
{
    private readonly PendingIdentityLinkService _pendingLinks;
    private readonly OidcOptions _options;

    public PendingIdentityLinkController(PendingIdentityLinkService pendingLinks, IOptions<OidcOptions> options)
    {
        _pendingLinks = pendingLinks;
        _options = options.Value;
    }

    /// <summary>
    /// The identity this browser was offered, or none. A caller with no account signed in reads the provider's name only. The offered account, signed in, reads the question too. Another account reads none.
    /// </summary>
    [HttpGet]
    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(PendingIdentityLinkResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<PendingIdentityLinkResponse>> Get(CancellationToken ct)
    {
        if (OfferToken() is not { } token)
            return Ok(new PendingIdentityLinkResponse());

        if (await _pendingLinks.FindOpenAsync(token, HttpContext.GetTenantContext()?.TenantId, ct) is not { } open)
        {
            Response.ClearPendingIdentityLinkCookie(_options);
            return Ok(new PendingIdentityLinkResponse());
        }

        var caller = OwnAccountCaller.SubjectId(HttpContext);
        if (caller is not null && caller != open.SubjectId)
            return Ok(new PendingIdentityLinkResponse());

        return Ok(new PendingIdentityLinkResponse
        {
            Offer = new PendingIdentityLinkDto
            {
                ProviderName = open.ProviderName,
                Question = caller is null || RequireInteractiveSessionAttribute.Refuses(HttpContext)
                    ? null
                    : new PendingIdentityLinkQuestion
                    {
                        OfferId = open.Id,
                        LoginName = open.AccountName?.LoginName,
                        DisplayName = open.AccountName?.DisplayName,
                        Email = open.Email,
                    },
            },
        });
    }

    /// <summary>
    /// Adds the offered identity to the signed-in account as a way to sign in. 404 when the offer has ended or is another account's, 409 when another account holds the identity.
    /// </summary>
    [HttpPost("add")]
    [Authorize]
    [RequireSameOrigin]
    [RequireInteractiveSession]
    [DenyDemoSubject]
    [RemoteCommand(Invalidates = ["Oidc_GetLinkedIdentities", "Passkey_ListCredentials"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Add([FromBody] PendingIdentityLinkAnswer answer)
    {
        if (OwnAccountCaller.SubjectId(HttpContext) is not { } subjectId
            || await HttpContext.IsCallerSubjectInactiveAsync(HttpContext.RequestAborted))
            return AuthenticationRequired();
        if (OfferToken() is not { } token)
            return NotOpen();

        var added = await _pendingLinks.AddAsync(
            token, answer.OfferId, subjectId, HttpContext.GetTenantContext(),
            HttpContext.GetClientAddress(), Request.Headers.UserAgent);
        if (added is IdentityOfferAnswer.NotOpen)
            return NotOpen();

        Response.ClearPendingIdentityLinkCookie(_options);
        return added is IdentityOfferAnswer.HeldByAnother
            ? Problem(
                detail: "Another account uses this provider account to sign in.",
                statusCode: StatusCodes.Status409Conflict, title: "Conflict")
            : NoContent();
    }

    /// <summary>Ends the offer and adds nothing. 404 when the offer has ended or is another account's.</summary>
    [HttpPost("decline")]
    [Authorize]
    [RequireSameOrigin]
    [RequireInteractiveSession]
    [DenyDemoSubject]
    [RemoteCommand]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Decline([FromBody] PendingIdentityLinkAnswer answer)
    {
        if (OwnAccountCaller.SubjectId(HttpContext) is not { } subjectId)
            return AuthenticationRequired();
        if (OfferToken() is not { } token
            || !await _pendingLinks.DeclineAsync(token, answer.OfferId, subjectId, HttpContext.GetTenantContext()?.TenantId))
            return NotOpen();

        Response.ClearPendingIdentityLinkCookie(_options);
        return NoContent();
    }

    private string? OfferToken() =>
        Request.Cookies[SessionCookieExtensions.PendingIdentityLinkCookieName(_options)] is { Length: > 0 } token
            ? token
            : null;

    private ObjectResult AuthenticationRequired() => Problem(
        detail: "Authentication required", statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized");

    private ObjectResult NotOpen() => Problem(
        detail: "There is no sign-in method to add.", statusCode: StatusCodes.Status404NotFound, title: "Not Found");
}

/// <summary>The identity the browser was offered.</summary>
public class PendingIdentityLinkResponse
{
    /// <summary>Null when there is none, or it is another account's than the caller's.</summary>
    public PendingIdentityLinkDto? Offer { get; set; }
}

/// <summary>An offered identity, as much of it as the caller may read.</summary>
public class PendingIdentityLinkDto
{
    public string ProviderName { get; set; } = string.Empty;

    /// <summary>What the offered account's owner is asked; null until they have signed in.</summary>
    public PendingIdentityLinkQuestion? Question { get; set; }
}

/// <summary>Which account at the provider is to be added.</summary>
public class PendingIdentityLinkQuestion
{
    /// <summary>The offer an answer names.</summary>
    public Guid OfferId { get; set; }

    /// <summary>
    /// The user name the account signs in to the provider by; null when the provider gives none. The
    /// address alone does not tell the account apart: it is the caller's own, whoever holds it.
    /// </summary>
    public string? LoginName { get; set; }

    /// <summary>
    /// The name the account's holder chose to be shown by, when there is no <see cref="LoginName"/>. It
    /// does not tell the account apart.
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>The address the provider asserted.</summary>
    public string Email { get; set; } = string.Empty;
}

/// <summary>The offer a person answers.</summary>
public class PendingIdentityLinkAnswer
{
    /// <summary><see cref="PendingIdentityLinkQuestion.OfferId"/> of the question they were shown.</summary>
    public Guid OfferId { get; set; }
}
