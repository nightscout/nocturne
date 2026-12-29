using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Services.Identity;

/// <inheritdoc cref="IAccessRequestService"/>
public class AccessRequestService(
    ISubjectRepository subjects,
    ITenantMembershipRepository members,
    ITenantRepository tenants,
    ITenantRoleService tenantRoleService,
    TimeProvider time,
    ILogger<AccessRequestService> logger,
    DirectMembership directMembership) : IAccessRequestService
{
    /// <inheritdoc />
    public async Task<bool> IsMadeOnAsync(SubjectRecord requester, Guid tenantId, CancellationToken ct = default) =>
        requester.AccessRequestTenantId is { } madeOn
            ? madeOn == tenantId
            : await members.FindLatestRequestAsync(tenantId, requester.Id, ct) is not null
                || await InstanceStanding.IsOnlyTenantAsync(tenants, tenantId, ct);

    /// <inheritdoc />
    public async Task<ApproveAccessRequestResult> ApproveAsync(
        Guid subjectId,
        Guid? tenantId,
        List<Guid> roleIds,
        List<string>? directPermissions,
        bool limitTo24Hours,
        DateTime? accessEndsAt,
        IReadOnlyCollection<string> granterScopes,
        Guid? decidedBySubjectId,
        CallerStanding? caller,
        CancellationToken ct = default)
    {
        var subject = await subjects.GetAsync(subjectId, ct);
        if (subject is not { ApprovalStatus: nameof(ApprovalStatus.Pending) })
            return new ApproveAccessRequestResult(ApproveAccessRequestOutcome.NotFound);

        if (roleIds.Count == 0 && directPermissions is not { Count: > 0 })
            return new ApproveAccessRequestResult(ApproveAccessRequestOutcome.NothingGranted);

        if (tenantId is not { } tenant)
        {
            await subjects.UpdateAsync(subjectId, SubjectEdit.AccessApproved, ct);
            LogApproved(subjectId, roleIds.Count);
            return new ApproveAccessRequestResult(ApproveAccessRequestOutcome.Approved);
        }

        if (!await IsMadeOnAsync(subject, tenant, ct))
        {
            return new ApproveAccessRequestResult(
                subject.AccessRequestTenantId is null
                    ? ApproveAccessRequestOutcome.SiteUnknown
                    : ApproveAccessRequestOutcome.MadeElsewhere);
        }

        var roleGrant = await tenantRoleService.ValidateRoleGrantAsync(tenant, roleIds, granterScopes, ct);
        if (!roleGrant.Ok)
            return new ApproveAccessRequestResult(ApproveAccessRequestOutcome.GrantRefused, roleGrant.Refusal);

        if (Scope.ValidateGrant(directPermissions, granterScopes) is { } violation)
            return new ApproveAccessRequestResult(
                ApproveAccessRequestOutcome.GrantRefused, new RoleGrantRefusal(violation.Code, violation.Description));

        if (accessEndsAt is not null
            && await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Owner, ct) is { } ownerRole
            && roleIds.Contains(ownerRole))
            return new ApproveAccessRequestResult(ApproveAccessRequestOutcome.OwnerAccessEnds);

        if (limitTo24Hours
            && MemberScopeResolver.IsExemptFromHistoryClamp(
                (await tenantRoleService.GetRolePermissionsAsync(tenant, roleIds, ct)).Concat(directPermissions ?? [])))
            return new ApproveAccessRequestResult(ApproveAccessRequestOutcome.ExemptFromHistoryClamp);

        DirectJoin join;
        try
        {
            join = await AccessRequestUsername.RetryAsync(() => directMembership.JoinAsync(
                tenant, subjectId,
                async (writers, requester, token) =>
                {
                    if (requester.ApprovalStatus != nameof(ApprovalStatus.Pending))
                        throw new RefusedCommitException<ApproveAccessRequestOutcome>(
                            await writers.Members.IsDirectMemberAsync(tenant, subjectId, time.GetUtcNow().UtcDateTime, token)
                                ? ApproveAccessRequestOutcome.AlreadyMember
                                : ApproveAccessRequestOutcome.NotFound);

                    var username = await AccessRequestUsername.ChooseAsync(writers.Members, tenant, requester, token);
                    await writers.Accounts.UpdateAsync(
                        subjectId, SubjectEdit.AccessApproved with { Username = username }, token);
                    return new NewTenantMember(
                        tenant, subjectId, roleIds, directPermissions, Username: username, LimitTo24Hours: limitTo24Hours,
                        AccessEndsAt: accessEndsAt) { How = MembershipJoinHow.Request, By = decidedBySubjectId };
                },
                async (writers, token) =>
                {
                    // A requester still pending has no decided request, so one is a decision made meanwhile.
                    if (await writers.Members.FindLatestRequestAsync(tenant, subjectId, token) is { } request
                        && (request.Status != MembershipRequestRecord.Pending
                            || !await writers.Members.DecideRequestAsync(
                                tenant, request.Id,
                                new MembershipRequestDecision(MembershipRequestRecord.Approved, decidedBySubjectId, time.GetUtcNow().UtcDateTime, roleIds),
                                token)))
                        throw new RefusedCommitException<ApproveAccessRequestOutcome>(ApproveAccessRequestOutcome.NotFound);
                },
                caller,
                ct));
        }
        catch (RefusedCommitException<ApproveAccessRequestOutcome> refused)
        {
            return new ApproveAccessRequestResult(refused.Refusal);
        }

        if (join == DirectJoin.Joined)
            LogApproved(subjectId, roleIds.Count);

        return new ApproveAccessRequestResult(join switch
        {
            DirectJoin.Joined => ApproveAccessRequestOutcome.Approved,
            DirectJoin.AlreadyMember or DirectJoin.OwnAdmission => ApproveAccessRequestOutcome.AlreadyMember,
            DirectJoin.SubjectGone => ApproveAccessRequestOutcome.NotFound,
            _ => throw new ArgumentOutOfRangeException(nameof(join), join, null),
        });
    }

    private void LogApproved(Guid subjectId, int roleCount) =>
        logger.LogInformation(
            "Access request approved: subject {SubjectId} assigned {RoleCount} roles", subjectId, roleCount);
}
