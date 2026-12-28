using Nocturne.API.Extensions;
using Nocturne.API.Services.Auth;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Services.Identity;

/// <summary>
/// Manages tenant membership invite links: creates JWT-signed invite tokens,
/// validates them on claim, and enforces single-use expiry via the database.
/// </summary>
/// <seealso cref="IMemberInviteService"/>
public class MemberInviteService : IMemberInviteService
{
    /// <summary>Longest lifetime an invite token may be minted with.</summary>
    private const int MaxExpiresInDays = 90;

    private static readonly AcceptMemberInviteResult Revoked =
        new(false, "revoked", "This invite has been revoked.");

    private static readonly AcceptMemberInviteResult Exhausted =
        new(false, "exhausted", "This invite has reached its maximum uses.");

    private static readonly AcceptMemberInviteResult AlreadyMember =
        new(false, "already_member", "You are already a member of this tenant.");

    private static readonly AcceptMemberInviteResult UsernameTaken =
        new(false, AcceptMemberInviteResult.UsernameTakenCode, UsernameRules.TakenMessage);

    private static readonly AcceptMemberInviteResult OwnInvite =
        new(false, SelfAdmission.OwnInviteCode, SelfAdmission.OwnInviteDetail);

    private static readonly AcceptMemberInviteResult AccessEnded =
        new(false, "access_ended", "The access this invite gives has already ended.");

    private static readonly AcceptMemberInviteResult MakerMayNotGive =
        new(false, IMemberInviteService.MakerMayNotGiveCode, IMemberInviteService.MakerMayNotGiveDetail);

    private static readonly AcceptMemberInviteResult RemovedSince =
        new(false, IMemberInviteService.RemovedSinceCode, IMemberInviteService.RemovedSinceDetail);

    private static readonly AcceptMemberInviteResult AccepterGone =
        new(false, "not_found", "Your account no longer exists.");

    private static readonly AcceptMemberInviteResult AccepterPaused =
        new(false, PausedOwnerException.Code, "Your access to this site is paused.");

    private readonly ITenantMembershipRepository _members;
    private readonly IMemberInviteRepository _invites;
    private readonly ISubjectRepository _subjects;
    private readonly IJwtService _jwtService;
    private readonly ITenantRoleService _tenantRoleService;
    private readonly TimeProvider _time;
    private readonly DirectMembership _directMembership;

    /// <param name="members">For the roles and memberships an invite names.</param>
    /// <param name="invites">The stored invites.</param>
    /// <param name="subjects">For the name of the member who minted an invite.</param>
    /// <param name="jwtService">Generates the invite token.</param>
    /// <param name="tenantRoleService">For checking that the granter may grant the roles an invite names.</param>
    /// <param name="timeProvider">The clock for an invite's creation, expiry and revocation.</param>
    /// <param name="directMembership">Lets in whoever accepts an invite.</param>
    public MemberInviteService(
        ITenantMembershipRepository members,
        IMemberInviteRepository invites,
        ISubjectRepository subjects,
        IJwtService jwtService,
        ITenantRoleService tenantRoleService,
        TimeProvider timeProvider,
        DirectMembership directMembership)
    {
        _members = members ?? throw new ArgumentNullException(nameof(members));
        _invites = invites ?? throw new ArgumentNullException(nameof(invites));
        _subjects = subjects ?? throw new ArgumentNullException(nameof(subjects));
        _jwtService = jwtService;
        _tenantRoleService = tenantRoleService;
        _time = timeProvider;
        _directMembership = directMembership ?? throw new ArgumentNullException(nameof(directMembership));
    }

    /// <inheritdoc cref="IMemberInviteService.CreateInviteAsync"/>
    public async Task<MemberInviteOutcome> CreateInviteAsync(
        Guid tenantId,
        Guid createdBySubjectId,
        IEnumerable<string> granterPermissions,
        List<Guid> roleIds,
        DateTime? accessEndsAt,
        string baseUrl,
        CallerStanding? maker,
        List<string>? directPermissions = null,
        string? label = null,
        int expiresInDays = 7,
        int? maxUses = null,
        bool limitTo24Hours = false)
    {
        if (roleIds.Count == 0 && (directPermissions == null || directPermissions.Count == 0))
            throw new InputRefusedException("At least one role or direct permission is required.");

        // The token is a bearer credential for tenant membership, so its lifetime is bounded
        // rather than taken from the caller.
        if (expiresInDays is < 1 or > MaxExpiresInDays)
            throw new InputRefusedException($"Expiry must be between 1 and {MaxExpiresInDays} days.");

        var granter = granterPermissions as IReadOnlyCollection<string> ?? granterPermissions.ToList();

        var directViolation = Scope.ValidateGrant(directPermissions, granter);
        if (directViolation != null)
            throw new InputRefusedException(directViolation.Description);

        var roleGrant = await _tenantRoleService.ValidateRoleGrantAsync(tenantId, roleIds, granter);
        if (!roleGrant.Ok)
            throw new InputRefusedException(roleGrant.Refusal.Description);

        // Generate token
        var token = _jwtService.GenerateRefreshToken();
        var tokenHash = HashUtils.Sha256Hex(token);

        var now = _time.GetUtcNow().UtcDateTime;
        var expiresAt = now.AddDays(expiresInDays);
        var created = await _invites.CreateAsync(
            new NewMemberInvite(
                tenantId,
                createdBySubjectId,
                tokenHash,
                roleIds,
                directPermissions,
                label,
                limitTo24Hours,
                expiresAt,
                maxUses,
                now,
                accessEndsAt),
            maker,
            CancellationToken.None);
        if (created.Refusal == MemberInviteCreationRefusal.OwnerAccessEnds)
            throw new InputRefusedException(AccessEndRequest.OwnerDetail);
        if (created.Id is not { } inviteId)
            return new MemberInviteOutcome(null, created.Refusal);

        var inviteUrl =
            $"{baseUrl.TrimEnd('/')}{IMemberInviteService.JoinPath}?{IMemberInviteService.TokenQueryParameter}={token}";

        var createdBy = (await _subjects.GetManyAsync([createdBySubjectId], CancellationToken.None)).SingleOrDefault();

        var made = new MemberInviteResult(
            inviteId,
            token,
            inviteUrl,
            expiresAt,
            createdBy?.Name ?? "");
        return new MemberInviteOutcome(made, Refusal: null);
    }

    /// <inheritdoc />
    public async Task<MemberInviteInfo?> GetInviteByTokenAsync(string token, Guid tenantId)
    {
        if (string.IsNullOrEmpty(token))
            return null;

        var tokenHash = HashUtils.Sha256Hex(token);

        var invite = await _invites.FindByTokenHashAsync(tokenHash, tenantId, CancellationToken.None);

        if (invite == null)
            return null;

        var now = _time.GetUtcNow().UtcDateTime;
        return MapToInfo(
            invite,
            now,
            await LoadRolesAsync(tenantId, invite.RoleIds),
            await _members.IsMemberAsync(tenantId, invite.CreatedBySubjectId, now, CancellationToken.None),
            await ReadMakerAsync(tenantId, invite.CreatedBySubjectId, now));
    }

    /// <inheritdoc />
    public Task<bool> WasRemovedSinceAsync(MemberInviteInfo invite, Guid subjectId) =>
        _invites.WasRemovedSinceAsync(invite.TenantId, subjectId, invite.CreatedAt, CancellationToken.None);

    /// <inheritdoc />
    public Task<AcceptMemberInviteResult> AcceptInviteAsync(string token, Guid acceptingSubjectId, Guid tenantId) =>
        AcceptAsync(token, acceptingSubjectId, tenantId, username: null);

    /// <inheritdoc />
    public Task<AcceptMemberInviteResult> AcceptEnrolmentAsync(
        string token, Guid acceptingSubjectId, Guid tenantId, string username) =>
        AcceptAsync(token, acceptingSubjectId, tenantId, username);

    private async Task<AcceptMemberInviteResult> AcceptAsync(
        string token, Guid acceptingSubjectId, Guid tenantId, string? username)
    {
        if (string.IsNullOrEmpty(token))
            return new AcceptMemberInviteResult(false, "invalid_token", "Invite token is required.");

        var tokenHash = HashUtils.Sha256Hex(token);

        // Bounded by the tenant the request resolved to, not by the one the token names. The token
        // is the only thing authorizing the join, so a token minted for another tenant must read as
        // unknown here rather than as an invite that happens to point elsewhere.
        var invite = await _invites.FindByTokenHashAsync(tokenHash, tenantId, CancellationToken.None);

        if (invite == null)
            return new AcceptMemberInviteResult(false, "invalid_token", "Invite not found or has been revoked.");

        var now = _time.GetUtcNow().UtcDateTime;
        if (invite.IsExpiredAt(now))
            return new AcceptMemberInviteResult(false, "expired", "This invite has expired.");

        if (invite.IsRevoked
            || !await _members.IsMemberAsync(invite.TenantId, invite.CreatedBySubjectId, now, CancellationToken.None))
            return Revoked;

        if (invite.IsExhausted)
            return Exhausted;

        if (await _members.IsDirectMemberAsync(invite.TenantId, acceptingSubjectId, now, CancellationToken.None))
            return AlreadyMember;

        if (invite.AccessEndsAt is { } accessEndsAt && MembershipLiveness.HasEnded(accessEndsAt, now))
            return AccessEnded;

        if (username is not null && await _members.MemberHoldsUsernameAsync(invite.TenantId, username, CancellationToken.None))
            return UsernameTaken;

        // Filter out deleted roles from the invite
        var validRoles = (await LoadRolesAsync(invite.TenantId, invite.RoleIds)).Values;
        var validRoleIds = validRoles.Select(r => r.Id).ToList();

        if (validRoleIds.Count == 0 && (invite.DirectPermissions == null || invite.DirectPermissions.Count == 0))
            return new AcceptMemberInviteResult(false, "no_permissions", "All roles from this invite have been deleted and no direct permissions are assigned.");

        var given = PermissionsGiven(validRoles, invite);
        var maker = await ReadMakerAsync(invite.TenantId, invite.CreatedBySubjectId, now);
        if (!maker.MayGive(given))
            return MakerRefusal(maker.IsMember);

        // The checks above read earlier in the request; the claim decides, see
        // IMemberInviteRepository.TryClaimUseAsync. It shares the membership's transaction, so a
        // membership that fails to save gives the use back.
        DirectJoin join;
        try
        {
            join = await _directMembership.JoinAsync(
                invite.TenantId, acceptingSubjectId,
                async (writers, _, token) =>
                {
                    if (await new MemberInviteRepository(writers.Unit).WasRemovedSinceAsync(
                            invite.TenantId, acceptingSubjectId, invite.CreatedAt, token))
                        throw new RefusedCommitException<AcceptMemberInviteResult>(RemovedSince);

                    return new NewTenantMember(
                        invite.TenantId,
                        acceptingSubjectId,
                        validRoleIds,
                        invite.DirectPermissions?.ToList(),
                        invite.Label,
                        username,
                        LimitTo24Hours: maker.Limits(invite),
                        CreatedFromInviteId: invite.Id,
                        MadeBy: MembershipMadeBy.Member,
                        AccessEndsAt: maker.EndOf(invite)) { How = MembershipJoinHow.Invite, By = invite.CreatedBySubjectId };
                },
                async (writers, token) =>
                {
                    var claim = await new MemberInviteRepository(writers.Unit).TryClaimUseAsync(invite.Id, now, token);
                    if (claim != MemberInviteClaim.Claimed)
                        throw new RefusedCommitException<AcceptMemberInviteResult>(
                            claim == MemberInviteClaim.Exhausted ? Exhausted : Revoked);
                },
                caller: maker.Standing(invite, given, _time),
                CancellationToken.None);
        }
        catch (CallerAccessLoweredException lowered)
        {
            return MakerRefusal(lowered.StillMember);
        }
        catch (RefusedCommitException<AcceptMemberInviteResult> refused)
        {
            return refused.Refusal;
        }
        catch (DbUpdateException ex) when (ex.IsMemberUsernameViolation())
        {
            return UsernameTaken;
        }
        catch (PausedOwnerException)
        {
            return AccepterPaused;
        }

        switch (join)
        {
            case DirectJoin.Joined:
                break;
            case DirectJoin.AlreadyMember:
                return AlreadyMember;
            case DirectJoin.SubjectGone:
                return AccepterGone;
            case DirectJoin.OwnAdmission:
                return OwnInvite;
            default:
                throw new ArgumentOutOfRangeException(nameof(join), join, null);
        }

        var member = await _members.FindMemberAsync(invite.TenantId, acceptingSubjectId, CancellationToken.None)
            ?? throw new InvalidOperationException($"Subject {acceptingSubjectId} did not become a member of tenant {invite.TenantId}.");

        return new AcceptMemberInviteResult(true, MembershipId: member.Id);

        AcceptMemberInviteResult MakerRefusal(bool isMember) =>
            !isMember ? Revoked
            : invite.CreatedBySubjectId == acceptingSubjectId ? OwnInvite
            : MakerMayNotGive;
    }

    /// <inheritdoc />
    public async Task<List<MemberInviteInfo>> GetInvitesForTenantAsync(Guid tenantId)
    {
        var invites = await _invites.GetForTenantAsync(tenantId, CancellationToken.None);

        var roles = await LoadRolesAsync(tenantId, invites.SelectMany(i => i.RoleIds).Distinct().ToList());
        var now = _time.GetUtcNow().UtcDateTime;
        var makersInForce = await _invites.GetMakersInForceAsync(tenantId, now, CancellationToken.None);

        var makers = new Dictionary<Guid, InviteMaker>();
        foreach (var maker in invites.Select(i => i.CreatedBySubjectId).Distinct())
            makers[maker] = await ReadMakerAsync(tenantId, maker, now);

        return invites
            .Select(i => MapToInfo(
                i, now, roles, makersInForce.Contains(i.CreatedBySubjectId), makers[i.CreatedBySubjectId]))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<bool> RevokeInviteAsync(Guid inviteId, Guid tenantId) =>
        await _invites.RevokeAsync(inviteId, tenantId, _time.GetUtcNow().UtcDateTime, CancellationToken.None)
            != MemberInviteRevocation.NotFound;

    private async Task<InviteMaker> ReadMakerAsync(Guid tenantId, Guid makerSubjectId, DateTime now) =>
        InviteMaker.Of(await _members.ReadSubjectMembershipAsync(makerSubjectId, tenantId, now, CancellationToken.None));

    private static List<string> PermissionsGiven(IEnumerable<TenantRoleRecord> roles, MemberInviteRecord invite) =>
        roles.SelectMany(r => r.Permissions).Union(invite.DirectPermissions ?? []).ToList();

    private async Task<Dictionary<Guid, TenantRoleRecord>> LoadRolesAsync(Guid tenantId, IReadOnlyList<Guid> roleIds)
    {
        if (roleIds.Count == 0)
            return [];

        return (await _members.ListRolesAsync(tenantId, CancellationToken.None))
            .Where(r => roleIds.Contains(r.Id))
            .ToDictionary(r => r.Id);
    }

    private static MemberInviteInfo MapToInfo(
        MemberInviteRecord invite, DateTime now, IReadOnlyDictionary<Guid, TenantRoleRecord> roles, bool makerInForce,
        InviteMaker maker)
    {
        // A deleted role grants nothing on acceptance, so it is not described either.
        var grantedRoles = invite.RoleIds
            .Where(roles.ContainsKey)
            .Select(id => roles[id])
            .ToList();

        var permissions = PermissionsGiven(grantedRoles, invite);
        var makerMayNotGive = invite.IsValidAt(now) && makerInForce && !maker.MayGive(permissions);

        return new MemberInviteInfo(
            invite.Id,
            invite.TenantId,
            invite.TenantDisplayName ?? "",
            invite.CreatedByName ?? "",
            [.. invite.RoleIds],
            invite.DirectPermissions?.ToList(),
            invite.Label,
            maker.Limits(invite),
            invite.ExpiresAt,
            invite.MaxUses,
            invite.UseCount,
            invite.IsValidAt(now) && makerInForce && !makerMayNotGive,
            invite.IsExpiredAt(now),
            invite.IsRevoked || !makerInForce,
            invite.CreatedAt,
            invite.Uses
                .Select(u => new InviteUsageInfo(u.SubjectId, u.SubjectName, u.JoinedAt))
                .ToList(),
            grantedRoles.Select(r => r.Name).ToList(),
            permissions,
            maker.EndOf(invite))
        {
            MakerMayNotGive = makerMayNotGive,
        };
    }
}
