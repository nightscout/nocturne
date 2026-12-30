using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// A team's access to sites: the links a manager makes, the access an owner of a site approves, and
/// the site's own list and stop. The team side reads as the platform; the site side reads pinned to
/// the site, whose <c>tenant_pin</c> policy holds it to that site's rows even if its query did not.
/// </summary>
public partial class TeamRepository
{
    /// <inheritdoc/>
    public virtual Task<Guid?> CreateAccessLinkAsync(
        Guid teamId, Guid callerSubjectId, NewTeamAccessLink link, CancellationToken ct) =>
        AsManagerAsync<Guid?>(teamId, callerSubjectId, null, async (db, token) =>
        {
            var entity = new TeamAccessLinkEntity
            {
                Id = Guid.CreateVersion7(),
                TeamId = teamId,
                CreatedBySubjectId = callerSubjectId,
                TokenHash = link.TokenHash,
                Label = link.Label,
                ExpiresAt = link.ExpiresAt,
                MaxUses = link.MaxUses,
                SuggestedRoleSlug = link.Suggestion.RoleSlug,
                SuggestedLimitTo24Hours = link.Suggestion.LimitTo24Hours,
                SuggestedAccessEndsAt = link.Suggestion.AccessEndsAt,
            };
            db.TeamAccessLinks.Add(entity);
            TeamAudit.StageAccessLinkCreated(db, teamId, entity.Id);
            await db.SaveChangesAsync(token);
            return entity.Id;
        }, ct);

    /// <inheritdoc/>
    public virtual Task<bool> RevokeAccessLinkAsync(
        Guid teamId, Guid callerSubjectId, Guid linkId, DateTime now, CancellationToken ct) =>
        RevokeLinkAsync(teamId, callerSubjectId, linkId, now, db => db.TeamAccessLinks, TeamAudit.StageAccessLinkRevoked, ct);

    /// <inheritdoc/>
    public virtual async Task<TeamAccessLinkInfo?> GetAccessLinkInfoAsync(string tokenHash, DateTime now, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var link = await db.TeamAccessLinks.AsNoTracking()
            .Where(l => l.TokenHash == tokenHash)
            .Select(l => new { Link = l, TeamName = l.Team!.Name, CreatedByName = l.CreatedBy!.Name })
            .FirstOrDefaultAsync(ct);
        if (link is null)
            return null;

        return new TeamAccessLinkInfo(
            link.Link.Id,
            link.Link.TeamId,
            link.TeamName,
            link.CreatedByName,
            SuggestionOf(link.Link),
            link.Link.ExpiresAt,
            await AccessLinkRefusalAsync(db, link.Link, now, ct));
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlySet<Guid>> ListSitesWithAccessAsync(
        Guid teamId, IReadOnlyCollection<Guid> tenantIds, CancellationToken ct)
    {
        if (tenantIds.Count == 0)
            return new HashSet<Guid>();

        await using var db = await contexts.CreatePlatformAsync(ct);
        var ids = tenantIds.ToList();
        return (await db.TeamTenantAccess.AsNoTracking()
            .Where(a => a.TeamId == teamId && ids.Contains(a.TenantId))
            .Select(a => a.TenantId)
            .ToListAsync(ct)).ToHashSet();
    }

    /// <summary>
    /// Gives the link's team access to <see cref="TeamAccessGrant.TenantId"/> and takes one use of the
    /// link, as <paramref name="approver"/>, on <paramref name="unit"/>, which must not be pinned to a
    /// tenant, and saves it. Returns with it the team reasons the team's staff now hold at the site
    /// (<see cref="TeamReasonChanges.SyncAsync"/>), none when it is refused.
    /// </summary>
    /// <remarks>
    /// Everything is decided under the site's owners lock, the team's manager lock and the site's team
    /// access lock, from what those locks hold still: the link, the approver's live membership of the
    /// site (an owner, and what its direct reason gives: the scopes it resolves to on the credential, its
    /// end and its 24-hour limit, never what a team reason beside it gives), and the chosen roles. Refused,
    /// taking no use and writing nothing, on any <see cref="TeamAccessRefusal"/>. Before those locks it
    /// locks the rows of the approver and of the team's staff (<see cref="MembershipLock"/>). Null, writing
    /// nothing, when a staff member joined between the two: the caller runs it again.
    /// </remarks>
    public static async Task<(TeamAccessApproval Approval, TeamReasonChanges? Changes)?> LockAccessApprovalAsync(
        DbUnitOfWork unit, string tokenHash, TeamAccessApproverCredential approver, TeamAccessGrant grant, DateTime now,
        CancellationToken ct)
    {
        var db = unit.Context;
        var teamId = await db.TeamAccessLinks.AsNoTracking()
            .Where(l => l.TokenHash == tokenHash)
            .Select(l => (Guid?)l.TeamId)
            .FirstOrDefaultAsync(ct);
        if (teamId is not { } id)
            return (Refused(TeamAccessRefusal.NotFound), null);

        if (await LockTeamAtSiteAsync(db, grant.TenantId, id, [approver.SubjectId], ct) is not { } staffSubjects)
            return null;

        var link = await db.TeamAccessLinks.FirstOrDefaultAsync(l => l.TokenHash == tokenHash, ct);
        if (link is null)
            return (Refused(TeamAccessRefusal.NotFound), null);
        if (await AccessLinkRefusalAsync(db, link, now, ct) is { } refusal)
            return (Refused(refusal), null);

        if (await DirectOwnerAsync(db, grant.TenantId, approver.SubjectId, now, ct) is not (OwnerDecision.Decided, { } direct))
            return (Refused(TeamAccessRefusal.NotOwner), null);

        if (await db.TeamTenantAccess.AnyAsync(a => a.TeamId == id && a.TenantId == grant.TenantId, ct))
            return (Refused(TeamAccessRefusal.AlreadyGiven), null);

        var (roles, limited, rolesRefused) = await OwnerRolesAsync(db, grant.TenantId, grant.RoleIds, direct, approver, ct);
        if (rolesRefused is { } refused)
            return (Refused(refused), null);
        var suggested = RoleSeeds.Permissions[link.SuggestedRoleSlug];
        if (roles.Any(r => Scope.ValidateGrant(r.Permissions, suggested) is not null))
            return (Refused(TeamAccessRefusal.RoleWiderThanLink), null);
        if (TeamAccessRules.Refusal(SuggestionOf(link), limited, direct.AccessEndsAt, grant, now) is { } narrowing)
            return (Refused(narrowing), null);

        link.UseCount++;
        var teamName = await db.Teams.Where(t => t.Id == id).Select(t => t.Name).FirstAsync(ct);
        var access = await StageAccessAsync(
            db, id, teamName, grant, roles.Select(r => (r.Id, r.Slug)).ToList(), approver.SubjectId, link.Id, ct);
        await db.SaveChangesAsync(ct);
        return (new TeamAccessApproval(access.Id, null), (await TeamReasonChanges.SyncAsync(
            unit, staffSubjects.Select(subjectId => (grant.TenantId, subjectId)), now, ct)).WithStaffNotices(id, [grant.TenantId]));
    }

    /// <summary>
    /// Stages the team's access to <see cref="TeamAccessGrant.TenantId"/> as <paramref name="grant"/> gives it, with
    /// <paramref name="roles"/>, a <c>team_site_staff</c> row for each of the team's staff, and its row in the site's
    /// history with the owner who approved it and the link it was approved from, or neither for access the instance
    /// provisioned. The caller saves, and syncs the staff's team reasons at the site.
    /// </summary>
    private static async Task<TeamTenantAccessEntity> StageAccessAsync(
        NocturneDbContext db, Guid teamId, string teamName, TeamAccessGrant grant, IReadOnlyList<(Guid Id, string Slug)> roles,
        Guid? approverSubjectId, Guid? linkId, CancellationToken ct)
    {
        var access = new TeamTenantAccessEntity
        {
            Id = Guid.CreateVersion7(),
            TeamId = teamId,
            TenantId = grant.TenantId,
            LimitTo24Hours = grant.LimitTo24Hours,
            AccessEndsAt = grant.AccessEndsAt,
            ApprovedBySubjectId = approverSubjectId,
            CreatedFromLinkId = linkId,
            StaffRule = grant.StaffRule,
            AccessRoles = roles.Select(role => new TeamTenantAccessRoleEntity
            {
                Id = Guid.CreateVersion7(),
                TenantRoleId = role.Id,
            }).ToList(),
        };
        db.TeamTenantAccess.Add(access);

        var staff = await db.TeamMembers.AsNoTracking()
            .Where(m => m.TeamId == teamId && m.Kind == TeamMemberKind.Staff)
            .Select(m => new { m.Id, m.SubjectId })
            .ToListAsync(ct);
        foreach (var member in staff)
            db.TeamSiteStaff.Add(await NewSiteStaffAsync(db, access.Id, member.Id, member.SubjectId, grant.StaffRule, ct));

        TeamAudit.StageAccessGiven(db, access, teamName, roles.Select(r => r.Slug));
        return access;
    }

    /// <summary>
    /// Whether <paramref name="subjectId"/> is an owner of the active site <paramref name="tenantId"/> at
    /// <paramref name="now"/> by a direct reason in force, and what that reason gives: the one owner check
    /// of every owner's decision about a team, read under the site's owners lock the caller holds.
    /// <see cref="OwnerDecision.AccessFromTeam"/> when the subject is a member with no direct reason in
    /// force, who gives nothing, and <see cref="OwnerDecision.NotOwner"/> otherwise.
    /// </summary>
    /// <remarks>
    /// The owner role is held only directly, so an owner with no direct reason in force owns nothing.
    /// Approving the team's access is bounded further by what the direct reason gives
    /// (<see cref="TeamAccessRules"/>). A decision about the team's staff is not: it lets a staff member
    /// through to only what the access already gives, and an owner bounded that when they approved it.
    /// </remarks>
    internal static async Task<(OwnerDecision Outcome, TenantMemberAccess? Direct)> DirectOwnerAsync(
        NocturneDbContext db, Guid tenantId, Guid subjectId, DateTime now, CancellationToken ct)
    {
        var membership = await db.TenantMembers.AsNoTracking()
            .LiveAt(now)
            .Where(m => m.TenantId == tenantId && m.SubjectId == subjectId && m.Tenant!.IsActive
                && AccountOfThisServer.Is(m.Subject!.Kind))
            .Select(m => new
            {
                m.Subject!.Kind,
                m.AccessEndsAt,
                m.LimitTo24Hours,
                m.DirectPermissions,
                Roles = m.MemberRoles.Select(r => new { r.TenantRole!.Slug, r.TenantRole.Permissions }).ToList(),
                Reasons = m.Reasons.AsQueryable().Select(MembershipReasonColumns.Of).ToList(),
            })
            .FirstOrDefaultAsync(ct);
        if (membership is null)
            return (OwnerDecision.NotOwner, null);

        var row = new TenantMemberAccess(
            MemberPermissions.Effective(membership.Roles.Select(r => r.Permissions), membership.DirectPermissions, membership.Kind).ToHashSet(),
            membership.LimitTo24Hours,
            membership.AccessEndsAt);
        if (MembershipReasonColumns.DirectAccess(membership.Reasons, row, membership.Kind, now) is not { } direct)
            return (OwnerDecision.AccessFromTeam, null);

        return TenantOwnership.Holds(membership.Kind, membership.Roles.Select(r => r.Slug))
            ? (OwnerDecision.Decided, direct)
            : (OwnerDecision.NotOwner, null);
    }

    /// <summary>
    /// Whether <paramref name="subjectId"/> is an owner of the active site <paramref name="tenantId"/> at
    /// <paramref name="now"/>, by the one owner check of a decision about a team (<see cref="DirectOwnerAsync"/>), read
    /// on <paramref name="unit"/> under the site's owners lock the caller holds.
    /// </summary>
    public static async Task<bool> IsDirectOwnerAsync(
        DbUnitOfWork unit, Guid tenantId, Guid subjectId, DateTime now, CancellationToken ct) =>
        (await DirectOwnerAsync(unit.Context, tenantId, subjectId, now, ct)).Outcome == OwnerDecision.Decided;

    /// <summary>
    /// Sets what the team's access to <paramref name="tenantId"/> gives to <paramref name="terms"/>, as
    /// <paramref name="editor"/>, on <paramref name="unit"/>, pinned to the tenant, and saves it. Returns with
    /// it the team reasons that bring the team's staff there into line with it
    /// (<see cref="TeamReasonChanges.SyncAsync"/>). Terms that change nothing write nothing. Terms made from ones the
    /// owner saw are judged and written as <see cref="TeamAccessTerms.Onto"/> leaves them.
    /// </summary>
    /// <remarks>
    /// Bounded as an approval is (<see cref="LockAccessApprovalAsync"/>), by the editor's direct reason and
    /// credential and never by the link the access was made from, since an edit can give the team more. It
    /// leaves each staff member's decision and the rule as they are, so it sends no one back to waiting.
    /// Takes the rows of the team's staff, the site's owners lock, the team's manager lock and the site's team
    /// access lock (<see cref="MembershipLock"/>). Null, writing nothing, when a staff member joined between
    /// the read of the staff and those locks: the caller runs it again.
    /// </remarks>
    public static async Task<(TeamAccessEdit Edit, TeamReasonChanges? Changes)?> LockAccessEditAsync(
        DbUnitOfWork unit, Guid tenantId, Guid teamId, TeamAccessApproverCredential editor, TeamAccessTerms terms, DateTime now,
        CancellationToken ct)
    {
        var db = unit.Context;
        if (await LockTeamAtSiteAsync(db, tenantId, teamId, [], ct) is not { } staff)
            return null;

        var (owner, direct) = await DirectOwnerAsync(db, tenantId, editor.SubjectId, now, ct);
        if (direct is null)
            return (new TeamAccessEdit(owner, null), null);
        if (await AccessOfSiteAsync(db, tenantId, teamId, ct) is not { } access)
            return (new TeamAccessEdit(OwnerDecision.NotFound, null), null);

        var held = await db.TeamTenantAccessRoles
            .Where(r => r.TeamTenantAccessId == access.Id)
            .Select(r => new { Row = r, r.TenantRole!.Slug })
            .ToListAsync(ct);
        terms = terms.Onto(
            new TeamAccessTerms(held.Select(h => h.Row.TenantRoleId).ToList(), access.LimitTo24Hours, Utc(access.AccessEndsAt)),
            readHadEnded: MembershipLiveness.HasEnded(terms.Read?.AccessEndsAt, now));

        var (roles, limited, refusal) = await OwnerRolesAsync(db, tenantId, terms.RoleIds, direct, editor, ct);
        if ((refusal ?? TeamAccessRules.Refusal(limited, direct.AccessEndsAt, terms.LimitTo24Hours, terms.AccessEndsAt, now)) is { } refused)
            return (new TeamAccessEdit(OwnerDecision.Decided, refused), null);

        var before = (Roles: held.Select(h => h.Slug).ToList(), access.LimitTo24Hours, AccessEndsAt: Utc(access.AccessEndsAt));
        if (held.Select(h => h.Row.TenantRoleId).ToHashSet().SetEquals(roles.Select(r => r.Id))
            && before.LimitTo24Hours == terms.LimitTo24Hours
            && before.AccessEndsAt == terms.AccessEndsAt)
            return (new TeamAccessEdit(OwnerDecision.Decided, null), null);

        db.TeamTenantAccessRoles.RemoveRange(held.Where(h => roles.All(r => r.Id != h.Row.TenantRoleId)).Select(h => h.Row));
        foreach (var role in roles.Where(r => held.All(h => h.Row.TenantRoleId != r.Id)))
        {
            db.TeamTenantAccessRoles.Add(new TeamTenantAccessRoleEntity
            {
                Id = Guid.CreateVersion7(),
                TeamTenantAccessId = access.Id,
                TenantRoleId = role.Id,
            });
        }

        access.LimitTo24Hours = terms.LimitTo24Hours;
        access.AccessEndsAt = terms.AccessEndsAt;
        TeamAudit.StageAccessChanged(db, access, await TeamNameAsync(db, teamId, ct), roles.Select(r => r.Slug), before);
        await db.SaveChangesAsync(ct);
        return (new TeamAccessEdit(OwnerDecision.Decided, null), (await TeamReasonChanges.SyncAsync(
            unit, staff.Select(subjectId => (tenantId, subjectId)), now, ct)).WithStaffNotices(teamId, [tenantId]));
    }

    private sealed record OwnerRole(Guid Id, string Slug, List<string> Permissions);

    /// <summary>
    /// The roles of <paramref name="tenantId"/> that <paramref name="roleIds"/> name, and whether the owner
    /// reads only the last 24 hours (<see cref="TeamAccessRules.Approver"/>), or why the owner may not give
    /// them to a team: none chosen, one not the site's, one that runs the site, or one holding a permission
    /// the owner's direct reason <paramref name="direct"/> does not resolve to on <paramref name="credential"/>.
    /// </summary>
    private static async Task<(IReadOnlyList<OwnerRole> Roles, bool Limited, TeamAccessRefusal? Refusal)> OwnerRolesAsync(
        NocturneDbContext db, Guid tenantId, IReadOnlyList<Guid> roleIds, TenantMemberAccess direct,
        TeamAccessApproverCredential credential, CancellationToken ct)
    {
        var ids = roleIds.Distinct().ToList();
        if (ids.Count == 0)
            return ([], false, TeamAccessRefusal.NoRoles);

        var roles = await db.TenantRoles.AsNoTracking()
            .Where(r => r.TenantId == tenantId && ids.Contains(r.Id))
            .Select(r => new OwnerRole(r.Id, r.Slug, r.Permissions))
            .ToListAsync(ct);
        if (roles.Count != ids.Count)
            return ([], false, TeamAccessRefusal.RoleNotInTenant);
        if (roles.Any(r => !Scope.IsDataOnly(r.Permissions)))
            return ([], false, TeamAccessRefusal.RoleAdministrative);

        var (scopes, limited) = TeamAccessRules.Approver(direct.EffectivePermissions, direct.LimitTo24Hours, credential);
        return roles.Any(r => Scope.ValidateGrant(r.Permissions, scopes) is not null)
            ? ([], limited, TeamAccessRefusal.RoleWiderThanApprover)
            : (roles, limited, null);
    }

    /// <summary>
    /// Takes the rows of the team's staff and of <paramref name="alsoLock"/>, the site's owners lock, the team's
    /// manager lock and the site's team access lock, and returns the staff read under them; null as
    /// <see cref="StaffRows.ReadAgainAsync"/> says.
    /// </summary>
    private static async Task<List<Guid>?> LockTeamAtSiteAsync(
        NocturneDbContext db, Guid tenantId, Guid teamId, IEnumerable<Guid> alsoLock, CancellationToken ct)
    {
        var rows = await StaffRows.LockAsync(db, () => StaffSubjectsAsync(db, teamId, ct), alsoLock, ct);
        await db.LockTenantOwnersAsync(tenantId, ct);
        await db.LockTeamManagersAsync(teamId, ct);
        await db.LockTeamAccessAsync(tenantId, ct);
        return await rows.ReadAgainAsync();
    }

    private static Task<List<Guid>> StaffSubjectsAsync(NocturneDbContext db, Guid teamId, CancellationToken ct) =>
        db.TeamMembers.AsNoTracking()
            .Where(m => m.TeamId == teamId && m.Kind == TeamMemberKind.Staff)
            .Select(m => m.SubjectId)
            .ToListAsync(ct);

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<TenantTeamAccess>> ListAccessOfTenantAsync(
        Guid tenantId, DateTime now, CancellationToken ct)
    {
        await using var db = await contexts.CreateForTenantAsync(tenantId, ct);
        var rows = await db.TeamTenantAccess.AsNoTracking()
            .Where(a => a.TenantId == tenantId)
            .OrderBy(a => a.Team!.Name)
            .ThenBy(a => a.TeamId)
            .Select(a => new
            {
                a.TeamId,
                TeamName = a.Team!.Name,
                Roles = a.AccessRoles
                    .OrderBy(r => r.TenantRole!.Name)
                    .Select(r => new TenantTeamAccessRole(r.TenantRoleId, r.TenantRole!.Name, r.TenantRole.Slug))
                    .ToList(),
                a.LimitTo24Hours,
                a.AccessEndsAt,
                a.ApprovedBySubjectId,
                ApprovedByName = a.ApprovedBy == null ? null : a.ApprovedBy.Name,
                a.SysCreatedAt,
                a.StaffRule,
                StaffReach = a.Team!.StaffReach,
                Staff = db.TeamSiteStaff
                    .Where(s => s.TeamTenantAccessId == a.Id && s.TeamMember!.Kind == TeamMemberKind.Staff)
                    .OrderBy(s => s.Status != TeamSiteStaffStatus.Pending)
                    .ThenBy(s => s.TeamMember!.SysCreatedAt)
                    .ThenBy(s => s.TeamMemberId)
                    .Select(s => new
                    {
                        s.Id,
                        s.TeamMember!.SubjectId,
                        DisplayName = s.TeamMember.Subject!.Name,
                        s.Status,
                        s.TeamMember.RoleCeilingSlug,
                        s.TeamMember.LimitTo24Hours,
                        s.TeamMember.EndsAt,
                    })
                    .ToList(),
            })
            .ToListAsync(ct);
        var blocked = (await db.TeamSiteStaff.AsNoTracking()
                .Where(s => s.TeamTenantAccess!.TenantId == tenantId)
                .Where(TeamReasons.Blocked)
                .Select(s => s.TeamMember!.SubjectId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();
        var inGroup = (await db.TeamSiteStaff.AsNoTracking()
                .Where(s => s.TeamTenantAccess!.TenantId == tenantId)
                .Where(TeamReasons.SharesGroup)
                .Select(s => s.Id)
                .ToListAsync(ct))
            .ToHashSet();
        return rows.Select(r => new TenantTeamAccess(
            r.TeamId,
            r.TeamName,
            r.Roles,
            r.LimitTo24Hours,
            Utc(r.AccessEndsAt),
            MembershipLiveness.HasEnded(r.AccessEndsAt, now),
            r.ApprovedBySubjectId,
            r.ApprovedByName,
            DateTime.SpecifyKind(r.SysCreatedAt, DateTimeKind.Utc),
            r.StaffRule,
            r.StaffReach,
            r.Staff.Select(s => new TenantTeamStaff(
                s.SubjectId,
                s.DisplayName,
                s.Status,
                new TeamStaffNarrowing(s.RoleCeilingSlug, s.LimitTo24Hours, Utc(s.EndsAt)),
                MembershipLiveness.HasEnded(s.EndsAt, now),
                TeamSuggestableRoles.NameOf(s.RoleCeilingSlug),
                blocked.Contains(s.SubjectId),
                r.StaffReach != TeamStaffReach.EveryPerson && !inGroup.Contains(s.Id))).ToList())).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<TenantTeamStaffBlock>> ListStaffBlocksOfTenantAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await contexts.CreateForTenantAsync(tenantId, ct);
        var blocks = await db.TeamSiteBlocks.AsNoTracking()
            .Where(b => b.TenantId == tenantId)
            .OrderByDescending(b => b.SysCreatedAt)
            .ThenBy(b => b.SubjectId)
            .Select(b => new
            {
                b.SubjectId,
                b.Subject!.Name,
                b.SysCreatedAt,
                b.CreatedBySubjectId,
                CreatedByName = b.CreatedBy == null ? null : b.CreatedBy.Name,
            })
            .ToListAsync(ct);
        return blocks.Select(b => new TenantTeamStaffBlock(
            b.SubjectId, b.Name, DateTime.SpecifyKind(b.SysCreatedAt, DateTimeKind.Utc), b.CreatedBySubjectId, b.CreatedByName)).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlySet<Guid>> ListRolesHeldByTeamsAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await contexts.CreateForTenantAsync(tenantId, ct);
        return (await RolesHeldByTeams(db, tenantId).Distinct().ToListAsync(ct)).ToHashSet();
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<TeamAccessApprover>> ListAccessApproversAsync(Guid teamId, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.TeamTenantAccess.AsNoTracking()
            .Where(a => a.TeamId == teamId && a.ApprovedBySubjectId != null)
            .OrderBy(a => a.TenantId)
            .Select(a => new TeamAccessApprover(a.TenantId, a.ApprovedBySubjectId!.Value, a.Team!.Name))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    /// <remarks>The lock is <see cref="TeamStaffNoticeLock"/>, whose remarks say why it joins no lock order.</remarks>
    public virtual async Task WithStaffWaitingLockedAsync(
        Guid tenantId, Guid teamId, DateTime now, Func<TeamStaffWaiting?, Task> work, CancellationToken ct)
    {
        await using var unit = await DbUnitOfWork.OpenForTenantAsync(contexts, tenantId, ct);
        await unit.CommitAsync(async token =>
        {
            await unit.Context.LockTeamStaffNoticesAsync(tenantId, teamId, token);
            var access = await unit.Context.TeamTenantAccess.AsNoTracking()
                .Where(a => a.TenantId == tenantId && a.TeamId == teamId)
                .Select(a => new { a.Id, TeamName = a.Team!.Name, a.AccessEndsAt, a.StaffRule })
                .FirstOrDefaultAsync(token);
            if (access is null)
            {
                await work(null);
                return;
            }

            var waiting = MembershipLiveness.HasEnded(access.AccessEndsAt, now)
                ? []
                : await unit.Context.TeamSiteStaff.AsNoTracking()
                    .Where(TeamReasons.Waits)
                    .Where(s => s.TeamTenantAccessId == access.Id
                        && s.TeamMember!.Kind == TeamMemberKind.Staff
                        && (s.TeamMember.EndsAt == null || s.TeamMember.EndsAt > now))
                    .Select(s => s.TeamMember!.SubjectId)
                    .ToListAsync(token);
            await work(new TeamStaffWaiting(access.TeamName, waiting, access.StaffRule == TeamStaffRule.TeamTrusted));
        }, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<TeamSiteKey>> ListStaffSitesOfSubjectAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var pairs = await db.TeamSiteStaff.AsNoTracking()
            .Where(s => s.TeamMember!.SubjectId == subjectId && s.TeamMember.Kind == TeamMemberKind.Staff)
            .Select(s => new { s.TeamTenantAccess!.TenantId, s.TeamTenantAccess.TeamId })
            .Distinct()
            .ToListAsync(ct);
        return pairs.Select(p => new TeamSiteKey(p.TenantId, p.TeamId)).ToList();
    }

    /// <summary>The roles of <paramref name="tenantId"/> a team's access gives.</summary>
    internal static IQueryable<Guid> RolesHeldByTeams(NocturneDbContext db, Guid tenantId) =>
        db.TeamTenantAccessRoles.AsNoTracking()
            .Where(r => r.TeamTenantAccess!.TenantId == tenantId)
            .Select(r => r.TenantRoleId);

    private static TeamAccessApproval Refused(TeamAccessRefusal refusal) => new(null, refusal);

    private static TeamAccessSuggestion SuggestionOf(TeamAccessLinkEntity link) =>
        new(link.SuggestedRoleSlug, link.SuggestedLimitTo24Hours, Utc(link.SuggestedAccessEndsAt));

    private static DateTime? Utc(DateTime? instant) =>
        instant is { } value ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : null;

    /// <summary>
    /// Why an access link cannot be used at <paramref name="now"/>, or null when it can: as for any team
    /// link (<see cref="RefusalAsync"/>), and also once its suggested end has passed, since nothing it
    /// could give would last, or once its suggested role is no seed role this release knows.
    /// </summary>
    private static async Task<TeamAccessRefusal?> AccessLinkRefusalAsync(
        NocturneDbContext db, TeamAccessLinkEntity link, DateTime now, CancellationToken ct) =>
        await RefusalAsync(db, link, now, ct) switch
        {
            TeamInviteRefusal.Revoked => TeamAccessRefusal.Revoked,
            TeamInviteRefusal.Expired => TeamAccessRefusal.Expired,
            TeamInviteRefusal.UsedUp => TeamAccessRefusal.UsedUp,
            TeamInviteRefusal.NoLongerValid => TeamAccessRefusal.NoLongerValid,
            _ when !RoleSeeds.Permissions.ContainsKey(link.SuggestedRoleSlug) => TeamAccessRefusal.NoLongerValid,
            _ when link.SuggestedAccessEndsAt is { } end && MembershipLiveness.HasEnded(end, now) => TeamAccessRefusal.SuggestedEndPassed,
            _ => null,
        };

    private static async Task<IReadOnlyList<TeamAccessLinkSummary>> LiveAccessLinksAsync(
        NocturneDbContext db, Guid teamId, DateTime now, CancellationToken ct)
    {
        var links = await LiveLinks(db, db.TeamAccessLinks, teamId, now).AsNoTracking()
            .Where(l => l.SuggestedAccessEndsAt == null || l.SuggestedAccessEndsAt > now)
            .OrderBy(l => l.SysCreatedAt)
            .Select(l => new { Link = l, CreatedByName = l.CreatedBy!.Name })
            .ToListAsync(ct);
        return links.Select(l => new TeamAccessLinkSummary(
            l.Link.Id, l.Link.Label, l.Link.ExpiresAt, l.Link.MaxUses, l.Link.UseCount,
            l.Link.CreatedBySubjectId, l.CreatedByName, SuggestionOf(l.Link))).ToList();
    }

    private static async Task<IReadOnlyList<TeamSiteAccess>> SitesOfAsync(NocturneDbContext db, Guid teamId, DateTime now, CancellationToken ct)
    {
        var sites = await db.TeamTenantAccess.AsNoTracking()
            .Where(a => a.TeamId == teamId)
            .OrderBy(a => a.Tenant!.DisplayName)
            .ThenBy(a => a.TenantId)
            .Select(a => new
            {
                a.TenantId,
                a.Tenant!.DisplayName,
                RoleNames = a.AccessRoles.OrderBy(r => r.TenantRole!.Name).Select(r => r.TenantRole!.Name).ToList(),
                a.LimitTo24Hours,
                a.AccessEndsAt,
                a.SysCreatedAt,
                a.StaffRule,
                Pending = db.TeamSiteStaff.Where(s => s.TeamTenantAccessId == a.Id).Count(TeamReasons.Waits),
                Declined = db.TeamSiteStaff.Where(s => s.TeamTenantAccessId == a.Id).Count(TeamReasons.DeclineApplies),
            })
            .ToListAsync(ct);
        return sites.Select(s => new TeamSiteAccess(
            s.TenantId, s.DisplayName, s.RoleNames, s.LimitTo24Hours, Utc(s.AccessEndsAt),
            MembershipLiveness.HasEnded(s.AccessEndsAt, now),
            DateTime.SpecifyKind(s.SysCreatedAt, DateTimeKind.Utc),
            s.StaffRule, s.Pending, s.Declined)).ToList();
    }

    /// <summary>
    /// The team's access to every site, with each access's role slugs, read inside the caller's
    /// transaction after taking each site's team access lock (<see cref="LockAccessOfTeamsAsync"/>), so a
    /// stop of one of them either commits first and is not read, or waits.
    /// </summary>
    private static async Task<IReadOnlyList<(TeamTenantAccessEntity Access, IReadOnlyList<string> RoleSlugs)>>
        AccessOfTeamAcrossSitesAsync(NocturneDbContext db, Guid teamId, CancellationToken ct)
    {
        await LockAccessOfTeamsAsync(db, [teamId], ct);

        var rows = await db.InTenantForTransactionAsync(Guid.Empty, token => db.TeamTenantAccess.AsNoTracking()
            .Where(a => a.TeamId == teamId)
            .OrderBy(a => a.TenantId)
            .Select(a => new { Access = a, Slugs = a.AccessRoles.Select(r => r.TenantRole!.Slug).ToList() })
            .ToListAsync(token), ct);

        return rows.Select(r => (r.Access, (IReadOnlyList<string>)r.Slugs)).ToList();
    }

    /// <summary>
    /// Takes the team access lock (<see cref="TeamAccessLock"/>) of every site any of
    /// <paramref name="teamIds"/> has access to, in ascending tenant id, inside the caller's
    /// transaction. The caller holds the teams' manager locks, so no approval can add a site meanwhile.
    /// A context pinned to a tenant sees only that tenant's rows, so the read lifts the pin
    /// (<see cref="RlsPinningExtensions.InTenantForTransactionAsync{T}"/>).
    /// </summary>
    internal static async Task LockAccessOfTeamsAsync(NocturneDbContext db, IReadOnlyCollection<Guid> teamIds, CancellationToken ct)
    {
        var sites = await db.InTenantForTransactionAsync(Guid.Empty, token => db.TeamTenantAccess.AsNoTracking()
            .Where(a => teamIds.Contains(a.TeamId))
            .Select(a => a.TenantId)
            .Distinct()
            .OrderBy(tenantId => tenantId)
            .ToListAsync(token), ct);

        foreach (var site in sites)
            await db.LockTeamAccessAsync(site, ct);
    }
}
