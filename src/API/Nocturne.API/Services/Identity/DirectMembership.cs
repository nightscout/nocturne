using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Identity;

/// <summary>
/// Every change to a person's direct membership of a site: the join, the removal and the edit of what it gives. Also
/// the pause and the resume of a membership, direct or through a team.
/// A caller says who, where and what; this decides it on what is stored under the locks, commits it with the
/// person's team reasons brought into line, and then drops their cached sessions and recounts the site's
/// waiting staff.
/// </summary>
/// <remarks>
/// <para>
/// A change holds what <see cref="TenantMembershipRepository.LockOwnerChangeAsync"/> takes and then the
/// membership's lock, the order <c>MembershipLock</c> states, before it reads anything it decides on. A
/// member read before that may have been removed, let in again or given more since. So may the caller: their own
/// membership is read there too, and a change they no longer have the access for stops
/// (<see cref="TenantMembershipRepository.RequireCallerAsync"/>).
/// </para>
/// <para>
/// A refusal is thrown out of the commit (<see cref="RefusedCommitException{TRefusal}"/>), so it leaves
/// everything as it was, and drops and recounts nothing. The sessions and the recount follow the commit, and
/// <see cref="TeamStaffAnnouncer.RecountOwnerChangeAsync"/> logs a failure of its own, so a change that is
/// stored is never answered as one that failed.
/// </para>
/// </remarks>
public sealed class DirectMembership(
    INocturneDbContextFactory contexts,
    IAccountLinkRoute linkRoute,
    GrantRevocationService grantRevocation,
    TeamStaffAnnouncer teamStaff,
    TimeProvider time)
{
    /// <summary>
    /// Lets <paramref name="subjectId"/> in to <paramref name="tenantId"/> directly. A direct reason that has
    /// ended is replaced in the same commit, with nothing of what it gave.
    /// </summary>
    /// <param name="tenantId">The site they join.</param>
    /// <param name="subjectId">The member let in.</param>
    /// <param name="admit">
    /// Gives the membership to store, from the subject as read under the locks. It may stage writes of its own,
    /// and refuses the join by throwing a <see cref="RefusedCommitException{TRefusal}"/>, which reaches the caller.
    /// </param>
    /// <param name="record">
    /// What the caller stores with the join once it is staged, such as the use of an invite, or null. It refuses as
    /// <paramref name="admit"/> does.
    /// </param>
    /// <param name="caller">The member who lets them in; null when no member does, or when what they give was judged before, as an invite's is.</param>
    /// <param name="ct">Stops the join before it is committed.</param>
    /// <exception cref="CallerAccessLoweredException"><paramref name="caller"/> holds less than the join was judged on.</exception>
    /// <exception cref="PausedOwnerException">The person is paused, and the join gives them the owner role.</exception>
    /// <exception cref="DbUpdateException">
    /// The join could not be stored, a member username taken since it was chosen included
    /// (<see cref="AccessRequestUsername.RetryAsync"/>).
    /// </exception>
    public async Task<DirectJoin> JoinAsync(
        Guid tenantId,
        Guid subjectId,
        Func<DirectMembershipWriters, SubjectRecord, CancellationToken, Task<NewTenantMember>> admit,
        Func<DirectMembershipWriters, CancellationToken, Task>? record,
        CallerStanding? caller,
        CancellationToken ct)
    {
        try
        {
            await CommitAsync(tenantId, subjectId, caller, at: null, async (writers, now, token) =>
            {
                var subject = await writers.Accounts.GetAsync(subjectId, token)
                    ?? throw new RefusedCommitException<DirectJoin>(DirectJoin.SubjectGone);
                var member = await admit(writers, subject, token);

                // Read before the ended membership it is on may go: a person who joins again stays paused.
                if (await writers.Members.FindMemberAsync(tenantId, subjectId, token) is { Pause: { } pause })
                    member = member with { Pause = pause };

                var replaced = await ReplaceEndedAsync(writers, tenantId, subjectId, now, token)
                    ?? throw new RefusedCommitException<DirectJoin>(DirectJoin.AlreadyMember);

                if (member.By == subjectId
                    && await writers.Members.FindMemberAsync(tenantId, subjectId, token) is { DirectReason: null })
                    throw new RefusedCommitException<DirectJoin>(DirectJoin.OwnAdmission);

                if (!await writers.Members.AddDirectMemberAsync(member, now, token))
                    throw new RefusedCommitException<DirectJoin>(DirectJoin.AlreadyMember);

                if (record is not null)
                    await record(writers, token);
                return replaced;
            }, ct);
            return DirectJoin.Joined;
        }
        catch (RefusedCommitException<DirectJoin> refused)
        {
            return refused.Refusal;
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation() && !ex.IsMemberUsernameViolation())
        {
            return DirectJoin.AlreadyMember;
        }
    }

    /// <summary>
    /// Removes the direct reason <paramref name="subjectId"/> holds on <paramref name="tenantId"/> now, one they
    /// were given after the caller read them included, with what it leaves behind (<see cref="MembershipRemoval"/>).
    /// </summary>
    /// <remarks>
    /// <paramref name="allows"/> says whether the caller may remove the member as read under the locks; it is null when
    /// nothing about the member bounds the caller. <paramref name="caller"/> is the member who removes them; null for a
    /// caller held to no membership.
    /// </remarks>
    /// <inheritdoc cref="ITenantService.RemoveMemberAsync" path="/returns"/>
    public async Task<MemberRemovalResult> RemoveAsync(
        Guid tenantId, Guid subjectId, Func<TenantMemberRecord, bool>? allows, CallerStanding? caller, CancellationToken ct)
    {
        try
        {
            await CommitAsync(tenantId, subjectId, caller, at: null, async (writers, now, token) =>
            {
                // Already absent is the caller's desired end state, not a refusal.
                if (await writers.Members.FindMemberAsync(tenantId, subjectId, token) is not { } member)
                    throw new RefusedCommitException<MemberRemovalResult>(new MemberRemovalResult(true));

                // The Public subject serves the anonymous share viewer; its membership is the share's
                // storage, managed through the public access card rather than the member list.
                if (member.IsSystemSubject)
                    throw new RefusedCommitException<MemberRemovalResult>(
                        new MemberRemovalResult(false, "Cannot remove system subject memberships"));

                if (allows?.Invoke(member) == false)
                    throw new RefusedCommitException<MemberRemovalResult>(new MemberRemovalResult(false));

                var (outcome, lost) = await MembershipRemoval.StageAsync(
                    writers.Unit, writers.Members, grantRevocation, tenantId, member, MembershipEndHow.Removed, now, token);
                return outcome switch
                {
                    OwnerGuardedChange.Changed => lost,
                    OwnerGuardedChange.LastOwner => throw new RefusedCommitException<MemberRemovalResult>(
                        new MemberRemovalResult(false, TenantOwnerFilter.LastOwnerRefusal)),
                    OwnerGuardedChange.FromTeam => throw new RefusedCommitException<MemberRemovalResult>(
                        new MemberRemovalResult(false, MemberAccessFromTeam.Detail) { AccessFromTeam = true }),
                    _ => throw new InvalidOperationException($"Removing member {member.Id} under its locks gave {outcome}."),
                };
            }, ct);
            return new MemberRemovalResult(true);
        }
        catch (RefusedCommitException<MemberRemovalResult> refused)
        {
            return refused.Refusal;
        }
    }

    /// <inheritdoc cref="ITenantService.ChangeMemberAsync"/>
    /// <remarks>
    /// While a team keeps the membership, a direct reason given after the caller read the member is on the same
    /// id, so the change may act on that one. <paramref name="allows"/> judges the reason the locks hold still.
    /// </remarks>
    public async Task<OwnerGuardedChange> ChangeAsync(
        Guid tenantId, Guid memberId, MemberChange change, DateTime? at, Func<MemberChangeBasis, bool>? allows,
        CallerStanding? caller, CancellationToken ct)
    {
        // Only for the subject, which a membership never changes and which the locks are taken by.
        if (await new TenantMembershipRepository(contexts, linkRoute).GetMemberAsync(tenantId, memberId, ct) is not { SubjectId: var subjectId })
            return OwnerGuardedChange.NotFound;

        try
        {
            await CommitAsync(tenantId, subjectId, caller, at, async (writers, now, token) =>
            {
                var member = await writers.Members.GetMemberAsync(tenantId, memberId, token)
                    ?? throw new RefusedCommitException<OwnerGuardedChange>(OwnerGuardedChange.NotFound);
                if (member.DirectReason is not { } direct)
                    throw new RefusedCommitException<OwnerGuardedChange>(OwnerGuardedChange.FromTeam);

                if (allows is not null
                    && !allows(new MemberChangeBasis(
                        member,
                        await writers.Members.ListRolePermissionsAsync(tenantId, change.AddedRoleIds, token),
                        now,
                        await writers.Members.IsShareLinkOffAsync(member, token))))
                    throw new RefusedCommitException<OwnerGuardedChange>(OwnerGuardedChange.NotAllowed);

                // Already as asked is the caller's desired end state, not a refusal.
                return change.Beyond(direct) is { } left
                    ? await StageChangeAsync(writers, member, left, now, token)
                    : throw new RefusedCommitException<OwnerGuardedChange>(OwnerGuardedChange.Changed);
            }, ct);
            return OwnerGuardedChange.Changed;
        }
        catch (RefusedCommitException<OwnerGuardedChange> refused)
        {
            return refused.Refusal;
        }
    }

    /// <inheritdoc cref="ITenantService.SetMemberPausedAsync"/>
    public async Task<MemberPauseOutcome> SetPausedAsync(
        Guid tenantId, Guid memberId, bool paused, Func<TenantMemberRecord, bool>? allows, CallerStanding? caller,
        CancellationToken ct)
    {
        if (await new TenantMembershipRepository(contexts, linkRoute).GetMemberAsync(tenantId, memberId, ct) is not { SubjectId: var subjectId })
            return MemberPauseOutcome.NotFound;

        try
        {
            await CommitAsync(tenantId, subjectId, caller, at: null, async (writers, now, token) =>
            {
                var member = await writers.Members.GetMemberAsync(tenantId, memberId, token);
                if (await PauseRefusalAsync(writers, member, paused, allows, caller, now, token) is { } refusal)
                    throw new RefusedCommitException<MemberPauseOutcome>(refusal);

                await writers.Members.SetPauseAsync(
                    tenantId, memberId, paused ? new MembershipPause(now, caller?.SubjectId) : null, now, token);
                // Their guest links stop and work again with the membership, so no cached answer about one may stand.
                return await new OAuthGrantRepository(writers.Unit).GetLiveGuestLinksCreatedByAsync(subjectId, now, token);
            }, ct);
            return MemberPauseOutcome.Done;
        }
        catch (RefusedCommitException<MemberPauseOutcome> refused)
        {
            return refused.Refusal;
        }
    }

    /// <summary>
    /// Why <paramref name="member"/>, read under the locks, is not paused or resumed, null to go on. Already as asked is
    /// the caller's desired end state, <see cref="MemberPauseOutcome.Done"/>, but only for a caller who may ask.
    /// </summary>
    private static async Task<MemberPauseOutcome?> PauseRefusalAsync(
        DirectMembershipWriters writers, TenantMemberRecord? member, bool paused, Func<TenantMemberRecord, bool>? allows,
        CallerStanding? caller, DateTime now, CancellationToken ct)
    {
        if (member is null)
            return MemberPauseOutcome.NotFound;
        if (member.IsSystemSubject)
            return MemberPauseOutcome.SystemSubject;
        if (paused && member.IsOwner)
            return MemberPauseOutcome.Owner;
        if (allows?.Invoke(member) == false)
            return MemberPauseOutcome.NotAllowed;
        if (member.IsOfTeam && caller is not null
            && !await TeamRepository.IsDirectOwnerAsync(writers.Unit, member.TenantId, caller.SubjectId, now, ct))
            return MemberPauseOutcome.OwnerOnly;
        return member.Pause is not null == paused ? MemberPauseOutcome.Done : null;
    }

    /// <summary>Stages each part of <paramref name="change"/> and returns the grants a new end date capped.</summary>
    /// <remarks>
    /// The role and the end date writers each refuse an owner whose access ends, on what is staged before them. An
    /// end is cleared before the roles change and set after they have, so they judge the member the whole change leaves.
    /// </remarks>
    private async Task<IReadOnlyList<OAuthGrantRecord>> StageChangeAsync(
        DirectMembershipWriters writers, TenantMemberRecord member, MemberChange change, DateTime now, CancellationToken ct)
    {
        var (tenantId, memberId) = (member.TenantId, member.Id);
        if (change.AccessEnd is { EndsAt: null })
            await StageAccessEndAsync(writers, member, null, now, ct);

        if (change.RemovedRoleIds.Count > 0 || change.AddedRoleIds.Count > 0)
        {
            RefuseUnlessChanged(await writers.Members.ReplaceRolesUnlessLastOwnerAsync(
                tenantId, memberId, change.RemovedRoleIds, change.AddedRoleIds, now, ct));
        }

        if (change.DirectPermissions is { } permissions
            && await writers.Members.EditDirectPermissionsAsync(tenantId, memberId, permissions.Read, permissions.Wanted, now, ct)
                is var edited and not DirectPermissionEditOutcome.Changed)
            throw new InvalidOperationException($"Changing the permissions of member {memberId} under its locks gave {edited}.");

        if (change.LimitTo24Hours is { } limit && !await writers.Members.SetLimitTo24HoursAsync(tenantId, memberId, limit, now, ct))
            throw new InvalidOperationException($"Member {memberId} was not found under its locks.");

        return change.AccessEnd is { EndsAt: { } end } ? await StageAccessEndAsync(writers, member, end, now, ct) : [];
    }

    private async Task<IReadOnlyList<OAuthGrantRecord>> StageAccessEndAsync(
        DirectMembershipWriters writers, TenantMemberRecord member, DateTime? accessEndsAt, DateTime now, CancellationToken ct)
    {
        var change = await writers.Members.SetAccessEndUnlessOwnerAsync(member.TenantId, member.Id, accessEndsAt, now, ct);
        RefuseUnlessChanged(change.Outcome);
        if (change.AccessEndLoweredTo is not { } end)
            return [];

        var cap = await MemberCreations.CapAsync(writers.Unit, member.SubjectId, end, now, ct);
        grantRevocation.StageRouteEviction(cap.RouteHashes);
        return cap.Grants;
    }

    private static void RefuseUnlessChanged(OwnerGuardedChange outcome)
    {
        if (outcome != OwnerGuardedChange.Changed)
            throw new RefusedCommitException<OwnerGuardedChange>(outcome);
    }

    /// <summary>
    /// The protocol the class remarks state, around <paramref name="change"/>, which stages the change and returns the
    /// grants it revoked or capped, or throws its refusal.
    /// </summary>
    /// <remarks>
    /// <paramref name="caller"/> is the member the change is made for; null when it reads none. <paramref name="at"/> is the
    /// instant the change is made at; the clock's, read under the locks, when null.
    /// </remarks>
    private async Task CommitAsync(
        Guid tenantId,
        Guid subjectId,
        CallerStanding? caller,
        DateTime? at,
        Func<DirectMembershipWriters, DateTime, CancellationToken, Task<IReadOnlyList<OAuthGrantRecord>>> change,
        CancellationToken ct)
    {
        await using var unit = await DbUnitOfWork.OpenForTenantAsync(contexts, tenantId, ct);
        var writers = new DirectMembershipWriters(
            unit, new TenantMembershipRepository(unit, linkRoute), new SubjectRepository(unit, linkRoute, time));
        var lost = await unit.CommitAsync<IReadOnlyList<OAuthGrantRecord>>(async token =>
        {
            await TenantMembershipRepository.LockOwnerChangeAsync(unit, tenantId, subjectId, token);
            await unit.LockMembershipAsync(tenantId, subjectId, token);
            await TenantMembershipRepository.RequireCallerAsync(unit, tenantId, caller, token);
            var now = at ?? time.GetUtcNow().UtcDateTime;

            var changed = await change(writers, now, token);
            await unit.Context.SaveChangesAsync(token);
            return [.. changed, .. await TeamReasonWrites.SyncOwnerChangeAsync(unit, grantRevocation, tenantId, subjectId, now, token)];
        }, ct: ct);

        grantRevocation.EvictSessions(lost);
        await teamStaff.RecountOwnerChangeAsync(tenantId, subjectId);
    }

    /// <summary>
    /// Removes <paramref name="subjectId"/>'s direct reason on <paramref name="tenantId"/> when it has
    /// ended at <paramref name="now"/>, so the one that replaces it can be added in the same
    /// commit without meeting the old one. Returns the grants it revoked, none when there was no direct
    /// reason, and null when the subject holds one that has not ended.
    /// </summary>
    /// <remarks>
    /// What the person made lives as long as their access as a whole. While another reason is in
    /// force, their access never stopped, so only the reason and its audit rows go; otherwise the whole
    /// of <see cref="MembershipRemoval.StageAsync"/> runs.
    /// </remarks>
    private async Task<IReadOnlyList<OAuthGrantRecord>?> ReplaceEndedAsync(
        DirectMembershipWriters writers, Guid tenantId, Guid subjectId, DateTime now, CancellationToken ct)
    {
        if (await writers.Members.FindMemberAsync(tenantId, subjectId, ct) is not { DirectReason: { } direct } existing)
            return [];
        if (!MembershipLiveness.HasEnded(direct.AccessEndsAt, now))
            return null;

        if (existing.HeldReasons.Any(r => r.Kind != MembershipReasonKind.Direct && !MembershipLiveness.HasEnded(r.AccessEndsAt, now)))
        {
            if ((await writers.Members.RemoveMemberUnlessLastOwnerAsync(tenantId, existing.Id, MembershipEndHow.Replaced, now, ct)).Outcome
                != OwnerGuardedChange.Changed)
                return null;
            await writers.Unit.Context.SaveChangesAsync(ct);
            return [];
        }

        var (outcome, grants) = await MembershipRemoval.StageAsync(
            writers.Unit, writers.Members, grantRevocation, tenantId, existing, MembershipEndHow.Replaced, now, ct);
        return outcome == OwnerGuardedChange.Changed ? grants : null;
    }
}

/// <summary>What a caller of <see cref="DirectMembership.JoinAsync"/> reads and stages on inside its commit.</summary>
public sealed record DirectMembershipWriters(DbUnitOfWork Unit, TenantMembershipRepository Members, SubjectRepository Accounts);

/// <summary>What <see cref="DirectMembership.JoinAsync"/> did.</summary>
public enum DirectJoin
{
    Joined,

    /// <summary>The subject holds a direct reason that has not ended.</summary>
    AlreadyMember,

    /// <summary>There is no such subject; their account may have been deleted since the caller read it.</summary>
    SubjectGone,

    /// <summary>The subject would let themselves in directly beside the access a team gives them.</summary>
    OwnAdmission,
}
