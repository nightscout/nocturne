using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.PlatformAdmin;

/// <summary>
/// Direct grant tokens for a tenant's members. Create a grant, list the active grants on the tenant,
/// and revoke a grant.
/// </summary>
/// <remarks>
/// Lets a platform administrator (including instance-key callers, which have no subject of their
/// own) mint, list, and revoke direct grants on behalf of a tenant member — for example an
/// external provisioner issuing a tenant-scoped API token at provision time. The grant is issued
/// to an explicit subject, who must be a member of the tenant. Token generation and storage are
/// shared with the self-service <see cref="DirectGrantController"/> via
/// <see cref="IDirectGrantService"/>.
/// </remarks>
/// <seealso cref="IDirectGrantService"/>
/// <seealso cref="DirectGrantController"/>
[ApiController]
[Tags("PlatformAdmin")]
[Route("api/v4/admin/tenants/{tenantId:guid}/direct-grants")]
[Produces("application/json")]
[Authorize(Roles = "platform_admin")]
[AllowDuringSetup]
public class TenantDirectGrantController : ControllerBase
{
    private readonly ITenantMemberService _tenantMemberService;
    private readonly IDirectGrantService _directGrantService;
    private readonly ISubjectRepository _subjects;

    public TenantDirectGrantController(
        ITenantMemberService tenantMemberService,
        IDirectGrantService directGrantService,
        ISubjectRepository subjects)
    {
        _tenantMemberService = tenantMemberService;
        _directGrantService = directGrantService;
        _subjects = subjects;
    }

    /// <summary>
    /// Create a direct grant for an active member of the tenant. The plaintext token is returned
    /// once and cannot be retrieved again. A member who is not active, or whose account is on
    /// another server, is answered as a non-member is.
    /// </summary>
    /// <param name="tenantId">The tenant the grant is bound to.</param>
    /// <param name="request">The subject to issue the grant to, plus label and scopes.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A <see cref="CreateDirectGrantResponse"/> containing the grant ID and the single-use plaintext token.</returns>
    [HttpPost]
    [RemoteCommand(Invalidates = ["List"])]
    [ProducesResponseType(typeof(CreateDirectGrantResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<CreateDirectGrantResponse>> Create(
        Guid tenantId, [FromBody] AdminCreateDirectGrantRequest request, CancellationToken ct)
    {
        if (await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return Challenge();

        if (!await _tenantMemberService.IsMemberAsync(request.SubjectId, tenantId, ct)
            || await _subjects.GetSignInStateAsync(request.SubjectId, ct) is not { IsActive: true } state
            || !AccountOfThisServer.Is(state.Kind))
        {
            return Problem(
                detail: "Subject is not a member of this tenant", statusCode: 400, title: "Bad Request");
        }

        var result = await _directGrantService.CreateAsync(
            tenantId, request.SubjectId, request.Label, request.Scopes, request.ExpiresAt,
            request.LimitTo24Hours,
            HttpContext.GetClientAddress(),
            Request.Headers.UserAgent.ToString(),
            createdBySubjectId: null,
            actor: Actor,
            ct: ct);

        if (result.Error != null)
        {
            return Problem(detail: result.Error, statusCode: 400, title: "Bad Request");
        }

        return Ok(result.Response);
    }

    /// <summary>
    /// List all active direct grants on the tenant, across all its members.
    /// Never returns the token itself.
    /// </summary>
    /// <param name="tenantId">The tenant whose grants to list.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The tenant's non-revoked direct grants, newest first.</returns>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<DirectGrantDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<DirectGrantDto>>> List(Guid tenantId, CancellationToken ct)
    {
        var grants = await _directGrantService.ListAsync(tenantId, subjectId: null, ct);
        return Ok(grants);
    }

    /// <summary>
    /// Revoke a direct grant on the tenant. This operation is idempotent.
    /// </summary>
    /// <param name="tenantId">The tenant the grant belongs to.</param>
    /// <param name="grantId">The GUID of the grant to revoke.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><c>204 No Content</c> on success (including when already revoked); <c>404 Not Found</c> if the grant does not exist on the tenant.</returns>
    [HttpDelete("{grantId:guid}")]
    [RemoteCommand(Invalidates = ["List"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Revoke(Guid tenantId, Guid grantId, CancellationToken ct)
    {
        var found = await _directGrantService.RevokeAsync(
            tenantId, grantId, subjectId: null,
            HttpContext.GetClientAddress(),
            Request.Headers.UserAgent.ToString(),
            actor: Actor,
            ct: ct);

        if (!found)
        {
            return Problem(detail: "Direct grant not found", statusCode: 404, title: "Not Found");
        }

        return NoContent();
    }

    /// <summary>The platform-admin caller, for the audit trail.</summary>
    private AuthAuditActor Actor => AuthAuditActor.From(HttpContext.GetAuthContext());
}

/// <summary>
/// Request to create a direct grant for an explicit subject on a tenant.
/// </summary>
public class AdminCreateDirectGrantRequest : CreateDirectGrantRequest
{
    /// <summary>The tenant member the grant is issued to.</summary>
    public Guid SubjectId { get; set; }
}
