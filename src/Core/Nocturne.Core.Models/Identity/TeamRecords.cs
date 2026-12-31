using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Models.Identity;

/// <summary>What a member of a team is there as.</summary>
public static class TeamMemberKind
{
    /// <summary>Runs the team: renames it, adds and removes managers, and deletes it.</summary>
    public const string Manager = "manager";

    /// <summary>
    /// Works for the team and reaches the people it follows, within what narrows them. Runs nothing in
    /// the team and reads nothing of it but its name and its managers' names.
    /// </summary>
    public const string Staff = "staff";
}

/// <summary>Whether a site has approved a staff member of a team that has access to it.</summary>
public static class TeamSiteStaffStatus
{
    public const string Pending = "pending";
    public const string Approved = "approved";

    /// <summary>An owner of the site declined the staff member, and only an owner's approval lifts it.</summary>
    public const string Declined = "declined";
}

/// <summary>Who decides which staff of a team reach a site the team has access to.</summary>
public static class TeamStaffRule
{
    /// <summary>Each new staff member, and each one the team gives more, waits for an owner of the site to approve them.</summary>
    public const string OwnerApproves = "owner_approves";

    /// <summary>Staff reach the site as they join, its owners are told, and an owner may decline any one of them.</summary>
    public const string TeamDecides = "team_decides";

    /// <summary>
    /// Every staff member reaches the site whatever an owner decided about them, and no owner decides about one.
    /// Their decisions are kept, and apply again once the site stops trusting the team.
    /// </summary>
    public const string TeamTrusted = "team_trusted";

    public static IReadOnlyList<string> All { get; } = [OwnerApproves, TeamDecides, TeamTrusted];

    public static bool IsKnown(string? rule) => rule is OwnerApproves or TeamDecides or TeamTrusted;
}

/// <summary>Which of the people a team follows its staff reach, as the team sets it.</summary>
public static class TeamStaffReach
{
    /// <summary>Every staff member reaches every site the team follows, as each site allows.</summary>
    public const string EveryPerson = "every_person";

    /// <summary>A staff member reaches a site only while both are in the same group of the team.</summary>
    public const string TheirGroups = "their_groups";

    public static IReadOnlyList<string> All { get; } = [EveryPerson, TheirGroups];

    public static bool IsKnown(string? reach) => reach is EveryPerson or TheirGroups;
}

/// <summary>A team the caller is a member of.</summary>
/// <param name="Kind">What the caller is in the team, a <see cref="TeamMemberKind"/> value.</param>
public sealed record TeamSummary(Guid Id, string Name, string Kind);

/// <summary>One manager of a team.</summary>
public sealed record TeamManager(Guid SubjectId, string DisplayName);

/// <summary>
/// What narrows a staff member of a team, or what a staff invite gives. <paramref name="RoleCeilingSlug"/>
/// is a <see cref="TeamSuggestableRoles"/> slug, null for everything the team holds at a site;
/// <paramref name="EndsAt"/> is in UTC, null for no end.
/// </summary>
public sealed record TeamStaffNarrowing(string? RoleCeilingSlug, bool LimitTo24Hours, DateTime? EndsAt)
{
    /// <summary>
    /// What a change from <paramref name="read"/>, which the manager saw, to this leaves when <paramref name="current"/>
    /// is stored: each value they did not change stays as it is stored.
    /// </summary>
    public TeamStaffNarrowing Onto(TeamStaffNarrowing current, TeamStaffNarrowing read) => new(
        RoleCeilingSlug == read.RoleCeilingSlug ? current.RoleCeilingSlug : RoleCeilingSlug,
        LimitTo24Hours == read.LimitTo24Hours ? current.LimitTo24Hours : LimitTo24Hours,
        EndsAt == read.EndsAt ? current.EndsAt : EndsAt);
}

/// <summary>
/// A staff member of a team, as a manager of the team reads them.
/// </summary>
/// <param name="HasEnded">Whether <see cref="TeamStaffNarrowing.EndsAt"/> has passed.</param>
/// <param name="SitesApproved">
/// The sites the team follows that the staff member reaches: approved or trusted, not stopped, and while the
/// team narrows to groups (<see cref="TeamStaffReach.TheirGroups"/>), in a group with them.
/// </param>
/// <param name="SitesPending">
/// The sites the team follows where the staff member waits for approval, is not stopped, and while the team
/// narrows to groups, is in a group with them.
/// </param>
/// <param name="SitesBlocked">
/// The sites the team follows that stopped the staff member reaching them through any team. Never which
/// sites, and never why.
/// </param>
/// <param name="InNoGroup">Whether the staff member is in none of the team's groups.</param>
public sealed record TeamStaffMember(
    Guid SubjectId,
    string DisplayName,
    TeamStaffNarrowing Narrowing,
    bool HasEnded,
    int SitesApproved,
    int SitesPending,
    int SitesBlocked,
    bool InNoGroup);

/// <summary>A site in a team's group, as a manager of the team reads it.</summary>
/// <param name="HasEnded">Whether the team's access to the site has ended.</param>
public sealed record TeamGroupPerson(Guid TenantId, string DisplayName, bool HasEnded);

/// <summary>A staff member in a team's group, as a manager of the team reads them.</summary>
/// <param name="HasEnded">Whether the staff member's end has passed.</param>
public sealed record TeamGroupStaff(Guid SubjectId, string DisplayName, bool HasEnded);

/// <summary>
/// A group of a team, as a manager of the team reads it: the sites the team follows that are in it, and its
/// staff. A site the team no longer follows keeps its place, unlisted, until the team follows it again.
/// </summary>
/// <param name="HasNobodyCurrent">
/// Whether no site in it has access that has not ended and no staff member in it has an end that has not
/// passed, so a manager may want to remove it. Nothing removes it on its own.
/// </param>
public sealed record TeamGroup(
    Guid Id,
    string Name,
    IReadOnlyList<TeamGroupPerson> People,
    IReadOnlyList<TeamGroupStaff> Staff,
    bool HasNobodyCurrent);

/// <summary>A group the caller is in as staff of a team whose end has not passed, as the People page lists it.</summary>
/// <param name="SharesName">
/// Whether another of the caller's groups has the same name, ignoring case, so the team's name has to tell them apart.
/// </param>
public sealed record StaffGroup(Guid Id, string Name, string TeamName, bool SharesName);

/// <summary>
/// A team the caller is a member of whose end has not passed, with the people it follows: the sites its access to
/// has not ended. Not the people the caller follows through it, since a site's block or decline of the caller and
/// the groups that narrow the caller are not applied. A team's flag rules apply to these people for all its staff.
/// </summary>
/// <param name="CallerIsStaff">Whether the caller is the team's staff, rather than a manager of it.</param>
public sealed record TeamAndItsPeople(Guid Id, string Name, bool CallerIsStaff, IReadOnlySet<Guid> People);

/// <summary>What a manager's change to a team's groups, or to which people its staff reach, found.</summary>
public enum TeamGroupChange
{
    /// <summary>The change was made, or there was nothing to change.</summary>
    Changed,

    /// <summary>
    /// The caller does not manage the team, the team has no such group, the site is not one the team follows
    /// with access that has not ended, or the subject is not current staff of the team.
    /// </summary>
    NotFound,

    /// <summary>Another group of the team has the name, ignoring case.</summary>
    NameTaken,
}

/// <summary>What creating a group found: the group made, or why not.</summary>
public sealed record TeamGroupCreation(TeamGroupChange Change, Guid? GroupId);

/// <summary>A staff invite that can still be accepted, as a manager reads it. The token is never read back.</summary>
public sealed record TeamStaffInviteSummary(
    Guid Id,
    string? Label,
    DateTime ExpiresAt,
    int? MaxUses,
    int UseCount,
    Guid CreatedBySubjectId,
    string CreatedByName,
    TeamStaffNarrowing Narrowing);

/// <summary>What narrows the caller, a staff member of the team, and whether their end has passed.</summary>
/// <param name="SitesBlocked">
/// The sites the team follows that stopped the caller reaching them through any team, as
/// <see cref="TeamStaffMember.SitesBlocked"/> counts them.
/// </param>
public sealed record TeamStaffSelf(TeamStaffNarrowing Narrowing, bool HasEnded, int SitesBlocked);

/// <summary>
/// A manager invite that can still be accepted, and the manager who made it. The token is never read back.
/// </summary>
public sealed record TeamManagerInvite(
    Guid Id, string? Label, DateTime ExpiresAt, int? MaxUses, int UseCount, Guid CreatedBySubjectId, string CreatedByName);

/// <summary>
/// A team as one of its members reads it. A staff member reads its name, its managers' names, their
/// own kind, <paramref name="OwnStaff"/> and the static <paramref name="SuggestableRoles"/> that name
/// their role ceiling, and nothing else.
/// </summary>
/// <param name="Managers">The managers with their subject ids; empty unless the caller is a manager.</param>
/// <param name="ManagerNames">The managers' display names, for any member.</param>
/// <param name="IsLastManager">
/// Whether the caller is the manager the team cannot lose, so they cannot leave and no one can remove
/// them.
/// </param>
/// <param name="Invites">The live manager invites; empty unless the caller is a manager.</param>
/// <param name="Staff">The team's staff; empty unless the caller is a manager.</param>
/// <param name="StaffInvites">The live staff invites; empty unless the caller is a manager.</param>
/// <param name="AccessLinks">The live access links; empty unless the caller is a manager.</param>
/// <param name="Sites">The sites the team has access to; empty unless the caller is a manager.</param>
/// <param name="SuggestableRoles">The roles an access link may suggest and a role ceiling may name, for any member.</param>
/// <param name="CanDelete">Whether the caller may delete the team now.</param>
/// <param name="CallerKind">What the caller is in the team, a <see cref="TeamMemberKind"/> value.</param>
/// <param name="OwnStaff">What narrows the caller; null unless the caller is a staff member.</param>
/// <param name="StaffReach">Which people the team's staff reach, a <see cref="TeamStaffReach"/> value; null unless the caller is a manager.</param>
/// <param name="Groups">The team's groups, by name; empty unless the caller is a manager.</param>
/// <param name="AccessesOutsideGroups">
/// How many pairs of a staff member and a site reach each other through the team now and share no group, so
/// lose that access if the team narrows to groups (<see cref="TeamStaffReach.TheirGroups"/>). 0 while it
/// narrows, and unless the caller is a manager.
/// </param>
public sealed record TeamDetail(
    Guid Id,
    string Name,
    IReadOnlyList<TeamManager> Managers,
    IReadOnlyList<string> ManagerNames,
    IReadOnlyList<TeamManagerInvite> Invites,
    IReadOnlyList<TeamStaffMember> Staff,
    IReadOnlyList<TeamStaffInviteSummary> StaffInvites,
    IReadOnlyList<TeamAccessLinkSummary> AccessLinks,
    IReadOnlyList<TeamSiteAccess> Sites,
    IReadOnlyList<TeamSuggestableRole> SuggestableRoles,
    bool IsLastManager,
    bool CanDelete,
    string CallerKind,
    TeamStaffSelf? OwnStaff,
    string? StaffReach,
    IReadOnlyList<TeamGroup> Groups,
    int AccessesOutsideGroups);

/// <summary>A seed role an access link may suggest, with its permissions as every new site is seeded with it.</summary>
public sealed record TeamSuggestableRole(string Slug, string Name, IReadOnlyList<string> Permissions)
{
    public Authorization.RoleAccessLevel? AccessLevel => Authorization.RoleAccessLevels.Of(Permissions);
}

/// <summary>
/// The roles an access link may suggest and a staff member's role ceiling may name: the seed roles that
/// hold permissions, all for data only.
/// </summary>
public static class TeamSuggestableRoles
{
    public static IReadOnlyList<TeamSuggestableRole> All { get; } = Authorization.RoleSeeds.Permissions
        .Where(r => r.Value.Count > 0 && Authorization.Scope.IsDataOnly(r.Value))
        .Select(r => new TeamSuggestableRole(r.Key, Authorization.RoleSeeds.DisplayNames[r.Key], r.Value))
        .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>The permissions of the suggestable role <paramref name="slug"/>, or null when it is not one.</summary>
    public static IReadOnlyList<string>? PermissionsOf(string slug) =>
        All.FirstOrDefault(r => r.Slug == slug)?.Permissions;

    /// <summary>The name of the suggestable role <paramref name="slug"/>, or null when it is not one.</summary>
    public static string? NameOf(string? slug) =>
        All.FirstOrDefault(r => r.Slug == slug)?.Name;
}

/// <summary>A manager invite as it is stored, before it has an id.</summary>
public sealed record NewTeamInvite(
    string TokenHash,
    string? Label,
    DateTime ExpiresAt,
    int? MaxUses);

/// <summary>A staff invite as it is stored, before it has an id.</summary>
public sealed record NewTeamStaffInvite(
    string TokenHash,
    string? Label,
    DateTime ExpiresAt,
    int? MaxUses,
    TeamStaffNarrowing Narrowing);

/// <summary>Why a team invite cannot be accepted.</summary>
public enum TeamInviteRefusal
{
    NotFound,
    Revoked,
    Expired,
    UsedUp,

    /// <summary>The manager who made the invite no longer manages the team.</summary>
    NoLongerValid,

    /// <summary>The end the staff invite gives has passed, so what it gives would last no time.</summary>
    StaffEndPassed,

    AlreadyMember,

    /// <summary>Somebody else took the person out of the team after the invite was made. It still works for others.</summary>
    RemovedSince,
}

/// <summary>
/// The team a manager invite is for, read by the person holding its token.
/// </summary>
/// <param name="Kind">What accepting makes the person, a <see cref="TeamMemberKind"/> value.</param>
/// <param name="Refusal">Why it cannot be accepted, or null when it can.</param>
public sealed record TeamInviteInfo(
    Guid TeamId, string TeamName, string CreatedByName, string Kind, TeamInviteRefusal? Refusal);

/// <summary>The team a staff invite is for, read by the person holding its token.</summary>
/// <param name="Refusal">Why it cannot be accepted, or null when it can.</param>
public sealed record TeamStaffInviteInfo(
    Guid TeamId, string TeamName, string CreatedByName, TeamStaffNarrowing Narrowing, TeamInviteRefusal? Refusal);

/// <summary>What accepting a team invite did: the team joined, or why it was refused.</summary>
public sealed record TeamInviteAcceptance(Guid? TeamId, TeamInviteRefusal? Refusal);

/// <summary>What a change that may not leave a team without a manager found.</summary>
public enum ManagerGuardedChange
{
    Changed,
    NotFound,
    LastManager,
}

/// <summary>What editing a staff member found.</summary>
public enum TeamStaffChange
{
    Changed,

    /// <summary>The caller does not manage the team, or the subject is not its staff.</summary>
    NotFound,

    /// <summary>The edit sets an end that has passed and is not the end the staff member already had.</summary>
    EndPassed,
}

/// <summary>What deleting a team found.</summary>
public enum TeamDeletion
{
    Deleted,
    NotFound,
    Refused,
}

/// <summary>
/// What a "give this team access" link suggests. A person who opens it may narrow it and never widen it.
/// </summary>
/// <param name="RoleSlug">A <see cref="Authorization.RoleSeeds"/> slug, since roles are per site.</param>
/// <param name="AccessEndsAt">The latest the access may end, in UTC; null for no end.</param>
public sealed record TeamAccessSuggestion(string RoleSlug, bool LimitTo24Hours, DateTime? AccessEndsAt);

/// <summary>An access link as it is stored, before it has an id.</summary>
public sealed record NewTeamAccessLink(
    string TokenHash,
    string? Label,
    DateTime ExpiresAt,
    int? MaxUses,
    TeamAccessSuggestion Suggestion);

/// <summary>An access link that can still be used, as a manager of the team reads it.</summary>
public sealed record TeamAccessLinkSummary(
    Guid Id,
    string? Label,
    DateTime ExpiresAt,
    int? MaxUses,
    int UseCount,
    Guid CreatedBySubjectId,
    string CreatedByName,
    TeamAccessSuggestion Suggestion);

/// <summary>
/// A site the team has access to, as a manager of the team reads it: how many of its staff wait for the
/// site's approval there and how many the site's declines keep out, never which of them or who decided.
/// Both are 0 while the site trusts the whole team, since then nobody waits and no decline applies.
/// </summary>
/// <param name="HasEnded">Whether <paramref name="AccessEndsAt"/> has passed.</param>
/// <param name="GivenAt">When the access was given.</param>
/// <param name="StaffRule">Who decides which of the team's staff reach the site, a <see cref="TeamStaffRule"/> value.</param>
public sealed record TeamSiteAccess(
    Guid TenantId,
    string DisplayName,
    IReadOnlyList<string> RoleNames,
    bool LimitTo24Hours,
    DateTime? AccessEndsAt,
    bool HasEnded,
    DateTime GivenAt,
    string StaffRule,
    int PendingStaffCount,
    int DeclinedStaffCount);

/// <summary>Whether a staff member of a team sees a site the team follows, as a manager of the team reads it.</summary>
public static class TeamPersonStaffState
{
    public const string Sees = "sees";

    /// <summary>Waits for an owner of the site to approve them.</summary>
    public const string Waits = "waits";

    /// <summary>
    /// Neither sees the site nor waits for it. Why is told only when the team caused it
    /// (<see cref="TeamPersonStaffReason"/>), never when the site did.
    /// </summary>
    public const string Cannot = "cannot";
}

/// <summary>Why a staff member cannot see a site the team follows, when the team caused it.</summary>
public static class TeamPersonStaffReason
{
    /// <summary>The team narrows to groups (<see cref="TeamStaffReach.TheirGroups"/>) and they share none with the site.</summary>
    public const string NotInGroup = "not_in_group";

    /// <summary>Their end, or the end of the team's access to the site, has passed.</summary>
    public const string Ended = "ended";
}

/// <summary>A staff member of a team, as a manager reads them for one site the team follows.</summary>
/// <param name="State">A <see cref="TeamPersonStaffState"/> value.</param>
/// <param name="Reason">
/// A <see cref="TeamPersonStaffReason"/> value when they cannot see the site and the team caused it; otherwise
/// null, so a site's stop or decline reads as any other cause on the site's side.
/// </param>
public sealed record TeamPersonStaff(Guid SubjectId, string DisplayName, string State, string? Reason);

/// <summary>
/// The current staff of a team for one site it follows, as a manager of the team reads them: those who see it,
/// then those who wait for it, then those who cannot, each by name.
/// </summary>
/// <param name="DisplayName">The site's name, as <see cref="TeamSiteAccess.DisplayName"/> reads it.</param>
public sealed record TeamPersonStaffList(Guid TenantId, string DisplayName, IReadOnlyList<TeamPersonStaff> Staff);

/// <summary>An access link, read by the person holding its token.</summary>
/// <param name="Refusal">Why it cannot be used, or null when it can.</param>
public sealed record TeamAccessLinkInfo(
    Guid LinkId,
    Guid TeamId,
    string TeamName,
    string CreatedByName,
    TeamAccessSuggestion Suggestion,
    DateTime ExpiresAt,
    TeamAccessRefusal? Refusal);

/// <summary>Why a team cannot be given access to a site through a link.</summary>
public enum TeamAccessRefusal
{
    NotFound,
    Revoked,
    Expired,
    UsedUp,

    /// <summary>The manager who made the link no longer manages the team.</summary>
    NoLongerValid,

    /// <summary>The team already has access to the site.</summary>
    AlreadyGiven,

    /// <summary>The person is not an owner of the site.</summary>
    NotOwner,

    /// <summary>No role was chosen.</summary>
    NoRoles,

    /// <summary>A chosen role is not one of the site's.</summary>
    RoleNotInTenant,

    /// <summary>A chosen role holds a permission that runs the site (<see cref="Authorization.Scope.IsDataOnly"/>).</summary>
    RoleAdministrative,

    /// <summary>A chosen role holds a permission the link's suggested role does not.</summary>
    RoleWiderThanLink,

    /// <summary>A chosen role holds a permission the person does not.</summary>
    RoleWiderThanApprover,

    /// <summary>The link or the person's own access requires the 24-hour limit.</summary>
    LimitRequired,

    /// <summary>The end is later than the link allows, or there is none when the link sets one.</summary>
    EndLaterThanLink,

    /// <summary>The end is later than the person's own access, or there is none when theirs ends.</summary>
    EndOutlastsApprover,

    /// <summary>The end is not in the future.</summary>
    EndInPast,

    /// <summary>The latest end the link allows has passed, so the link can give nothing.</summary>
    SuggestedEndPassed,
}

/// <summary>What a team is given on a site.</summary>
/// <param name="AccessEndsAt">When the access ends, in UTC; null for no end.</param>
/// <param name="StaffRule">Who decides which of the team's staff reach the site, a <see cref="TeamStaffRule"/> value.</param>
public sealed record TeamAccessGrant(
    Guid TenantId, IReadOnlyList<Guid> RoleIds, bool LimitTo24Hours, DateTime? AccessEndsAt, string StaffRule);

/// <summary>What approving an access link did: the access made, or why it was refused.</summary>
public sealed record TeamAccessApproval(Guid? AccessId, TeamAccessRefusal? Refusal);

/// <summary>Everything a team's access to a site gives, as an owner sets it in place of what it gave.</summary>
/// <param name="AccessEndsAt">When the access ends, in UTC; null for no end.</param>
public sealed record TeamAccessTerms(IReadOnlyList<Guid> RoleIds, bool LimitTo24Hours, DateTime? AccessEndsAt)
{
    /// <summary>The terms the owner saw and changed into these. Null to set these whole.</summary>
    public TeamAccessTerms? Read { get; init; }

    /// <summary>
    /// What the owner's change leaves when <paramref name="current"/> is stored: a limit or an end they did not change
    /// stays as it is stored, and so does each role they neither added nor removed
    /// (<see cref="PermissionEdit.RolesOnto"/>). To save no end takes away the end they saw. When that one had passed
    /// (<paramref name="readHadEnded"/>) the editor shows none, so another end set since stays.
    /// </summary>
    public TeamAccessTerms Onto(TeamAccessTerms current, bool readHadEnded) =>
        Read is not { } read
            ? this
            : new TeamAccessTerms(
                PermissionEdit.RolesOnto(current.RoleIds, read.RoleIds, RoleIds),
                LimitTo24Hours == read.LimitTo24Hours ? current.LimitTo24Hours : LimitTo24Hours,
                AccessEndsAt == read.AccessEndsAt
                || (readHadEnded && AccessEndsAt is null && current.AccessEndsAt != read.AccessEndsAt)
                    ? current.AccessEndsAt
                    : AccessEndsAt);
}

/// <summary>
/// What an owner's edit of a team's access to their site found: <paramref name="Refusal"/> says why the new
/// terms were refused when <paramref name="Decision"/> is <see cref="OwnerDecision.Decided"/>, and is null
/// when they were saved or changed nothing.
/// </summary>
public sealed record TeamAccessEdit(OwnerDecision Decision, TeamAccessRefusal? Refusal);

/// <summary>A team with access to a site, as the site reads it.</summary>
/// <param name="HasEnded">Whether <paramref name="AccessEndsAt"/> has passed.</param>
/// <param name="ApprovedBySubjectId">Who approved it; null once that subject is deleted.</param>
/// <param name="StaffRule">Who decides which of the team's staff reach the site, a <see cref="TeamStaffRule"/> value.</param>
/// <param name="StaffReach">Which people the team's staff reach, a <see cref="TeamStaffReach"/> value.</param>
/// <param name="Staff">The team's staff, each with whether the site approved them.</param>
public sealed record TenantTeamAccess(
    Guid TeamId,
    string TeamName,
    IReadOnlyList<TenantTeamAccessRole> Roles,
    bool LimitTo24Hours,
    DateTime? AccessEndsAt,
    bool HasEnded,
    Guid? ApprovedBySubjectId,
    string? ApprovedByName,
    DateTime GivenAt,
    string StaffRule,
    string StaffReach,
    IReadOnlyList<TenantTeamStaff> Staff)
{
    /// <summary>Whether the caller the access was read for is not an owner of the site, so may not stop it. False when read for no caller.</summary>
    public bool OnlyOwnersMayStop { get; init; }
}

/// <summary>A staff member of a team with access to a site, as the site reads them.</summary>
/// <param name="Status">Whether the site approved them, a <see cref="TeamSiteStaffStatus"/> value.</param>
/// <param name="HasEnded">Whether <see cref="TeamStaffNarrowing.EndsAt"/> has passed.</param>
/// <param name="RoleCeilingName">The name of <see cref="TeamStaffNarrowing.RoleCeilingSlug"/>; null when there is no ceiling.</param>
/// <param name="Blocked">
/// Whether the site stopped them reaching it through any team, so <paramref name="Status"/> gives nothing
/// while the stop stands.
/// </param>
/// <param name="OutsideTeamGroups">
/// Whether the team narrows to groups (<see cref="TeamStaffReach.TheirGroups"/>) and they share none of its
/// groups with the site, so <paramref name="Status"/> gives nothing until the team puts them in one.
/// </param>
public sealed record TenantTeamStaff(
    Guid SubjectId, string DisplayName, string Status, TeamStaffNarrowing Narrowing, bool HasEnded, string? RoleCeilingName,
    bool Blocked, bool OutsideTeamGroups);

/// <summary>A person a site stopped reaching it through any team, as the site reads the stop.</summary>
/// <param name="DisplayName">The person's name.</param>
/// <param name="BlockedAt">When the stop was set, in UTC.</param>
/// <param name="BlockedBySubjectId">The owner who set it; null once that subject is deleted.</param>
/// <param name="BlockedByName">The name of that owner; null once that subject is deleted.</param>
public sealed record TenantTeamStaffBlock(
    Guid SubjectId, string DisplayName, DateTime BlockedAt, Guid? BlockedBySubjectId, string? BlockedByName);

/// <summary>
/// What an owner's decision at their site found: about a team's access to it, or about the team's staff there.
/// </summary>
public enum OwnerDecision
{
    Decided,

    /// <summary>
    /// The team has no access to the site, or the subject is not its staff; for a stop, the subject is staff
    /// of no team with access to the site.
    /// </summary>
    NotFound,

    /// <summary>The caller holds no direct reason in force on the site, so gives nothing.</summary>
    AccessFromTeam,

    /// <summary>The caller's direct reason on the site does not hold the owner role.</summary>
    NotOwner,

    /// <summary>The site trusts the team's whole staff (<see cref="TeamStaffRule.TeamTrusted"/>), so no owner decides about one of them.</summary>
    TeamTrusted,
}

/// <summary>A role a team's access gives.</summary>
public sealed record TenantTeamAccessRole(Guid Id, string Name, string Slug);

/// <summary>Who approved a team's access to a site that still exists, and the team's current name.</summary>
public sealed record TeamAccessApprover(Guid TenantId, Guid SubjectId, string TeamName);

/// <summary>
/// The signed-in person approving a link, and the credential they present: its own
/// <paramref name="Scopes"/>, ignored for an interactive session, and whether it itself reads only the
/// last 24 hours.
/// </summary>
public sealed record TeamAccessApproverCredential(
    Guid SubjectId, Authorization.AuthType AuthType, IReadOnlySet<string> Scopes, bool LimitTo24Hours);

/// <summary>
/// A team the instance keeps itself, with no manager: its groups, one staff member, and the sites it follows. Nobody
/// approves it, so it is only ever for synthetic sites.
/// </summary>
/// <param name="TeamId">The team as provisioned before; null, or one that no longer exists, for a new team.</param>
public sealed record TeamProvision(
    Guid? TeamId, string Name, IReadOnlyList<string> Groups, Guid StaffSubjectId, IReadOnlyList<TeamProvisionSite> Sites);

/// <summary>A site a <see cref="TeamProvision"/> follows: the seed role its access gives, and the team's groups the site is in.</summary>
public sealed record TeamProvisionSite(Guid TenantId, string RoleSlug, bool LimitTo24Hours, IReadOnlyList<string> Groups);
