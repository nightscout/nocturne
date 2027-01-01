using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Base;
using OpenApi.Remote.Attributes;
using Nocturne.API.Authorization;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Multitenancy;
using Nocturne.API.Extensions;

namespace Nocturne.API.Controllers.V4.PlatformAdmin;

/// <summary>
/// Access requests from users who want to join the instance. List pending requests, then approve or
/// deny them. Denying a request deletes the account that made it.
/// </summary>
/// <remarks>
/// Access requests are created when an unauthenticated user completes the
/// <c>POST /api/auth/passkey/access-request/complete</c> ceremony. Admins with the
/// <c>platform_admin</c> role can list pending requests, approve them (activating the subject
/// and adding them as a tenant member), or reject them (deleting the subject record).
/// <para>
/// Every address of the server serves these, so an action takes the site from the access request
/// (<see cref="IAccessRequestService"/>) and what the caller may give there from
/// <see cref="SiteApprover"/>, and reads neither from the HTTP request.
/// </para>
/// </remarks>
/// <seealso cref="ISubjectDeletion"/>
/// <seealso cref="IAccessRequestService"/>
[ApiController]
[System.ComponentModel.DisplayName("Access Requests")]
[Tags("PlatformAdmin")]
[Route("api/v4/admin/access-requests")]
[Authorize(Roles = "platform_admin")]
[AllowDuringSetup]
public class AccessRequestController(
    ISubjectRepository subjects,
    ISubjectDeletion subjectDeletion,
    IAccessRequestService accessRequests,
    ITenantRoleService tenantRoles,
    ILogger<AccessRequestController> logger) : ControllerBase
{
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<AccessRequestDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<AccessRequestDto>>> GetPendingRequests(CancellationToken ct)
    {
        return Ok((await accessRequests.ListPendingAsync(ct)).Select(r => new AccessRequestDto
        {
            SubjectId = r.Requester.Id,
            Name = r.Requester.Name,
            Message = r.Requester.AccessRequestMessage,
            CreatedAt = r.Requester.CreatedAt,
            SiteId = r.Site?.Id,
            SiteName = r.Site?.DisplayName,
            SiteSlug = r.Site?.Slug,
        }).ToList());
    }

    /// <summary>
    /// The roles of the site a request is for, and what of them and of the direct permissions the caller may give there.
    /// </summary>
    /// <param name="subjectId">The person who asks for access.</param>
    /// <param name="tenantId">The site, for a request whose own site is not known or is gone.</param>
    /// <param name="ct">Cancels the read.</param>
    [HttpGet("{subjectId:guid}/roles")]
    [RemoteQuery]
    [ProducesResponseType(typeof(AccessRequestGrantOptions), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AccessRequestGrantOptions>> GetGrantOptions(
        Guid subjectId, [FromQuery] Guid? tenantId, CancellationToken ct)
    {
        var (site, refusal) = await accessRequests.ResolveSiteAsync(subjectId, tenantId, ct);
        if (site is not { } siteId)
            return SiteRefusal(refusal);

        var approver = await SiteApprover.OnAsync(HttpContext, siteId, ct);
        var roles = await tenantRoles.GetRolesAsync(siteId, approver.Ceiling.Scopes, ct);
        return Ok(new AccessRequestGrantOptions(
            roles.Select(r => new AccessRequestRole(r.Id, r.Name, r.Slug, r.Description, r.Permissions, r.CanGrant)).ToList(),
            Scope.AtomsAbove(approver.Ceiling.Scopes),
            approver.DataOnly,
            approver.Ceiling.HistoryClamped));
    }

    /// <inheritdoc cref="IAccessRequestService.ApproveAsync"/>
    [HttpPost("{subjectId:guid}/approve")]
    [RemoteCommand(Invalidates = ["GetPendingRequests"])]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Approve(
        Guid subjectId,
        [FromBody] ApproveAccessRequestRequest request,
        CancellationToken ct)
    {
        if (await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return Challenge();

        var (site, refusal) = await accessRequests.ResolveSiteAsync(subjectId, request.TenantId, ct);
        if (site is not { } siteId)
            return SiteRefusal(refusal);

        var approver = await SiteApprover.OnAsync(HttpContext, siteId, ct);

        ApproveAccessRequestResult result;
        try
        {
            result = await accessRequests.ApproveAsync(
                subjectId,
                siteId,
                request.RoleIds,
                request.DirectPermissions,
                request.LimitTo24Hours || approver.Ceiling.HistoryClamped,
                approver.Ceiling.AccessEndsAt,
                approver.Ceiling.Scopes,
                HttpContext.GetSubjectId(),
                approver.Caller,
                ct);
        }
        catch (CallerAccessLoweredException)
        {
            // Judged again on what they hold now, which is data only once they have left the site.
            return await Approve(subjectId, request, ct);
        }

        switch (result.Outcome)
        {
            case ApproveAccessRequestOutcome.Approved:
                return Ok();
            case ApproveAccessRequestOutcome.NothingGranted:
                return this.BadRequestProblem("At least one role or direct permission is required");
            case ApproveAccessRequestOutcome.GrantRefused when result.Refusal is { } grantRefusal:
                var exceedsCaller = grantRefusal.Code == GrantCeilingViolation.ExceedsGranter;
                return Problem(
                    detail: grantRefusal.Description,
                    statusCode: exceedsCaller ? 403 : 400,
                    title: exceedsCaller ? "Forbidden" : "Bad Request");
            case ApproveAccessRequestOutcome.ApproverNoLongerAdmin:
                return Challenge();
            case ApproveAccessRequestOutcome.ExemptFromHistoryClamp:
                return this.BadRequestProblem(MemberScopeResolver.ExemptFromHistoryClampDetail);
            case ApproveAccessRequestOutcome.OwnerAccessEnds:
                return this.BadRequestProblem(AccessEndRequest.OwnerDetail);
            case ApproveAccessRequestOutcome.AlreadyMember:
                return Problem(detail: "The subject is already a member.", statusCode: 409, title: "Conflict");
            default:
                return SiteRefusal(result.Outcome);
        }
    }

    /// <summary>The answer to a request that <see cref="IAccessRequestService.ResolveSiteAsync"/> gives no site for.</summary>
    private ActionResult SiteRefusal(ApproveAccessRequestOutcome? outcome) => outcome switch
    {
        ApproveAccessRequestOutcome.NotFound => NotFound(),
        ApproveAccessRequestOutcome.SiteRequired => this.ProblemWithCode(
            "site_required",
            "It is not known which site this request was made on, or the site is gone. Select a site.",
            StatusCodes.Status400BadRequest),
        ApproveAccessRequestOutcome.SiteNotFound => this.ProblemWithCode(
            "site_not_found", "The selected site does not exist.", StatusCodes.Status400BadRequest),
        ApproveAccessRequestOutcome.SiteMismatch => this.ProblemWithCode(
            "site_mismatch", "This request was made on another site.", StatusCodes.Status409Conflict),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
    };

    /// <summary>
    /// Denies a pending access request by deleting its subject, with what they made
    /// (<see cref="ISubjectDeletion"/>).
    /// </summary>
    [HttpPost("{subjectId:guid}/deny")]
    [RemoteCommand(Invalidates = ["GetPendingRequests"])]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Deny(Guid subjectId, CancellationToken ct)
    {
        var subject = await subjects.GetAsync(subjectId, ct);

        if (subject is not { ApprovalStatus: nameof(ApprovalStatus.Pending) })
            return NotFound();

        var change = (await subjectDeletion.DeletePendingAsync(subjectId, ct)).Change;
        if (change is SubjectChange.NotFound)
            return NotFound();

        var refusal = change switch
        {
            SubjectChange.LastOwnerOf lastOwnerOf =>
                $"The subject is the only owner, or the last owner who can sign in, of: {string.Join(", ", lastOwnerOf.OwnedTenants.Select(t => t.Slug))}.",
            SubjectChange.LastManagerOf lastManagerOf =>
                $"The subject is the only manager, or the last manager who can sign in, of the team: {string.Join(", ", lastManagerOf.ManagedTeams.Select(t => t.Name))}.",
            SubjectChange.LastActivePlatformAdmin => "The subject is the last active platform admin.",
            _ => null,
        };
        if (refusal is not null)
            return Problem(detail: refusal, statusCode: StatusCodes.Status409Conflict, title: "Conflict");

        logger.LogInformation(
            "Access request denied: subject {SubjectId} deleted", subjectId);

        return Ok();
    }
}

public class AccessRequestDto
{
    public Guid SubjectId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Message { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>The site the person asked to join; null when it is not known or no longer exists.</summary>
    public Guid? SiteId { get; set; }

    /// <summary>The name of that site.</summary>
    public string? SiteName { get; set; }

    /// <summary>The address of that site, which tells apart two sites of one name.</summary>
    public string? SiteSlug { get; set; }
}

/// <param name="Roles">Every role of the site.</param>
/// <param name="RefusedPermissions">The permissions the caller may not give directly.</param>
/// <param name="DataOnly">
/// Whether the caller gives access to data only, because they have no access of their own to the site. An owner of the
/// site approves a request for more.
/// </param>
/// <param name="LimitedTo24Hours">Whether what the caller gives reads only the last 24 hours.</param>
public sealed record AccessRequestGrantOptions(
    IReadOnlyList<AccessRequestRole> Roles, IReadOnlyList<string> RefusedPermissions, bool DataOnly, bool LimitedTo24Hours);

/// <param name="Id">The role.</param>
/// <param name="Name">Its name on the site.</param>
/// <param name="Slug">Its slug, which a built-in role keeps when it is renamed.</param>
/// <param name="Description">What the site says it is for.</param>
/// <param name="Permissions">The permission atoms it gives.</param>
/// <param name="CanGrant">Whether the caller may give it.</param>
public sealed record AccessRequestRole(
    Guid Id, string Name, string Slug, string? Description, IReadOnlyList<string> Permissions, bool CanGrant)
{
    /// <inheritdoc cref="TenantRoleDto.AccessLevel"/>
    public RoleAccessLevel? AccessLevel => RoleAccessLevels.Of(Permissions);
}

public class ApproveAccessRequestRequest
{
    public List<Guid> RoleIds { get; set; } = [];
    public List<string>? DirectPermissions { get; set; }

    /// <summary>
    /// Restricts the new member's reads to the last 24 hours of data, as on a share or invite.
    /// </summary>
    public bool LimitTo24Hours { get; set; }

    /// <summary>
    /// The site the person gets access to, for a request whose own site is not known or no longer exists. Any
    /// other site than the one that was asked for is refused.
    /// </summary>
    public Guid? TenantId { get; set; }
}
