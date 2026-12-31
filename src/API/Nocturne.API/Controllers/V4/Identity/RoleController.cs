using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using OpenApi.Remote.Attributes;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Controllers.V4.Identity;

/// <summary>
/// The roles that group permissions for the tenant's members. A caller can list roles, create a
/// role, update a role and delete a role.
/// </summary>
/// <remarks>
/// Roles determine what permissions a tenant member holds. Role data is maintained by
/// <see cref="ITenantRoleService"/> and scoped to the resolved tenant via <see cref="ITenantAccessor"/>.
/// </remarks>
/// <seealso cref="ITenantRoleService"/>
[ApiController]
[System.ComponentModel.DisplayName("Roles")]
[Tags("Identity")]
[Route("api/v4/roles")]
[Produces("application/json")]
[Authorize]
public class RoleController : ControllerBase
{
    private readonly ITenantRoleService _roleService;
    private readonly ITenantAccessor _tenantAccessor;

    public RoleController(ITenantRoleService roleService, ITenantAccessor tenantAccessor)
    {
        _roleService = roleService;
        _tenantAccessor = tenantAccessor;
    }

    /// <summary>
    /// List roles for the current tenant.
    /// A <c>roles.manage</c> caller gets every role; a <c>members.invite</c> or <c>members.manage</c> caller gets only the roles it can grant. <c>CanGrant</c> on each role says whether the caller may confer it.
    /// </summary>
    /// <inheritdoc cref="ITenantRoleService.GetRolesAsync"/>
    /// <remarks>
    /// A <c>roles.manage</c> caller gets every role; a <c>members.invite</c> or <c>members.manage</c> caller gets only the roles it can grant.
    /// <c>CanGrant</c> on each role says whether the caller may confer it.
    /// </remarks>
    [HttpGet]
    [RequireScope(Scope.RolesManage, Scope.MembersInvite, Scope.MembersManage)]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<TenantRoleDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetRoles(
        [FromServices] ITenantMembershipRepository members, [FromServices] TimeProvider time, CancellationToken ct)
    {
        var tenantId = _tenantAccessor.TenantId;
        var direct = HttpContext.CallerGrantCeiling();
        var ceiling = direct ?? GrantCeiling.Nothing;
        var roles = HttpContext.HasScope(Scope.RolesManage)
            ? await _roleService.GetRolesAsync(tenantId, ceiling.Scopes, ct)
            : await _roleService.GetAssignableRolesAsync(tenantId, ceiling.Scopes, ct);

        var holders = await _roleService.GetRoleHoldersAsync(
            tenantId, ceiling.AccessEndsAt, callerLimited: direct is { HistoryClamped: true }, ct);
        var callerIsMember = HttpContext.IsCallerMember();
        var callerIsOwner = callerIsMember
            && HttpContext.GetSubjectId() is { } subjectId
            && await members.FindMemberAsync(tenantId, subjectId, ct) is { IsOwner: true } member
            && !MembershipLiveness.HasEnded(member.AccessEndsAt, time.GetUtcNow().UtcDateTime);
        return Ok(roles
            .Select(r => r with
            {
                OutlastsCaller = holders.HeldPast.Contains(r.Id),
                InviteOutlastsCaller = holders.InvitedPast.Contains(r.Id),
                HeldWithFullHistory = holders.HeldWithFullHistory.Contains(r.Id),
                InvitedWithFullHistory = holders.InvitedWithFullHistory.Contains(r.Id),
                HeldByTeam = holders.HeldByTeam.Contains(r.Id),
                OnlyOwnersMayChangePermissions = holders.HeldByTeam.Contains(r.Id) && callerIsMember && !callerIsOwner,
                OnlyOwnersMayAddPermissions = holders.HeldByTeam.Contains(r.Id) && !callerIsMember,
                TeamRefusedPermissions = holders.HeldByTeam.Contains(r.Id)
                    ? Scope.AdministrativePermissions
                        .Union(callerIsMember ? [] : Scope.AtomsAbove(r.Permissions))
                        .Order(StringComparer.Ordinal)
                        .ToList()
                    : [],
                CanGiveToTeam = TeamAccessRules.MayGiveToTeam(r),
            })
            .ToList());
    }

    /// <summary>
    /// Create a custom role.
    /// </summary>
    /// <inheritdoc cref="ITenantRoleService.CreateRoleAsync"/>
    [HttpPost]
    [RequireScope(Scope.RolesManage)]
    [RemoteCommand(Invalidates = ["GetRoles"])]
    [ProducesResponseType(typeof(TenantRoleDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateRole([FromBody] CreateRoleRequest request, CancellationToken ct)
    {
        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return this.CallerAccessFromTeamProblem();

        var grantedScopes = ceiling.Scopes;
        var violation = Scope.ValidateGrant(request.Permissions, grantedScopes);
        if (violation != null)
            return GrantProblem(violation);

        var result = await _roleService.CreateRoleAsync(
            _tenantAccessor.TenantId, request.Name, request.Description, request.Permissions, grantedScopes, ct);
        return result.Ok ? StatusCode(StatusCodes.Status201Created, result.Role) : SaveProblem(result.Refusal);
    }

    /// <summary>
    /// Update a role. With <c>seen</c>, only what differs from it is changed: a name or a description that is the same
    /// stays as it is stored, and so does each permission neither added nor removed. A permission the caller cannot
    /// grant can be neither added nor removed; one the role already holds may stay. A role a team's access gives
    /// cannot be given a permission that runs the site (409, <c>role_held_by_team</c>), and only an owner may add a
    /// permission to it or remove one (409, <c>role_held_by_team_owner_only</c>), but a caller held to no membership may
    /// remove one. A caller limited to the last 24 hours cannot change a role that a member or a live invite with full
    /// history has, nor give a role a permission whose holders are not limited to them (403).
    /// </summary>
    /// <inheritdoc cref="ITenantRoleService.UpdateRoleAsync"/>
    [HttpPut("{id:guid}")]
    [RequireScope(Scope.RolesManage)]
    [RemoteCommand(Invalidates = ["GetRoles"])]
    [ProducesResponseType(typeof(TenantRoleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateRole(
        Guid id,
        [FromBody] UpdateRoleRequest request,
        CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return this.CallerAccessFromTeamProblem();

        var holders = await _roleService.GetRoleHoldersAsync(
            _tenantAccessor.TenantId, ceiling.AccessEndsAt, ceiling.HistoryClamped, ct);
        if (RoleHeldPastCallerRefusal(holders, id) is { } heldPast)
            return heldPast;

        var grantedScopes = ceiling.Scopes;
        if (await _roleService.GetRoleByIdAsync(_tenantAccessor.TenantId, id, grantedScopes, ct) is not { } role)
            return NotFound();

        var read = request.Seen is { } seen
            ? new TenantRoleRead(seen.Name, seen.Description, seen.Permissions)
            : new TenantRoleRead(role.Name, role.Description, role.Permissions);
        ObjectResult? refusal = null;
        bool Allows(IReadOnlyList<string> held) =>
            (refusal = PermissionsRefusal(held, PermissionEdit.Onto(held, read.Permissions, request.Permissions), ceiling)) is null;
        if (!Allows(role.Permissions))
            return refusal!;

        SaveRoleResult? result;
        try
        {
            result = await _roleService.UpdateRoleAsync(
                _tenantAccessor.TenantId, id, request.Name, request.Description, request.Permissions, read,
                grantedScopes, HttpContext.MemberCaller(), Allows, ct);
        }
        catch (CallerAccessLoweredException lowered)
        {
            return await this.JudgeAgainAsync(
                lowered, Scope.RolesManage, () => UpdateRole(id, request, ct));
        }

        if (result == null)
            return NotFound();

        if (!result.Ok)
            return refusal ?? SaveProblem(result.Refusal);

        return Ok(result.Role);
    }

    /// <summary>
    /// Delete a role. Refused while a team's access gives it (400, <c>role_held_by_team</c>), and when it
    /// holds a permission the caller cannot grant, or a member or a live invite with full history has it and
    /// the caller is limited to the last 24 hours (403).
    /// </summary>
    /// <inheritdoc cref="ITenantRoleService.DeleteRoleAsync"/>
    [HttpDelete("{id:guid}")]
    [RequireScope(Scope.RolesManage)]
    [RemoteCommand(Invalidates = ["GetRoles"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> DeleteRole(Guid id, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return this.CallerAccessFromTeamProblem();

        var holders = await _roleService.GetRoleHoldersAsync(
            _tenantAccessor.TenantId, ceiling.AccessEndsAt, ceiling.HistoryClamped, ct);
        if (RoleHeldPastCallerRefusal(holders, id) is { } heldPast)
            return heldPast;

        if (await _roleService.GetRoleByIdAsync(_tenantAccessor.TenantId, id, ceiling.Scopes, ct) is { AboveCaller: true })
            return Problem(detail: HttpContextExtensions.RoleHoldsMoreDetail, statusCode: StatusCodes.Status403Forbidden);

        DeleteRoleResult result;
        try
        {
            result = await _roleService.DeleteRoleAsync(_tenantAccessor.TenantId, id, HttpContext.MemberCaller(), ct);
        }
        catch (CallerAccessLoweredException lowered)
        {
            return await this.JudgeAgainAsync(lowered, Scope.RolesManage, () => DeleteRole(id, ct));
        }

        if (!result.Ok)
            return RefusalProblem(result.Refusal, StatusCodes.Status400BadRequest);

        return NoContent();
    }

    /// <summary>
    /// The refusal of an edit that leaves a role that holds <paramref name="held"/> with <paramref name="left"/>, or null
    /// when the caller may go on: what it gains and loses must be within what they can give.
    /// </summary>
    private ObjectResult? PermissionsRefusal(IReadOnlyList<string> held, IReadOnlyList<string> left, GrantCeiling ceiling)
    {
        if (ceiling.HistoryClamped
            && MemberScopeResolver.IsExemptFromHistoryClamp(left)
            && !MemberScopeResolver.IsExemptFromHistoryClamp(held))
            return Problem(detail: HttpContextExtensions.HistoryCeilingDetail, statusCode: StatusCodes.Status403Forbidden);

        if (Scope.ValidateGrant(left.Except(held), ceiling.Scopes) is { } violation)
            return GrantProblem(violation);

        return Scope.HeldAbove(held.Except(left), ceiling.Scopes).Count > 0
            ? Problem(detail: HttpContextExtensions.UngrantablePermissionRemovalDetail, statusCode: StatusCodes.Status403Forbidden)
            : null;
    }

    /// <summary>
    /// The 403 for a change to a role a member or a live invite has whose access outlasts the caller's (the
    /// Public member's always does) or reads more history than the caller can give, or null when the
    /// caller may go on. A role edit changes what every holder can do.
    /// </summary>
    private ObjectResult? RoleHeldPastCallerRefusal(RoleHolders holders, Guid roleId) =>
        (holders.HeldPast.Contains(roleId) ? HttpContextExtensions.RoleHeldPastCallerDetail
            : holders.InvitedPast.Contains(roleId) ? HttpContextExtensions.RoleInvitedPastCallerDetail
            : holders.HeldWithFullHistory.Contains(roleId) ? HttpContextExtensions.RoleHeldWithFullHistoryDetail
            : holders.InvitedWithFullHistory.Contains(roleId) ? HttpContextExtensions.RoleInvitedWithFullHistoryDetail
            : null) is { } detail
            ? Problem(detail: detail, statusCode: StatusCodes.Status403Forbidden)
            : null;

    private ObjectResult SaveProblem(RoleChangeRefusal refusal) => RefusalProblem(refusal, StatusCodes.Status409Conflict);

    private ObjectResult RefusalProblem(RoleChangeRefusal refusal, int status) =>
        this.ProblemWithCode(refusal.Code, refusal.Description, status, title: refusal.Code);

    /// <summary>
    /// An unknown permission is malformed input; exceeding the ceiling is a refusal.
    /// </summary>
    private ObjectResult GrantProblem(GrantCeilingViolation violation) =>
        violation.Code == GrantCeilingViolation.UnknownPermission
            ? this.BadRequestProblem(violation.Description)
            : Problem(detail: violation.Description, statusCode: 403, title: "Forbidden");

}

public record CreateRoleRequest(string Name, string? Description, List<string> Permissions);

/// <summary>
/// A role after an edit. <see cref="Seen"/> is the role as the editor saw it, so that the edit changes only what
/// differs from it. Omit it to set the role whole.
/// </summary>
public record UpdateRoleRequest(string Name, string? Description, List<string> Permissions, SeenRole? Seen = null);

/// <summary>What an editor saw of a role.</summary>
public record SeenRole(string Name, string? Description, List<string> Permissions);
