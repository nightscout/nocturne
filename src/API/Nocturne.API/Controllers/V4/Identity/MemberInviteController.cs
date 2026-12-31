using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using OpenApi.Remote.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Controllers.V4.Identity;

/// <summary>
/// Invites to join the tenant, and the tenant's members. A caller can send, list and revoke
/// invites, accept an invite, list members, change a member's roles or permissions, set a member's
/// 24-hour history limit or the date their access ends, pause and resume a member's access, remove a member from the
/// tenant, step themselves down to a more limited role, and list, change and stop the teams given access to the tenant.
/// </summary>
/// <seealso cref="IMemberInviteService"/>
/// <seealso cref="ITenantService"/>
/// <seealso cref="ITenantRoleService"/>
[ApiController]
[System.ComponentModel.DisplayName("Members and Invites")]
[Tags("Identity")]
[Route("api/v4/member-invites")]
[Produces("application/json")]
[Authorize]
public class MemberInviteController : ControllerBase
{
    private const int DefaultHistoryPageSize = 25;

    private readonly IMemberInviteService _memberInviteService;
    private readonly ITenantService _tenantService;
    private readonly ITenantRoleService _tenantRoleService;
    private readonly ITenantMemberService _tenantMemberService;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly ITenantMembershipRepository _members;

    /// <summary>
    /// Initializes a new instance of <see cref="MemberInviteController"/>.
    /// </summary>
    /// <param name="memberInviteService">Service for invite token lifecycle management.</param>
    /// <param name="tenantService">Service for tenant membership operations.</param>
    /// <param name="tenantRoleService">Service for member role assignment.</param>
    /// <param name="tenantMemberService">Service for membership lookups.</param>
    /// <param name="tenantAccessor">Accessor for the current request tenant context.</param>
    /// <param name="members">The memberships and roles the member-management actions edit.</param>
    public MemberInviteController(
        IMemberInviteService memberInviteService,
        ITenantService tenantService,
        ITenantRoleService tenantRoleService,
        ITenantMemberService tenantMemberService,
        ITenantAccessor tenantAccessor,
        ITenantMembershipRepository members)
    {
        _memberInviteService = memberInviteService;
        _tenantService = tenantService;
        _tenantRoleService = tenantRoleService;
        _tenantMemberService = tenantMemberService;
        _tenantAccessor = tenantAccessor;
        _members = members ?? throw new ArgumentNullException(nameof(members));
    }

    /// <inheritdoc cref="IMemberInviteService.CreateInviteAsync"/>
    [HttpPost]
    [RequireInteractiveSession]
    [RequireScope(Scope.MembersInvite)]
    [RemoteCommand(Invalidates = ["ListInvites"])]
    [ProducesResponseType(typeof(MemberInviteResult), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateInvite(
        [FromBody] CreateMemberInviteRequest request, [FromServices] TimeProvider time)
    {
        var subjectId = HttpContext.GetSubjectId();
        if (subjectId == null)
            return Unauthorized();

        if (await HttpContext.IsCallerInactiveAsync(HttpContext.RequestAborted))
            return Challenge();

        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return this.CallerAccessFromTeamProblem();

        var limitTo24Hours = HttpContext.InheritGivenHistoryClamp(request.LimitTo24Hours);

        var accessEndsAt = HttpContext.InheritAccessEnd(AccessEndRequest.Instant(request.AccessEndsAt));
        if (AccessEndRequest.Refusal(HttpContext, accessEndsAt, time.GetUtcNow().UtcDateTime) is (var status, var detail))
            return Problem(detail: detail, statusCode: status);

        if (limitTo24Hours)
        {
            var invitePermissions = (await _tenantRoleService.GetRolePermissionsAsync(
                    _tenantAccessor.TenantId, request.RoleIds, HttpContext.RequestAborted))
                .Concat(request.DirectPermissions ?? []);
            if (MemberScopeResolver.IsExemptFromHistoryClamp(invitePermissions))
                return this.BadRequestProblem(MemberScopeResolver.ExemptFromHistoryClampDetail);
        }

        MemberInviteOutcome created;
        try
        {
            created = await _memberInviteService.CreateInviteAsync(
                _tenantAccessor.TenantId,
                subjectId.Value,
                ceiling.Scopes,
                request.RoleIds,
                accessEndsAt,
                HttpContext.PublicSiteOrigin(),
                HttpContext.MemberCaller(),
                request.DirectPermissions,
                request.Label,
                request.ExpiresInDays,
                request.MaxUses,
                limitTo24Hours);
        }
        catch (CallerAccessLoweredException lowered)
        {
            return await this.JudgeAgainAsync(lowered, Scope.MembersInvite, () => CreateInvite(request, time));
        }

        return created.Refusal switch
        {
            null => StatusCode(StatusCodes.Status201Created, created.Invite),
            MemberInviteCreationRefusal.MakerAccessFromTeam => this.CallerAccessFromTeamProblem(),
            _ => this.ProblemWithCode(
                MemberInviteProblemCodes.MakerNotInForce,
                "Only a member with current access to this site can make an invite.",
                StatusCodes.Status403Forbidden),
        };
    }

    /// <inheritdoc cref="IMemberInviteService.GetInvitesForTenantAsync"/>
    [HttpGet]
    [RequireScope(Scope.MembersInvite)]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<MemberInviteInfo>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListInvites()
    {
        var invites = await _memberInviteService.GetInvitesForTenantAsync(_tenantAccessor.TenantId);
        return Ok(invites.Select(i => i with { OutlastsCaller = HttpContext.OutlastsCallerAccess(i.AccessEndsAt) }).ToList());
    }

    /// <inheritdoc cref="IMemberInviteService.RevokeInviteAsync"/>
    [HttpDelete("{inviteId:guid}")]
    [RequireScope(Scope.MembersInvite)]
    [RemoteCommand(Invalidates = ["ListInvites"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RevokeInvite(Guid inviteId)
    {
        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return this.CallerAccessFromTeamProblem();

        if (ceiling.AccessEndsAt is not null
            && (await _memberInviteService.GetInvitesForTenantAsync(_tenantAccessor.TenantId))
                .FirstOrDefault(i => i.Id == inviteId) is { } invite
            && HttpContext.OutlastsCallerAccess(invite.AccessEndsAt))
            return Problem(detail: HttpContextExtensions.InviteOutlastsCallerDetail, statusCode: StatusCodes.Status403Forbidden);

        var revoked = await _memberInviteService.RevokeInviteAsync(inviteId, _tenantAccessor.TenantId);
        return revoked ? NoContent() : NotFound();
    }

    /// <inheritdoc cref="ITenantService.RemoveMemberAsync"/>
    /// <remarks>
    /// Keyed by subject, unlike the sibling <c>members/{id}</c> routes below, which take the
    /// membership id. Removal is the one operation whose caller — the cloud billing service as well
    /// as the member list — knows the subject rather than the membership.
    /// </remarks>
    [HttpDelete("members/{subjectId:guid}")]
    [RequireScope(Scope.MembersManage)]
    [RemoteCommand(Invalidates = ["GetMembers"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RemoveMember(Guid subjectId, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (IsCallersOwnMembership(subjectId))
            return this.BadRequestProblem(SelfRemovalDetail);

        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return this.CallerAccessFromTeamProblem();

        var judge = new ChangeJudge<TenantMemberRecord>(member =>
            this.MemberOutlastsCallerRefusal(member.AccessEndsAt)
            ?? (member.DirectReason is null ? null : MemberAboveCallerRefusal(member, ceiling)));
        if (await _members.FindMemberAsync(_tenantAccessor.TenantId, subjectId, ct) is { } read && !judge.Allows(read))
            return judge.Refusal!;

        MemberRemovalResult result;
        try
        {
            result = await _tenantService.RemoveMemberAsync(
                _tenantAccessor.TenantId, subjectId, judge.Allows, HttpContext.MemberCaller(), ct);
        }
        catch (CallerAccessLoweredException lowered)
        {
            return await this.JudgeAgainAsync(lowered, Scope.MembersManage, () => RemoveMember(subjectId, ct));
        }

        if (result.Ok)
            return NoContent();
        if (result.AccessFromTeam)
            return AccessFromTeamProblem();
        return result.ErrorDescription is { } reason
            ? this.BadRequestProblem(reason)
            : judge.Refusal!;
    }

    /// <summary>
    /// Get invite info for the accept page, along with where the caller stands relative to it.
    /// Requires no authentication. An invite that can no longer be accepted answers with the reason only.
    /// </summary>
    /// <remarks>
    /// Anonymous, because the invitee may have no account yet. A caller who does arrive signed in
    /// is reported in <see cref="JoinInviteInfo.Viewer"/> so the join page can offer acceptance
    /// instead of a second registration — including when they are signed in as a member of some
    /// other tenant on this instance, whose session cookie is domain-wide.
    /// <para>
    /// The token is the whole of the authorization, so an invite that can no longer be accepted
    /// answers with the reason alone, as the sibling alert-invite lookup does. The record it would
    /// otherwise return names the tenant, the inviter, and the roles and permissions being granted.
    /// </para>
    /// </remarks>
    [HttpGet("{token}/info")]
    [AllowAnonymous]
    [EnableRateLimiting("invite-lookup")]
    [InviteTokenAuthorized]
    [RemoteQuery]
    [ProducesResponseType(typeof(JoinInviteInfo), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetInviteInfo([CredentialRouteValue] string token, CancellationToken ct)
    {
        var tenantId = _tenantAccessor.TenantId;
        var invite = await _memberInviteService.GetInviteByTokenAsync(token, tenantId);
        if (invite == null)
            return NotFound();

        if (!invite.IsValid)
        {
            // 400 rather than 410, matching AcceptInvite below: the generated client passes a 400
            // ProblemDetails through to the caller, and describeSubmitError surfaces the reason,
            // whereas other 4xx statuses collapse to the generic message. Wording and order match
            // the acceptance refusal.
            if (invite is { IsExpired: false, IsRevoked: false, MakerMayNotGive: true })
            {
                return this.ProblemWithCode(
                    IMemberInviteService.MakerMayNotGiveCode, IMemberInviteService.MakerMayNotGiveDetail,
                    StatusCodes.Status400BadRequest);
            }

            var reason = invite.IsExpired ? "This invite has expired."
                : invite.IsRevoked ? "This invite has been revoked."
                : "This invite has reached its maximum uses.";

            return this.BadRequestProblem(reason);
        }

        var subjectId = HttpContext.GetSubjectId();
        if (subjectId == null)
            return Ok(ToJoinInfo(invite, null));

        var authContext = HttpContext.GetAuthContext();
        var isMember = await _tenantMemberService.IsDirectMemberAsync(subjectId.Value, tenantId, ct);

        return Ok(ToJoinInfo(invite, new InviteViewer(
            subjectId, authContext?.SubjectName, isMember,
            !isMember && await _memberInviteService.WasRemovedSinceAsync(invite, subjectId.Value))));
    }

    private static JoinInviteInfo ToJoinInfo(MemberInviteInfo invite, InviteViewer? viewer) => new(
        invite.TenantName,
        invite.CreatedByName,
        invite.RoleNames,
        invite.Permissions,
        invite.LimitTo24Hours,
        invite.ExpiresAt,
        invite.Permissions.Count > 0,
        Scope.IsViewOnlyForRecordsAndAccess(invite.Permissions),
        viewer,
        invite.AccessEndsAt,
        MemberScopeResolver.AcknowledgesForEveryone(invite.Permissions.ToHashSet()));

    /// <summary>
    /// Accept an invite and join the tenant. The caller must be signed in but need not already belong to the tenant.
    /// </summary>
    /// <remarks>
    /// The caller must be signed in as some subject, but need not already belong to this tenant —
    /// that is the point of an invite. <see cref="InviteTokenAuthorizedAttribute"/> is what lets a
    /// non-member reach this action at all, and the token is re-validated against the resolved
    /// tenant by the service before any membership is written.
    /// </remarks>
    [HttpPost("{token}/accept")]
    [Authorize]
    [InviteTokenAuthorized]
    [DenyDemoSubject]
    [DenyRemoteSession]
    [RemoteCommand]
    [ProducesResponseType(typeof(AcceptMemberInviteResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> AcceptInvite([CredentialRouteValue] string token)
    {
        var subjectId = HttpContext.GetSubjectId();
        if (subjectId == null)
            return Unauthorized();

        var result = await _memberInviteService.AcceptInviteAsync(
            token, subjectId.Value, _tenantAccessor.TenantId);

        // The refusal reason is written for the invitee — "You are already a member of this
        // tenant", "This invite has expired".
        if (result.ErrorCode == SelfAdmission.OwnInviteCode)
            return this.ProblemWithCode(SelfAdmission.OwnInviteCode, result.ErrorDescription, StatusCodes.Status403Forbidden);

        if (result.ErrorCode is IMemberInviteService.MakerMayNotGiveCode or IMemberInviteService.RemovedSinceCode)
            return this.ProblemWithCode(result.ErrorCode, result.ErrorDescription, StatusCodes.Status400BadRequest);

        if (!result.Success)
            return this.BadRequestProblem(result.ErrorDescription);

        return Ok(result);
    }

    /// <summary>
    /// List all members of the current tenant. Whether each has a confirmed recovery email is reported only to a caller who holds <c>members.manage</c>.
    /// </summary>
    [HttpGet("members")]
    [RequireScope(Scope.MembersInvite, Scope.MembersManage, Scope.SharingManage)]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<TenantMemberDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetMembers(CancellationToken ct)
    {
        var tenantId = _tenantAccessor.TenantId;
        var tenant = await _tenantService.GetByIdAsync(tenantId, ct);
        if (tenant == null)
            return NotFound();

        var managesMembers = HttpContext.HasScope(Scope.MembersManage);
        var ceiling = HttpContext.CallerGrantCeiling();
        var locked = ceiling is null ? [] : Scope.AtomsAbove(ceiling.Scopes);
        return Ok(tenant.Members
            .Select(m => m with
            {
                HasConfirmedRecoveryEmail = managesMembers ? m.HasConfirmedRecoveryEmail : null,
                OutlastsCaller = HttpContext.OutlastsCallerAccess(m.AccessEndsAt),
                AboveCaller = m is { IsSystemSubject: false, HeldAccess: { } held } ? ceiling?.Exceeding(held) : null,
                LockedPermissions = m.IsSystemSubject ? [] : locked,
            })
            .ToList());
    }

    /// <summary>
    /// The teams with access to the current tenant: each team's name, the roles given, the limit, the
    /// end and whether it has passed, who approved it and when.
    /// </summary>
    [HttpGet("team-access")]
    [RequireScope(Scope.MembersInvite, Scope.MembersManage, Scope.SharingManage)]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<TenantTeamAccess>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetTeamAccess(
        [FromServices] ITeamRepository teams, [FromServices] TimeProvider time, CancellationToken ct)
    {
        var tenantId = _tenantAccessor.TenantId;
        var onlyOwnersMayStop = HttpContext.IsCallerMember()
            && !(HttpContext.GetSubjectId() is { } callerId && await _tenantService.IsOwnerAsync(tenantId, callerId, ct));
        return Ok((await teams.ListAccessOfTenantAsync(tenantId, time.GetUtcNow().UtcDateTime, ct))
            .Select(access => access with { OnlyOwnersMayStop = onlyOwnersMayStop })
            .ToList());
    }

    /// <summary>
    /// Stops a team's access to the current tenant at once. Only an owner may, as only an owner may
    /// give it.
    /// </summary>
    [HttpDelete("team-access/{teamId:guid}")]
    [RequireScope(Scope.MembersManage)]
    [RemoteCommand(Invalidates = ["GetTeamAccess", "GetMembers", "GetMemberHistory"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> StopTeamAccess(
        Guid teamId, [FromServices] TeamAccessService access, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        // A credential held to no membership acts for the platform, which has no owner role to check.
        var stoppedBy = HttpContext.IsCallerMember() ? HttpContext.GetSubjectId() : null;
        return await access.StopAsync(_tenantAccessor.TenantId, teamId, stoppedBy, ct) switch
        {
            OwnerDecision.NotOwner => this.TeamAccessProblem(TeamAccessRefusal.NotOwner),
            var decision => StaffDecisionResult(decision),
        };
    }

    /// <summary>
    /// Approves a staff member of a team with access to the current tenant, so they reach it through the
    /// team. Lifts a decline. Only an owner may.
    /// </summary>
    [HttpPost("team-access/{teamId:guid}/staff/{subjectId:guid}/approve")]
    [RequireScope(Scope.MembersManage)]
    [RemoteCommand(Invalidates = ["GetTeamAccess", "GetMembers", "GetMemberHistory"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ApproveTeamStaff(
        Guid teamId, Guid subjectId, [FromServices] TeamAccessService access, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();
        if (HttpContext.GetSubjectId() is not { } callerId)
            return Unauthorized();

        return StaffDecisionResult(await access.ApproveStaffAsync(_tenantAccessor.TenantId, teamId, callerId, subjectId, ct));
    }

    /// <summary>
    /// Declines a staff member of a team with access to the current tenant, approved or waiting, so they do
    /// not reach it through the team, whatever the team changes, until an owner approves them. Only an
    /// owner may.
    /// </summary>
    [HttpPost("team-access/{teamId:guid}/staff/{subjectId:guid}/decline")]
    [RequireScope(Scope.MembersManage)]
    [RemoteCommand(Invalidates = ["GetTeamAccess", "GetMembers", "GetMemberHistory"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeclineTeamStaff(
        Guid teamId, Guid subjectId, [FromServices] TeamAccessService access, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();
        if (HttpContext.GetSubjectId() is not { } callerId)
            return Unauthorized();

        return StaffDecisionResult(await access.DeclineStaffAsync(_tenantAccessor.TenantId, teamId, callerId, subjectId, ct));
    }

    /// <summary>
    /// Sets who decides which staff of a team with access to the current tenant reach it (<see cref="TeamStaffRule"/>).
    /// To an owner approving keeps the staff already approved, and each new or widened staff member waits for an
    /// owner. To the team deciding, from either other rule, approves every waiting staff member at once and keeps
    /// the declined declined. Trusting the whole team gives every staff member access, the waiting and the declined
    /// too, until the site stops trusting it. Only an owner may.
    /// </summary>
    [HttpPut("team-access/{teamId:guid}/staff-rule")]
    [RequireScope(Scope.MembersManage)]
    [RemoteCommand(Invalidates = ["GetTeamAccess", "GetMembers", "GetMemberHistory"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetTeamStaffRule(
        Guid teamId, [FromBody] SetTeamStaffRuleRequest request, [FromServices] TeamAccessService access, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();
        if (HttpContext.GetSubjectId() is not { } callerId)
            return Unauthorized();
        if (!TeamStaffRule.IsKnown(request.StaffRule))
            return this.StaffRuleInvalidProblem();

        return StaffDecisionResult(
            await access.SetStaffRuleAsync(_tenantAccessor.TenantId, teamId, callerId, request.StaffRule, ct));
    }

    /// <summary>
    /// The people the current tenant stopped reaching it through any team, the latest first, with when and
    /// who. A person no longer staff of any team is listed too, so the stop can always be removed.
    /// </summary>
    [HttpGet("team-staff-blocks")]
    [RequireScope(Scope.MembersInvite, Scope.MembersManage, Scope.SharingManage)]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<TenantTeamStaffBlock>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetTeamStaffBlocks([FromServices] ITeamRepository teams, CancellationToken ct) =>
        Ok(await teams.ListStaffBlocksOfTenantAsync(_tenantAccessor.TenantId, ct));

    /// <summary>
    /// Stops a person reaching the current tenant through any team, now and later, under every staff rule.
    /// Access they have directly does not change. The person must be staff of a team with access to the
    /// tenant. A stop already set changes nothing. Only an owner may.
    /// </summary>
    [HttpPost("team-staff-blocks/{subjectId:guid}")]
    [RequireScope(Scope.MembersManage)]
    [RemoteCommand(Invalidates = ["GetTeamAccess", "GetMembers", "GetMemberHistory", "GetTeamStaffBlocks"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BlockTeamStaff(Guid subjectId, [FromServices] TeamAccessService access, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();
        if (HttpContext.GetSubjectId() is not { } callerId)
            return Unauthorized();

        return StaffDecisionResult(await access.BlockStaffAsync(_tenantAccessor.TenantId, callerId, subjectId, ct));
    }

    /// <summary>
    /// Lets a person reach the current tenant through teams again, with what their staff rows and each team's
    /// staff rule give. Removing a stop that is not there changes nothing. Only an owner may.
    /// </summary>
    [HttpDelete("team-staff-blocks/{subjectId:guid}")]
    [RequireScope(Scope.MembersManage)]
    [RemoteCommand(Invalidates = ["GetTeamAccess", "GetMembers", "GetMemberHistory", "GetTeamStaffBlocks"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UnblockTeamStaff(Guid subjectId, [FromServices] TeamAccessService access, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();
        if (HttpContext.GetSubjectId() is not { } callerId)
            return Unauthorized();

        return StaffDecisionResult(await access.UnblockStaffAsync(_tenantAccessor.TenantId, callerId, subjectId, ct));
    }

    /// <summary>
    /// Sets what a team's access to the current tenant gives: its roles, the 24-hour limit and the end, sent
    /// whole. With <c>seen</c>, only what differs from it is changed, and the rest stays as it is stored. Bounded by the
    /// caller's own access and credential, as an approval is, and not by the link the access was made from. No staff
    /// member is sent back to waiting, and each staff decision and the switch stay as they are. Only an owner may.
    /// </summary>
    [HttpPut("team-access/{teamId:guid}")]
    [RequireScope(Scope.MembersManage)]
    [RemoteCommand(Invalidates = ["GetTeamAccess", "GetMembers", "GetMemberHistory"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> EditTeamAccess(
        Guid teamId, [FromBody] EditTeamAccessRequest request, [FromServices] TeamAccessService access, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();
        if (HttpContext.GetSubjectId() is not { } callerId || HttpContext.GetAuthContext() is not { } auth)
            return Unauthorized();
        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return this.CallerAccessFromTeamProblem();

        var caller = new TeamAccessApproverCredential(callerId, auth.AuthType, ceiling.Scopes, ceiling.HistoryClamped);
        var terms = new TeamAccessTerms(request.RoleIds, request.LimitTo24Hours, AccessEndRequest.Instant(request.AccessEndsAt))
        {
            Read = request.Seen is { } seen
                ? new TeamAccessTerms(seen.RoleIds, seen.LimitTo24Hours, AccessEndRequest.Instant(seen.AccessEndsAt))
                : null,
        };
        return await access.EditAccessAsync(_tenantAccessor.TenantId, teamId, caller, terms, ct) switch
        {
            { Decision: OwnerDecision.Decided, Refusal: { } refusal } => this.TeamAccessProblem(refusal),
            { Decision: OwnerDecision.Decided } => NoContent(),
            { Decision: OwnerDecision.AccessFromTeam } => this.CallerAccessFromTeamProblem(),
            { Decision: OwnerDecision.NotOwner } => this.TeamAccessProblem(TeamAccessRefusal.NotOwner),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// A page of the changes to what the current tenant's members can read, newest first: members
    /// joining and leaving, roles and direct permissions given or taken, history limits, end dates, and
    /// the permissions a role grants. Narrow it to one member with <c>memberSubjectId</c>, which also
    /// says when that member's access ended.
    /// </summary>
    [HttpGet("members/history")]
    [RequireScope(Scope.MembersManage)]
    [RemoteQuery]
    [ProducesResponseType(typeof(MemberHistoryPage), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<MemberHistoryPage>> GetMemberHistory(
        [FromServices] IMemberHistoryReader history,
        [FromServices] TimeProvider time,
        [FromQuery] Guid? memberSubjectId = null,
        [FromQuery] int limit = DefaultHistoryPageSize,
        [FromQuery] int offset = 0,
        CancellationToken ct = default)
    {
        var page = await history.GetAsync(
            _tenantAccessor.TenantId,
            memberSubjectId,
            V4ReadLimits.ClampPageSize(limit),
            V4ReadLimits.ClampOffset(offset),
            time.GetUtcNow().UtcDateTime,
            ct);
        return Ok(page);
    }

    /// <summary>
    /// Change a member's roles, direct permissions, 24-hour limit and the date their access ends, all of it or
    /// none. A part that is absent or null stays as it is, and a refused part leaves the others unchanged too.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A role or permission the caller could not grant can be neither added nor removed; one the member already
    /// holds stays in the set that is sent. The member is judged both as they are and as the whole change leaves
    /// them.
    /// </para>
    /// <para>
    /// With <c>seenRoleIds</c> or <c>seenDirectPermissions</c>, only what differs from that set is given or taken away,
    /// and the rest stays as it is stored. Without it, the set replaces what is stored. Each does nothing without the
    /// set it goes with.
    /// </para>
    /// <para>
    /// From the end date the membership grants nothing, and nothing is revoked, so a later date restores the same
    /// access. To end access now, remove the member.
    /// </para>
    /// <para>
    /// The Public member holds what the public link shares. While the link is off, a change to its roles, permissions
    /// or limit is refused (409, <c>share_link_off</c>), since turning the link on replaces all three.
    /// </para>
    /// </remarks>
    [HttpPatch("members/{id:guid}")]
    [RequireScope(Scope.MembersManage)]
    [RemoteCommand(Invalidates = ["GetMembers"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> UpdateMember(
        Guid id,
        [FromBody] UpdateMemberRequest request,
        [FromServices] TimeProvider time,
        CancellationToken ct) =>
        ApplyMemberUpdateAsync(
            id, request, request.ChangesAccessEnd ? time.GetUtcNow().UtcDateTime : null, ct);

    /// <summary>
    /// Set roles for a member, as the member update does with the roles alone. <c>RoleIds</c> is the member's whole
    /// role set after the change. A role the caller could not grant can be neither added nor removed, so one the
    /// member already holds must stay in the set.
    /// </summary>
    [HttpPut("members/{id:guid}/roles")]
    [RequireScope(Scope.MembersManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> SetMemberRoles(
        Guid id,
        [FromBody] SetMemberRolesRequest request,
        CancellationToken ct) =>
        ApplyMemberUpdateAsync(id, new UpdateMemberRequest { RoleIds = request.RoleIds }, at: null, ct);

    /// <summary>
    /// Makes the change <paramref name="request"/> asks for. <paramref name="at"/> is the instant it is made at, the
    /// clock's when null.
    /// </summary>
    private async Task<IActionResult> ApplyMemberUpdateAsync(
        Guid id, UpdateMemberRequest request, DateTime? at, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return this.CallerAccessFromTeamProblem();

        if (request is { ClearAccessEnd: true, AccessEndsAt: not null })
            return this.BadRequestProblem("Set an end date or clear it, not both.");

        var tenantId = _tenantAccessor.TenantId;
        var member = await _members.GetMemberAsync(tenantId, id, ct);

        if (member == null)
            return NotFound();

        if (member.DirectReason is not { } direct)
            return AccessFromTeamProblem();

        if (request is { ChangesGrant: false, LimitTo24Hours: null, ChangesAccessEnd: false })
            return NoContent();

        var change = ChangeFrom(direct, request);
        var judge = new ChangeJudge<MemberChangeBasis>(basis => ChangeRefusal(basis, request, change, ceiling));
        var addedPermissions = await _members.ListRolePermissionsAsync(tenantId, change.AddedRoleIds, ct);
        var linkOff = await _members.IsShareLinkOffAsync(member, ct);
        if (!judge.Allows(new MemberChangeBasis(member, addedPermissions, at ?? DateTime.UtcNow, linkOff)))
            return judge.Refusal!;

        OwnerGuardedChange changed;
        try
        {
            changed = await _tenantService.ChangeMemberAsync(
                tenantId, member.Id, change, at, judge.Allows, HttpContext.MemberCaller(), ct);
        }
        catch (CallerAccessLoweredException lowered)
        {
            return await this.JudgeAgainAsync(
                lowered, Scope.MembersManage, () => ApplyMemberUpdateAsync(id, request, at, ct));
        }

        switch (changed)
        {
            case OwnerGuardedChange.NotAllowed:
                return judge.Refusal!;
            case OwnerGuardedChange.NotFound:
                return NotFound();
            case OwnerGuardedChange.LastOwner:
                return this.BadRequestProblem(TenantOwnerFilter.LastOwnerRefusal);
            case OwnerGuardedChange.OwnerAccessEnds:
                return this.BadRequestProblem(
                    request.AccessEndsAt is null ? AccessEndRequest.ClearBeforeOwnerDetail : AccessEndRequest.OwnerDetail);
            case OwnerGuardedChange.FromTeam:
                return AccessFromTeamProblem();
        }

        return NoContent();
    }

    /// <summary>
    /// The change to what the caller asks for, from what they saw, or from <paramref name="direct"/> as their edit found
    /// it when they do not say, so a role or a permission someone else gives or takes meanwhile stays as they left it.
    /// </summary>
    private static MemberChange ChangeFrom(TenantMemberReasonRecord direct, UpdateMemberRequest request)
    {
        var held = request.SeenRoleIds ?? direct.Roles.Select(r => r.RoleId).ToList();
        return new MemberChange
        {
            RemovedRoleIds = request.RoleIds is { } kept ? held.Except(kept).ToList() : [],
            AddedRoleIds = request.RoleIds is { } wanted ? wanted.Except(held).ToList() : [],
            DirectPermissions = request.DirectPermissions is { } permissions
                ? new MemberPermissionsChange(request.SeenDirectPermissions ?? direct.DirectPermissions ?? [], permissions)
                : null,
            LimitTo24Hours = request.LimitTo24Hours,
            AccessEnd = request.ChangesAccessEnd ? new MemberAccessEnd(AccessEndRequest.Instant(request.AccessEndsAt)) : null,
        };
    }

    /// <summary>
    /// Replaces the caller's own roles with <see cref="RoleSeeds.Caretaker"/>, for a helper handing
    /// the tenant over. Direct permissions and the history clamp stay as they are.
    /// Refused unless the caller could grant that role.
    /// </summary>
    /// <remarks>
    /// The one self-edit allowed past <see cref="IsCallersOwnMembership"/> and
    /// <see cref="SelfEditDetail"/>. It can only narrow: it is refused unless caretaker is within what
    /// the caller may give (<see cref="HttpContextExtensions.CallerGrantCeiling"/>) and within the
    /// direct reason it writes.
    /// </remarks>
    [HttpPost("members/self/step-down")]
    [RequireInteractiveSession]
    [DenyDemoSubject]
    [RemoteCommand]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> StepDown(CancellationToken ct)
    {
        if (HttpContext.GetSubjectId() is not { } subjectId)
            return Unauthorized();

        var tenantId = _tenantAccessor.TenantId;
        var member = await _members.FindMemberAsync(tenantId, subjectId, ct);
        var caretakerId = await _members.FindRoleIdBySlugAsync(tenantId, RoleSeeds.Caretaker, ct);
        if (member == null || caretakerId is not { } caretaker)
            return NotFound();

        if (member.DirectReason is not { } direct)
            return AccessFromTeamProblem();

        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return this.CallerAccessFromTeamProblem();

        var caretakerPermissions = await _tenantRoleService.GetRolePermissionsAsync(tenantId, [caretaker], ct);
        ObjectResult Widens() =>
            Problem(detail: "Cannot step down to a role with more access than you have.", statusCode: 403);
        var judge = new ChangeJudge<TenantMemberRecord>(m =>
            Scope.ValidateGrant(
                caretakerPermissions, Scope.NormalizeMemberPermissions(m.DirectReason!.EffectivePermissions(m.SubjectKind))) is null
                ? null
                : Widens());
        if (!(await _tenantRoleService.ValidateRoleGrantAsync(tenantId, [caretaker], ceiling.Scopes, ct)).Ok)
            return Widens();
        if (!judge.Allows(member))
            return judge.Refusal!;

        var held = direct.Roles.Select(r => r.RoleId).ToList();
        var change = new MemberChange
        {
            RemovedRoleIds = held.Where(role => role != caretaker).ToList(),
            AddedRoleIds = held.Contains(caretaker) ? [] : [caretaker],
        };
        OwnerGuardedChange changed;
        try
        {
            changed = await _tenantService.ChangeMemberAsync(
                tenantId, member.Id, change, at: null, basis => judge.Allows(basis.Member), HttpContext.MemberCaller(), ct);
        }
        catch (CallerAccessLoweredException lowered)
        {
            return await this.JudgeAgainAsync(lowered, requiredScope: null, () => StepDown(ct));
        }

        return changed switch
        {
            OwnerGuardedChange.NotAllowed => judge.Refusal!,
            OwnerGuardedChange.NotFound => NotFound(),
            OwnerGuardedChange.LastOwner => this.BadRequestProblem(TenantOwnerFilter.LastOwnerRefusal),
            OwnerGuardedChange.FromTeam => AccessFromTeamProblem(),
            _ => NoContent(),
        };
    }

    /// <summary>
    /// Set direct permissions for a member, as the member update does with the permissions alone. Null means none.
    /// A permission the caller could not grant can be neither added nor removed, so one the member already holds must
    /// stay in the set.
    /// </summary>
    [HttpPut("members/{id:guid}/permissions")]
    [RequireScope(Scope.MembersManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> SetMemberPermissions(
        Guid id,
        [FromBody] SetMemberPermissionsRequest request,
        CancellationToken ct) =>
        ApplyMemberUpdateAsync(
            id, new UpdateMemberRequest { DirectPermissions = request.DirectPermissions ?? [] }, at: null, ct);

    /// <summary>
    /// Get effective permissions for a member (union of role permissions + direct permissions).
    /// </summary>
    [HttpGet("members/{id:guid}/effective-permissions")]
    [RequireScope(Scope.SharingManage)]
    [ProducesResponseType(typeof(List<string>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetEffectivePermissions(Guid id, CancellationToken ct)
    {
        var tenantId = _tenantAccessor.TenantId;
        if (await _members.GetMemberAsync(tenantId, id, ct) == null)
            return NotFound();

        var permissions = await _tenantRoleService.GetEffectivePermissionsAsync(id, ct);
        return Ok(permissions);
    }

    /// <summary>
    /// Update the 24-hour data limit for a member, as the member update does with the limit alone.
    /// </summary>
    [HttpPut("members/{id:guid}/limit-to-24-hours")]
    [RequireScope(Scope.MembersManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> SetMemberLimitTo24Hours(
        Guid id,
        [FromBody] SetMemberLimitTo24HoursRequest request,
        CancellationToken ct) =>
        ApplyMemberUpdateAsync(id, new UpdateMemberRequest { LimitTo24Hours = request.LimitTo24Hours }, at: null, ct);

    /// <summary>
    /// Set when a member's access ends, or clear it with null, as the member update does with the end alone. From
    /// that instant the membership grants nothing, and nothing is revoked, so a later date restores the same access.
    /// </summary>
    /// <remarks>
    /// To end access now, remove the member: an end at or before now is refused. A caller whose own access ends
    /// cannot set a later end or clear one, nor change a member whose access outlasts theirs. An owner cannot be
    /// given an end date.
    /// </remarks>
    [HttpPut("members/{id:guid}/access-end")]
    [RequireScope(Scope.MembersManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> SetMemberAccessEnd(
        Guid id,
        [FromBody] SetMemberAccessEndRequest request,
        [FromServices] TimeProvider time,
        CancellationToken ct) =>
        ApplyMemberUpdateAsync(
            id,
            new UpdateMemberRequest { AccessEndsAt = request.AccessEndsAt, ClearAccessEnd = request.AccessEndsAt is null },
            time.GetUtcNow().UtcDateTime,
            ct);

    /// <summary>
    /// Pauses all access of a member to the current tenant, direct and through teams, until somebody resumes it. Their
    /// roles, permissions, limit and end date stay, and nothing they made is revoked. Pausing a paused member changes
    /// nothing.
    /// </summary>
    /// <remarks>
    /// The guest links and public year-in-review links the member made open nothing meanwhile. An owner cannot be
    /// paused. A member who has access through a team is paused only by an owner.
    /// </remarks>
    [HttpPost("members/{id:guid}/pause")]
    [RequireScope(Scope.MembersManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<IActionResult> PauseMember(Guid id, CancellationToken ct) => SetPausedAsync(id, paused: true, ct);

    /// <summary>
    /// Resumes the paused access of a member to the current tenant, with the same roles, permissions, limit and end
    /// date. Their apps work again with no new sign-in. Resuming a member who is not paused changes nothing.
    /// </summary>
    [HttpPost("members/{id:guid}/resume")]
    [RequireScope(Scope.MembersManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<IActionResult> ResumeMember(Guid id, CancellationToken ct) => SetPausedAsync(id, paused: false, ct);

    private async Task<IActionResult> SetPausedAsync(Guid id, bool paused, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (HttpContext.CallerGrantCeiling() is not { } ceiling)
            return this.CallerAccessFromTeamProblem();

        var judge = new ChangeJudge<TenantMemberRecord>(member =>
            (IsCallersOwnMembership(member.SubjectId) ? this.BadRequestProblem(SelfPauseDetail) : null)
            ?? this.MemberOutlastsCallerRefusal(member.AccessEndsAt)
            ?? MemberAboveCallerRefusal(member, ceiling));

        MemberPauseOutcome outcome;
        try
        {
            outcome = await _tenantService.SetMemberPausedAsync(
                _tenantAccessor.TenantId, id, paused, judge.Allows, HttpContext.MemberCaller(), ct);
        }
        catch (CallerAccessLoweredException lowered)
        {
            return await this.JudgeAgainAsync(lowered, Scope.MembersManage, () => SetPausedAsync(id, paused, ct));
        }

        return outcome switch
        {
            MemberPauseOutcome.Done => NoContent(),
            MemberPauseOutcome.NotFound => NotFound(),
            MemberPauseOutcome.NotAllowed => judge.Refusal!,
            MemberPauseOutcome.Owner => this.BadRequestProblem("An owner's access cannot be paused."),
            MemberPauseOutcome.SystemSubject => this.BadRequestProblem("The access of a system member cannot be paused."),
            MemberPauseOutcome.OwnerOnly => this.ProblemWithCode(
                MemberPauseProblemCodes.OwnerOnly,
                "This person has access through a team, so only an owner can pause or resume it.",
                StatusCodes.Status403Forbidden),
            _ => throw new ArgumentOutOfRangeException(nameof(id), outcome, null),
        };
    }

    private const string SelfPauseDetail =
        "Cannot pause or resume your own access; ask another member with members.manage.";

    private const string SelfEditDetail =
        "Cannot change your own roles or permissions; ask another member with members.manage.";

    private const string SelfRemovalDetail =
        "Cannot remove your own membership; ask another member with members.manage.";

    private const string UngrantableRoleRemovalDetail = "Cannot remove a role you cannot grant.";

    /// <summary>
    /// The 403 for a change that acts on the whole membership of a member who holds something the caller
    /// could not grant (<see cref="GrantCeiling.Exceeding"/>), or null when the caller may go on. A
    /// system subject is no person whose access a caller takes away, so the rule does not cover one.
    /// </summary>
    private ObjectResult? MemberAboveCallerRefusal(TenantMemberRecord member, GrantCeiling ceiling) =>
        member.IsSystemSubject
            ? null
            : ceiling.Exceeding(member.HeldAccess) switch
            {
                MemberAboveCaller.Permissions => Problem(
                    detail: HttpContextExtensions.MemberHoldsMoreDetail, statusCode: StatusCodes.Status403Forbidden),
                MemberAboveCaller.History => Problem(
                    detail: HttpContextExtensions.MemberReadsMoreHistoryDetail, statusCode: StatusCodes.Status403Forbidden),
                _ => null,
            };

    /// <summary>
    /// The 403 for a change to the roles or direct permissions of a member who reads full history by a
    /// caller who can give only the last 24 hours, or null when the caller may go on: what the member gains
    /// or loses reads history the caller could not give. It covers the Public member too.
    /// </summary>
    private ObjectResult? HistoryAboveCallerRefusal(TenantMemberRecord member, GrantCeiling ceiling) =>
        ceiling.HistoryClamped && member.HeldAccess.ReadsFullHistory
            ? Problem(detail: HttpContextExtensions.MemberReadsMoreHistoryDetail, statusCode: StatusCodes.Status403Forbidden)
            : null;

    /// <summary>The refusal of any edit of <paramref name="member"/> by this caller, or null when they may go on.</summary>
    private ObjectResult? EditRefusal(TenantMemberRecord member) =>
        (member.IsPublicSubject() ? this.PublicSharingEndDateRefusal() : null)
        ?? this.MemberOutlastsCallerRefusal(member.AccessEndsAt)
        ?? (IsCallersOwnMembership(member.SubjectId) ? this.BadRequestProblem(SelfEditDetail) : null)
        ?? (DeviceHolderDetail(member) is { } deviceHolder ? this.BadRequestProblem(deviceHolder) : null);

    /// <summary>
    /// The first reason this caller may not make <paramref name="change"/> to the member <paramref name="basis"/>
    /// names, or null when they may go on: who the member is, then the roles, the direct permissions, the 24-hour
    /// limit and the end date, each read with what the whole change leaves of the others. What the owner rules
    /// refuse comes after these (<see cref="ITenantService.ChangeMemberAsync"/>).
    /// </summary>
    private ObjectResult? ChangeRefusal(
        MemberChangeBasis basis, UpdateMemberRequest request, MemberChange change, GrantCeiling ceiling)
    {
        var member = basis.Member;
        var direct = member.DirectReason!;
        var taken = direct.Roles.Where(r => change.RemovedRoleIds.Contains(r.RoleId)).ToList();
        var kept = direct.Roles.Except(taken).ToList();
        var held = direct.DirectPermissions ?? [];
        var permissions = change.DirectPermissions?.Onto(held) ?? held;
        var given = kept.SelectMany(r => r.Permissions)
            .Concat(basis.AddedRolePermissions.SelectMany(role => role))
            .Concat(permissions)
            .ToList();

        if (MemberRefusal(member, basis.ShareLinkOff, request, ceiling) is { } refusal)
            return refusal;

        if (RoleGrantValidation.Of(change.AddedRoleIds, basis.AddedRolePermissions, ceiling.Scopes).Refusal is { } roleRefusal)
            return RoleGrantProblem(roleRefusal);

        if (request.ChangesGrant && kept.Count == 0 && change.AddedRoleIds.Count == 0 && permissions.Count == 0)
        {
            return this.BadRequestProblem(change.RemovedRoleIds.Count > 0 || request.DirectPermissions is null
                ? "Cannot remove all roles when member has no direct permissions"
                : "Cannot remove all permissions when member has no roles");
        }

        if (Scope.HeldAbove(taken.SelectMany(r => r.Permissions), ceiling.Scopes).Count > 0)
            return Problem(detail: UngrantableRoleRemovalDetail, statusCode: 403);

        return (change.DirectPermissions is { } edit ? PermissionsRefusal(member, held, edit, ceiling) : null)
            ?? (request.ChangesGrant ? ExemptionRefusal(member, given, ceiling) : null)
            ?? (request.LimitTo24Hours is { } limit ? LimitRefusal(member, given, permissions, limit, ceiling) : null)
            ?? (change.AccessEnd is { } end && AccessEndRequest.Refusal(HttpContext, end.EndsAt, basis.Now) is (var status, var detail)
                ? Problem(detail: detail, statusCode: status)
                : null);
    }

    /// <summary>
    /// The refusal of the parts <paramref name="request"/> changes for who <paramref name="member"/> is and what they hold
    /// before it, or null. <paramref name="shareLinkOff"/> means the member is the Public member of a link that is off, so an
    /// edit would be lost when it is turned on.
    /// </summary>
    private ObjectResult? MemberRefusal(
        TenantMemberRecord member, bool shareLinkOff, UpdateMemberRequest request, GrantCeiling ceiling) =>
        (request.ChangesGrant || request.LimitTo24Hours is not null
            ? EditRefusal(member) ?? (shareLinkOff ? ShareLinkOffProblem() : null)
            : null)
        ?? (request.ChangesAccessEnd ? AccessEndRefusal(member) : null)
        ?? (request.ChangesGrant ? HistoryAboveCallerRefusal(member, ceiling) : null)
        ?? (request.ChangesAccessEnd || request.LimitTo24Hours is not null ? MemberAboveCallerRefusal(member, ceiling) : null);

    /// <summary>The refusal of any end date, or of clearing one, for <paramref name="member"/> by this caller, or null when they may go on.</summary>
    private ObjectResult? AccessEndRefusal(TenantMemberRecord member) =>
        this.MemberOutlastsCallerRefusal(member.AccessEndsAt)
        ?? (IsCallersOwnMembership(member.SubjectId) ? this.BadRequestProblem(SelfEditDetail) : null)
        ?? (member.IsSystemSubject ? this.BadRequestProblem(AccessEndRequest.SystemSubjectDetail) : null);

    /// <summary>
    /// The refusal of giving or taking a direct permission this caller could not grant, or null when they may go on.
    /// </summary>
    /// <remarks>
    /// The Public system subject serves the anonymous share viewer, so the granter's own permissions are the wrong
    /// bound: an owner holding "*" would otherwise be able to give an unauthenticated reader everything.
    /// <c>ShareLinkService.SetScopesAsync</c> bounds the same rows to <see cref="Scope.PublicShareScopes"/>; both
    /// writers have to agree or the narrower one is decorative. What the edit adds is also within what the caller may
    /// share. What it takes away is judged as for every other member.
    /// </remarks>
    private ObjectResult? PermissionsRefusal(
        TenantMemberRecord member, IReadOnlyList<string> held, MemberPermissionsChange edit, GrantCeiling ceiling)
    {
        var left = edit.Onto(held);
        if (member.IsPublicSubject())
        {
            var outsideShareVocabulary = edit.Wanted.Where(p => !Scope.PublicShareScopes.Contains(p)).ToList();
            if (outsideShareVocabulary.Count > 0)
                return this.BadRequestProblem($"Public access cannot be granted: {string.Join(", ", outsideShareVocabulary)}.");

            if (this.SharingRefusal(left.Except(held), fullHistory: false) is { } sharingRefusal)
                return sharingRefusal;
        }
        else if (Scope.ValidateGrant(left.Except(held), ceiling.Scopes) is { } violation)
        {
            return GrantProblem(violation);
        }

        return Scope.HeldAbove(held.Except(left), ceiling.Scopes).Count > 0
            ? Problem(detail: HttpContextExtensions.UngrantablePermissionRemovalDetail, statusCode: 403)
            : null;
    }

    /// <summary>
    /// The refusal of a 24-hour limit on a member whose direct reason, giving <paramref name="given"/> after the
    /// change, is exempt from it, or of lifting one by a caller who is limited; null when the caller may go on. Lifting
    /// the Public member's limit gives anyone with the link all history of every category it then shares, so the caller
    /// must be able to share each of them. <paramref name="directPermissions"/> are the direct permissions after the change,
    /// which <paramref name="given"/> includes.
    /// </summary>
    private ObjectResult? LimitRefusal(
        TenantMemberRecord member,
        IReadOnlyCollection<string> given,
        IReadOnlyList<string> directPermissions,
        bool limitTo24Hours,
        GrantCeiling ceiling)
    {
        if (!limitTo24Hours && member.IsPublicSubject() && member.LimitTo24Hours)
            return this.SharingRefusal(Scope.PublicShareOf(given, directPermissions), fullHistory: true);

        if (!limitTo24Hours)
            return ceiling.HistoryClamped ? Problem(detail: HttpContextExtensions.HistoryCeilingDetail, statusCode: 403) : null;

        return MemberScopeResolver.IsExemptFromHistoryClamp(MemberPermissions.CountedFor(given, member.SubjectKind))
            ? this.BadRequestProblem(MemberScopeResolver.ExemptFromHistoryClampDetail)
            : null;
    }

    /// <summary>
    /// The refusal of a change to a member who holds no direct reason. The member's access comes from
    /// a team, and the owner's lever is stopping that team's access, not this list.
    /// </summary>
    private ObjectResult AccessFromTeamProblem() =>
        this.ProblemWithCode(MemberAccessFromTeam.Code, MemberAccessFromTeam.Detail, StatusCodes.Status409Conflict);

    private ObjectResult ShareLinkOffProblem() =>
        this.ProblemWithCode(
            ShareLinkProblemCodes.LinkOff, ShareLinkProblemCodes.ChangeWhileOffDetail, StatusCodes.Status409Conflict);

    private IActionResult StaffDecisionResult(OwnerDecision decision) => decision switch
    {
        OwnerDecision.Decided => NoContent(),
        OwnerDecision.AccessFromTeam => this.CallerAccessFromTeamProblem(),
        OwnerDecision.NotOwner => this.ProblemWithCode(
            TeamProblemCodes.StaffDecisionNotOwner,
            "Only an owner of the site can decide which of a team's staff have access to it.",
            StatusCodes.Status403Forbidden),
        OwnerDecision.TeamTrusted => this.ProblemWithCode(
            TeamProblemCodes.StaffTeamTrusted,
            "This site trusts the whole team, so an owner does not decide about one staff member.",
            StatusCodes.Status409Conflict),
        _ => NotFound(),
    };

    /// <summary>
    /// The 403 for a history-clamped caller's edit, after which the member's direct reason gives
    /// <paramref name="directAfter"/>, that would leave a clamped member holding permissions
    /// that exempt it (<see cref="MemberScopeResolver.IsExemptFromHistoryClamp"/>), lifting the
    /// clamp sideways, or null when the caller may go on. See <see cref="HttpContextExtensions.CallerGrantCeiling"/>.
    /// </summary>
    private ObjectResult? ExemptionRefusal(TenantMemberRecord member, IEnumerable<string> directAfter, GrantCeiling ceiling) =>
        member.LimitTo24Hours
        && ceiling.HistoryClamped
        && MemberScopeResolver.IsExemptFromHistoryClamp(
            MemberPermissions.CountedFor(directAfter.Concat(member.PermissionsBesideDirect), member.SubjectKind))
        && !MemberScopeResolver.IsExemptFromHistoryClamp(member.EffectivePermissions())
            ? Problem(detail: HttpContextExtensions.HistoryCeilingDetail, statusCode: 403)
            : null;

    /// <summary>
    /// Whether the caller may change a member, by the refusal <paramref name="refusalOf"/> gives for what was read of
    /// them, kept as the answer. It is asked twice: on the member the action reads, so most refusals take no lock, and
    /// by the write on the member as they are under its locks, who may hold more by then.
    /// </summary>
    private sealed class ChangeJudge<TRead>(Func<TRead, ObjectResult?> refusalOf)
    {
        public ObjectResult? Refusal { get; private set; }

        public bool Allows(TRead read) => (Refusal = refusalOf(read)) is null;
    }

    /// <summary>
    /// True when the target membership belongs to the calling subject. Role and permission
    /// edits are routed away from the caller's own membership: a self-edit is the only way a
    /// grant decision can widen the granter's own ceiling within a request, and it is also the
    /// path by which a sole owner can strip their own administrative access. Removal is refused
    /// too: it signs the caller out of the tenant with no way back in, and it
    /// passes the last-owner check whenever another owner row exists, whether or not that owner can sign in.
    /// </summary>
    private bool IsCallersOwnMembership(Guid targetSubjectId)
        => HttpContext.GetSubjectId() is { } subjectId && targetSubjectId == subjectId;

    /// <summary>
    /// An unknown permission is malformed input; exceeding the ceiling is a refusal. Either way the
    /// description is what the granter reads.
    /// </summary>
    private ObjectResult GrantProblem(GrantCeilingViolation violation) =>
        violation.Code == GrantCeilingViolation.UnknownPermission
            ? this.BadRequestProblem(violation.Description)
            : Problem(detail: violation.Description, statusCode: 403);

    /// <summary>
    /// A foreign role id is malformed input; a role conferring more than the caller holds is a refusal.
    /// </summary>
    private ObjectResult RoleGrantProblem(RoleGrantRefusal refusal) =>
        refusal.Code == RoleGrantValidation.ForeignRole
            ? this.BadRequestProblem(refusal.Description)
            : Problem(detail: refusal.Description, statusCode: 403);

    /// <summary>
    /// Why <paramref name="member"/> may not be edited here, or null when it may be.
    /// </summary>
    /// <remarks>
    /// The device holder carries every API token on the tenant, and
    /// <c>MemberScopeMiddleware</c> intersects each token's scopes with this one membership. Editing
    /// it caps or clamps every uploader on the site at once, from a screen that shows one row and
    /// says nothing about the blast radius. Tokens are bounded individually, on the grant.
    /// </remarks>
    private static string? DeviceHolderDetail(TenantMemberRecord member) =>
        member is { IsSystemSubject: true, SubjectName: DeviceSubjectFilter.DeviceSubjectName }
            ? "This member holds the site's API tokens. Change what a token can do on the token itself."
            : null;
}

/// <summary>The problem codes pausing and resuming a member answer with, which the web app words itself.</summary>
public static class MemberPauseProblemCodes
{
    /// <summary>The member has access through a team, and the caller is not an owner.</summary>
    public const string OwnerOnly = "member_pause_owner_only";
}

/// <summary>The problem codes the member invite routes answer with, which the web app words itself.</summary>
public static class MemberInviteProblemCodes
{
    /// <summary>The caller's access to the tenant was removed or ended while the request ran.</summary>
    public const string MakerNotInForce = "member_invite_maker_not_in_force";
}

public class CreateMemberInviteRequest
{
    public List<Guid> RoleIds { get; set; } = [];
    public List<string>? DirectPermissions { get; set; }
    public string? Label { get; set; }
    public int ExpiresInDays { get; set; } = 7;
    public int? MaxUses { get; set; }
    public bool LimitTo24Hours { get; set; }

    /// <summary>When the membership the invite creates ends; none when omitted, unless the inviter's own access ends.</summary>
    public DateTimeOffset? AccessEndsAt { get; set; }
}

/// <summary>A change to a member. A part that is absent or null stays as it is.</summary>
public sealed record UpdateMemberRequest
{
    /// <summary>The member's whole role set after the change; empty for none.</summary>
    public List<Guid>? RoleIds { get; init; }

    /// <summary>The roles the editor saw, so that only what <see cref="RoleIds"/> adds to them or leaves out is changed.</summary>
    public List<Guid>? SeenRoleIds { get; init; }

    /// <summary>The member's whole set of direct permissions after the change; empty for none.</summary>
    public List<string>? DirectPermissions { get; init; }

    /// <summary>The direct permissions the editor saw, as <see cref="SeenRoleIds"/> for roles.</summary>
    public List<string>? SeenDirectPermissions { get; init; }

    public bool? LimitTo24Hours { get; init; }

    /// <summary>When the member's access ends. Null keeps the stored date; <see cref="ClearAccessEnd"/> clears it.</summary>
    public DateTimeOffset? AccessEndsAt { get; init; }

    /// <summary>Lets the member's access continue with no end date; not with <see cref="AccessEndsAt"/>.</summary>
    public bool ClearAccessEnd { get; init; }

    internal bool ChangesGrant => RoleIds is not null || DirectPermissions is not null;

    internal bool ChangesAccessEnd => ClearAccessEnd || AccessEndsAt is not null;
}

public record SetMemberRolesRequest(List<Guid> RoleIds);
public record SetMemberPermissionsRequest(List<string>? DirectPermissions);
public record SetMemberLimitTo24HoursRequest(bool LimitTo24Hours);

public sealed record SetTeamStaffRuleRequest
{
    /// <summary>Who decides which of the team's staff reach the site, a <see cref="TeamStaffRule"/> value.</summary>
    public required string StaffRule { get; init; }
}

/// <summary>Everything a team's access gives after an owner's edit. Each member but <see cref="Seen"/> must be sent; it is not a patch.</summary>
public sealed record EditTeamAccessRequest
{
    public required IReadOnlyList<Guid> RoleIds { get; init; }

    public required bool LimitTo24Hours { get; init; }

    /// <summary>When the access ends. Absent or null means the access does not end.</summary>
    public DateTimeOffset? AccessEndsAt { get; init; }

    /// <summary>What the editor saw, so that the edit changes only what differs from it. Omit to set the access whole.</summary>
    public SeenTeamAccess? Seen { get; init; }
}

/// <summary>What an editor saw of what a team's access gives.</summary>
public sealed record SeenTeamAccess
{
    public required IReadOnlyList<Guid> RoleIds { get; init; }

    public required bool LimitTo24Hours { get; init; }

    public DateTimeOffset? AccessEndsAt { get; init; }
}

/// <param name="AccessEndsAt">When the membership ends; null when it does not.</param>
public record SetMemberAccessEndRequest(DateTimeOffset? AccessEndsAt);
