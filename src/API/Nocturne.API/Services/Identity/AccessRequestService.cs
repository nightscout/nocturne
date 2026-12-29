using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;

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
    public async Task<IReadOnlyList<PendingAccessRequest>> ListPendingAsync(CancellationToken ct = default)
    {
        var pending = await subjects.ListPendingAccessRequestsAsync(ct);
        var sites = await SitesOfAsync(pending, ct);
        return pending.Select(s => new PendingAccessRequest(s, sites.GetValueOrDefault(s.Id))).ToList();
    }

    /// <inheritdoc />
    public async Task<(Guid? TenantId, ApproveAccessRequestOutcome? Refusal)> ResolveSiteAsync(
        Guid subjectId, Guid? chosenTenantId, CancellationToken ct = default) =>
        await subjects.GetAsync(subjectId, ct) is { ApprovalStatus: nameof(ApprovalStatus.Pending) } requester
            ? await ResolveSiteAsync(requester, chosenTenantId, ct)
            : (null, ApproveAccessRequestOutcome.NotFound);

    private async Task<(Guid? TenantId, ApproveAccessRequestOutcome? Refusal)> ResolveSiteAsync(
        SubjectRecord requester, Guid? chosenTenantId, CancellationToken ct)
    {
        if ((await SitesOfAsync([requester], ct)).GetValueOrDefault(requester.Id) is { } site)
            return chosenTenantId is { } named && named != site.Id
                ? (null, ApproveAccessRequestOutcome.SiteMismatch)
                : (site.Id, null);

        if (chosenTenantId is not { } chosen)
            return (null, ApproveAccessRequestOutcome.SiteRequired);

        return await tenants.GetAsync(chosen, ct) is { DeletionStartedAt: null }
            ? (chosen, null)
            : (null, ApproveAccessRequestOutcome.SiteNotFound);
    }

    /// <summary>The site each of <paramref name="requesters"/> asked to join, by subject; none for one whose site is not known or is gone.</summary>
    private async Task<Dictionary<Guid, TenantRecord>> SitesOfAsync(
        IReadOnlyCollection<SubjectRecord> requesters, CancellationToken ct)
    {
        var named = requesters
            .Where(r => r.AccessRequestTenantId is not null)
            .ToDictionary(r => r.Id, r => r.AccessRequestTenantId!.Value);
        foreach (var (subjectId, tenantId) in await FiledOnAsync(
            requesters.Where(r => r.AccessRequestTenantId is null).Select(r => r.Id).ToHashSet(), ct))
            named[subjectId] = tenantId;

        var existing = (await tenants.GetManyAsync(named.Values.Distinct().ToList(), ct))
            .Where(t => t.DeletionStartedAt is null)
            .ToDictionary(t => t.Id);
        return named.Where(n => existing.ContainsKey(n.Value)).ToDictionary(n => n.Key, n => existing[n.Value]);
    }

    /// <summary>The site of requests that name none. The rows are visible one site at a time, so each site is read.</summary>
    private async Task<Dictionary<Guid, Guid>> FiledOnAsync(HashSet<Guid> unnamed, CancellationToken ct)
    {
        var filed = new Dictionary<Guid, Guid>();
        if (unnamed.Count == 0)
            return filed;

        foreach (var tenantId in await tenants.ListIdsAsync(activeOnly: false, ct))
        {
            foreach (var request in await members.ListPendingRequestsAsync(tenantId, ct))
            {
                if (unnamed.Contains(request.SubjectId))
                    filed.TryAdd(request.SubjectId, tenantId);
            }
        }

        return filed;
    }

    /// <inheritdoc />
    public async Task<ApproveAccessRequestResult> ApproveAsync(
        Guid subjectId,
        Guid tenantId,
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

        if ((await ResolveSiteAsync(subject, tenantId, ct)).Refusal is { } refusal)
            return new ApproveAccessRequestResult(refusal);

        var roleGrant = await tenantRoleService.ValidateRoleGrantAsync(tenantId, roleIds, granterScopes, ct);
        if (!roleGrant.Ok)
            return new ApproveAccessRequestResult(ApproveAccessRequestOutcome.GrantRefused, roleGrant.Refusal);

        if (Scope.ValidateGrant(directPermissions, granterScopes) is { } violation)
            return new ApproveAccessRequestResult(
                ApproveAccessRequestOutcome.GrantRefused, new RoleGrantRefusal(violation.Code, violation.Description));

        if (accessEndsAt is not null
            && await members.FindRoleIdBySlugAsync(tenantId, RoleSeeds.Owner, ct) is { } ownerRole
            && roleIds.Contains(ownerRole))
            return new ApproveAccessRequestResult(ApproveAccessRequestOutcome.OwnerAccessEnds);

        if (limitTo24Hours
            && MemberScopeResolver.IsExemptFromHistoryClamp(
                (await tenantRoleService.GetRolePermissionsAsync(tenantId, roleIds, ct)).Concat(directPermissions ?? [])))
            return new ApproveAccessRequestResult(ApproveAccessRequestOutcome.ExemptFromHistoryClamp);

        DirectJoin join;
        try
        {
            join = await AccessRequestUsername.RetryAsync(() => directMembership.JoinAsync(
                tenantId, subjectId,
                async (writers, requester, token) =>
                {
                    // Judged before the locks were held. A caller with no membership of the site is read by nothing
                    // else under them, and a site whose deletion started takes the new membership with it.
                    if (decidedBySubjectId is { } decider
                        && !await writers.Unit.Context.Subjects.ActivePlatformAdmins().AnyAsync(s => s.Id == decider, token))
                        throw new RefusedCommitException<ApproveAccessRequestOutcome>(ApproveAccessRequestOutcome.ApproverNoLongerAdmin);
                    if (await new TenantRepository(writers.Unit).GetAsync(tenantId, token) is not { DeletionStartedAt: null })
                        throw new RefusedCommitException<ApproveAccessRequestOutcome>(ApproveAccessRequestOutcome.SiteNotFound);

                    if (requester.ApprovalStatus != nameof(ApprovalStatus.Pending))
                        throw new RefusedCommitException<ApproveAccessRequestOutcome>(
                            await writers.Members.IsDirectMemberAsync(tenantId, subjectId, time.GetUtcNow().UtcDateTime, token)
                                ? ApproveAccessRequestOutcome.AlreadyMember
                                : ApproveAccessRequestOutcome.NotFound);

                    var username = await AccessRequestUsername.ChooseAsync(writers.Members, tenantId, requester, token);
                    await writers.Accounts.UpdateAsync(
                        subjectId, SubjectEdit.AccessApproved with { Username = username }, token);
                    return new NewTenantMember(
                        tenantId, subjectId, roleIds, directPermissions, Username: username, LimitTo24Hours: limitTo24Hours,
                        AccessEndsAt: accessEndsAt) { How = MembershipJoinHow.Request, By = decidedBySubjectId };
                },
                async (writers, token) =>
                {
                    // A requester still pending has no decided request, so one is a decision made meanwhile.
                    if (await writers.Members.FindLatestRequestAsync(tenantId, subjectId, token) is { } request
                        && (request.Status != MembershipRequestRecord.Pending
                            || !await writers.Members.DecideRequestAsync(
                                tenantId, request.Id,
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
