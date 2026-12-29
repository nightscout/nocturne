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
    ITenantAccessor tenantAccessor,
    ITenantRepository tenants,
    ILogger<AccessRequestController> logger) : ControllerBase
{
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<AccessRequestDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<AccessRequestDto>>> GetPendingRequests(CancellationToken ct)
    {
        var pending = await subjects.ListPendingAccessRequestsAsync(ct);

        var here = tenantAccessor.Context?.TenantId;
        var requests = new List<(SubjectRecord Subject, bool CanApproveHere, Guid? Site)>();
        foreach (var subject in pending)
        {
            var madeHere = here is { } tenant && await accessRequests.IsMadeOnAsync(subject, tenant, ct);
            requests.Add((subject, madeHere || here is null, madeHere ? here : subject.AccessRequestTenantId));
        }

        var siteIds = requests.Select(r => r.Site).OfType<Guid>().Distinct().ToList();
        var names = (await tenants.GetManyAsync(siteIds, ct)).ToDictionary(t => t.Id, t => t.DisplayName);

        return Ok(requests.Select(r => new AccessRequestDto
        {
            SubjectId = r.Subject.Id,
            Name = r.Subject.Name,
            Message = r.Subject.AccessRequestMessage,
            CreatedAt = r.Subject.CreatedAt,
            SiteName = r.Site is { } site ? names.GetValueOrDefault(site) : null,
            CanApproveHere = r.CanApproveHere,
        }).ToList());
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
        // The route is also served at the server's own address, where no tenant is resolved.
        if (await HttpContext.IsCallerInactiveAsync(ct) || await HttpContext.IsSessionCallerInactiveAsync(ct))
            return Challenge();

        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return this.CallerAccessFromTeamProblem();

        ApproveAccessRequestResult result;
        try
        {
            result = await accessRequests.ApproveAsync(
                subjectId,
                tenantAccessor.Context?.TenantId,
                request.RoleIds,
                request.DirectPermissions,
                HttpContext.InheritGivenHistoryClamp(request.LimitTo24Hours),
                HttpContext.InheritAccessEnd(null),
                ceiling.Scopes,
                HttpContext.GetSubjectId(),
                HttpContext.MemberCaller(),
                ct);
        }
        catch (CallerAccessLoweredException lowered)
        {
            return (ActionResult)await this.JudgeAgainAsync(
                lowered, requiredScope: null, async () => await Approve(subjectId, request, ct));
        }

        switch (result.Outcome)
        {
            case ApproveAccessRequestOutcome.Approved:
                return Ok();
            case ApproveAccessRequestOutcome.NothingGranted:
                return this.BadRequestProblem("At least one role or direct permission is required");
            case ApproveAccessRequestOutcome.GrantRefused when result.Refusal is { } refusal:
                var exceedsCaller = refusal.Code == GrantCeilingViolation.ExceedsGranter;
                return Problem(
                    detail: refusal.Description,
                    statusCode: exceedsCaller ? 403 : 400,
                    title: exceedsCaller ? "Forbidden" : "Bad Request");
            case ApproveAccessRequestOutcome.ExemptFromHistoryClamp:
                return this.BadRequestProblem(MemberScopeResolver.ExemptFromHistoryClampDetail);
            case ApproveAccessRequestOutcome.OwnerAccessEnds:
                return this.BadRequestProblem(AccessEndRequest.OwnerDetail);
            case ApproveAccessRequestOutcome.AlreadyMember:
                return Problem(detail: "The subject is already a member.", statusCode: 409, title: "Conflict");
            case ApproveAccessRequestOutcome.MadeElsewhere:
                return Problem(
                    detail: "This request was made on another site. Approve it there.", statusCode: 409, title: "Conflict");
            case ApproveAccessRequestOutcome.SiteUnknown:
                return Problem(
                    detail: "It is not known which site this request was made on. The person must request access again.",
                    statusCode: 409, title: "Conflict");
            case ApproveAccessRequestOutcome.NotFound:
                return NotFound();
            default:
                throw new ArgumentOutOfRangeException(nameof(result));
        }
    }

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
    public string? SiteName { get; set; }

    /// <summary>Whether the request can be approved on this host: it was made on its site, or the host has none.</summary>
    public bool CanApproveHere { get; set; }
}

public class ApproveAccessRequestRequest
{
    public List<Guid> RoleIds { get; set; } = [];
    public List<string>? DirectPermissions { get; set; }

    /// <summary>
    /// Restricts the new member's reads to the last 24 hours of data, as on a share or invite.
    /// </summary>
    public bool LimitTo24Hours { get; set; }
}
