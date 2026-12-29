using System.Text.Json.Serialization;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Models.Identity;

/// <summary>
/// A row of <c>tenant_members</c> with the subject it belongs to and the tenant roles it holds.
/// </summary>
/// <param name="HomeServer">The address of a remote account's home server; null for a local account.</param>
/// <param name="IsPlatformAdmin">The subject's platform-admin flag, read as false for an account not of this server.</param>
public sealed record TenantMemberRecord(
    Guid Id,
    Guid TenantId,
    Guid SubjectId,
    string? SubjectName,
    string? SubjectUsername,
    bool SubjectIsActive,
    bool IsSystemSubject,
    bool IsDemoSubject,
    SubjectKind SubjectKind,
    string? HomeServer,
    bool IsPlatformAdmin,
    bool HasConfirmedEmail,
    IReadOnlyList<TenantMemberRoleRecord> Roles,
    IReadOnlyList<string>? DirectPermissions,
    string? Label,
    string? Username,
    bool LimitTo24Hours,
    DateTime? AccessEndsAt,
    DateTime? LastUsedAt,
    Guid? CreatedFromInviteId,
    DateTime SysCreatedAt,
    IReadOnlyList<TenantMemberReasonRecord> Reasons)
{
    /// <summary>The pause of the membership; null when it is not paused.</summary>
    public MembershipPause? Pause { get; init; }

    /// <summary>Whether the member holds a reason from a team, beside a direct one or not, in force or not.</summary>
    public bool IsOfTeam => HeldReasons.Any(r => r.Kind == MembershipReasonKind.Team);

    /// <summary>
    /// The reasons the member holds, as the writer reads them: one direct reason equal to the row when
    /// every stored reason is direct or none is stored, since the row wins over a direct reason
    /// (<c>MembershipReasons.AlignWithRow</c>); otherwise the stored reasons.
    /// </summary>
    public IReadOnlyList<TenantMemberReasonRecord> HeldReasons =>
        Reasons.All(r => r.Kind == MembershipReasonKind.Direct)
            ? [new TenantMemberReasonRecord(MembershipReasonKind.Direct, null, Roles, DirectPermissions, LimitTo24Hours, AccessEndsAt)]
            : Reasons;

    /// <summary>
    /// The reason the member was let in on the tenant itself; null when they hold access only through
    /// a team, which the member management actions refuse to change (<see cref="OwnerGuardedChange.FromTeam"/>).
    /// </summary>
    public TenantMemberReasonRecord? DirectReason => HeldReasons.FirstOrDefault(r => r.Kind == MembershipReasonKind.Direct);

    /// <summary>The permissions every held reason but the direct one gives, which no edit of the direct reason takes away.</summary>
    public IEnumerable<string> PermissionsBesideDirect =>
        HeldReasons.Where(r => r.Kind != MembershipReasonKind.Direct).SelectMany(r => r.EffectivePermissions(SubjectKind));

    /// <summary>
    /// The union of the roles' permissions and the direct permissions, leaving out
    /// <paramref name="excludingRoleId"/>, as they count for the member's account (<see cref="MemberPermissions.Effective"/>).
    /// </summary>
    public IEnumerable<string> EffectivePermissions(Guid? excludingRoleId = null) =>
        MemberPermissions.Effective(
            Roles.Where(r => r.RoleId != excludingRoleId).Select(r => r.Permissions),
            DirectPermissions,
            SubjectKind);

    /// <summary>
    /// What a caller who changes the membership is judged against: the row together with every held
    /// reason, one that has ended too, since a later end date brings back what it gives.
    /// </summary>
    public MemberHeldAccess HeldAccess =>
        new(
            EffectivePermissions().Concat(HeldReasons.SelectMany(r => r.EffectivePermissions(SubjectKind))).ToHashSet(),
            LimitTo24Hours && HeldReasons.All(r => r.LimitTo24Hours));

    /// <summary>
    /// The Public member with the history limit its link has. A link that is off counts as one with the 24-hour
    /// limit, whatever limit is stored, since turning it on writes that limit.
    /// </summary>
    public TenantMemberRecord WithLimitOfLink(bool linkOn) => linkOn ? this : this with { LimitTo24Hours = true };

    /// <summary>Whether the membership's effective permissions satisfy <paramref name="required"/>.</summary>
    public bool Holds(string required) =>
        Scope.Satisfies(Scope.NormalizeMemberPermissions(EffectivePermissions()), required);

    /// <summary>Whether the member owns the tenant (<see cref="TenantOwnership"/>).</summary>
    public bool IsOwner => TenantOwnership.Holds(SubjectKind, Roles.Select(r => r.Slug));
}

/// <summary>All a membership holds, in force or not (<see cref="TenantMemberRecord.HeldAccess"/>).</summary>
/// <param name="Permissions">Every permission the row or a reason gives.</param>
/// <param name="LimitTo24Hours">Whether the row and every reason have the 24-hour limit.</param>
public sealed record MemberHeldAccess(IReadOnlySet<string> Permissions, bool LimitTo24Hours)
{
    /// <summary>
    /// Whether the member can read more than the last 24 hours: no limit, or permissions the limit does
    /// not apply to (<see cref="MemberScopeResolver.IsExemptFromHistoryClamp"/>).
    /// </summary>
    public bool ReadsFullHistory => !LimitTo24Hours || MemberScopeResolver.IsExemptFromHistoryClamp(Permissions);
}

/// <summary>One stored reason a membership holds its access, with the roles it gives.</summary>
/// <param name="Kind">A <see cref="MembershipReasonKind"/>.</param>
/// <param name="Team">
/// For a team reason, the team whose access to the member's tenant gives it, when the reader can see
/// that access; null for a direct reason and for a team reason whose access is not of the member's tenant.
/// </param>
/// <param name="AccessEndsAt">When the reason ends, in UTC; null when it does not.</param>
public sealed record TenantMemberReasonRecord(
    string Kind,
    MemberReasonTeam? Team,
    IReadOnlyList<TenantMemberRoleRecord> Roles,
    IReadOnlyList<string>? DirectPermissions,
    bool LimitTo24Hours,
    DateTime? AccessEndsAt)
{
    /// <summary>
    /// The union of the reason's roles' permissions and its direct permissions, as they count for the
    /// member's account of <paramref name="kind"/> (<see cref="MemberPermissions.Effective"/>).
    /// </summary>
    public IEnumerable<string> EffectivePermissions(SubjectKind kind) =>
        MemberPermissions.Effective(Roles.Select(r => r.Permissions), DirectPermissions, kind);

    /// <summary>Whether the reason makes a member whose account is of <paramref name="kind"/> an owner (<see cref="TenantOwnership"/>).</summary>
    public bool OwnsFor(SubjectKind kind) => TenantOwnership.Holds(kind, Roles.Select(r => r.Slug));
}

/// <summary>The team a team reason comes from, by its current name.</summary>
public sealed record MemberReasonTeam(Guid Id, string Name);

/// <summary>A tenant role as held by a member.</summary>
public sealed record TenantMemberRoleRecord(Guid RoleId, string Name, string Slug, IReadOnlyList<string> Permissions);

/// <summary>A membership to store, with the roles it is assigned at once.</summary>
/// <param name="MadeBy">Who the membership's audit rows name as the actor.</param>
/// <param name="AccessEndsAt">When the membership ends, in UTC; null when it does not.</param>
public sealed record NewTenantMember(
    Guid TenantId,
    Guid SubjectId,
    IReadOnlyList<Guid> RoleIds,
    IReadOnlyList<string>? DirectPermissions = null,
    string? Label = null,
    string? Username = null,
    bool LimitTo24Hours = false,
    Guid? CreatedFromInviteId = null,
    MembershipMadeBy MadeBy = MembershipMadeBy.Caller,
    DateTime? AccessEndsAt = null)
{
    /// <summary>
    /// How the subject came to be a member, as its joined row records it. Required, so a caller cannot
    /// record a join it did not make.
    /// </summary>
    public required MembershipJoinHow How { get; init; }

    /// <summary>The subject who let them in: the invite's maker, or the approver of a request; null otherwise.</summary>
    public required Guid? By { get; init; }

    /// <summary>The pause the membership starts with, for one that replaces a paused one; null otherwise.</summary>
    public MembershipPause? Pause { get; init; }
}

/// <summary>
/// The pause of a membership: since when, in UTC, and who paused it, null for a credential held to no membership.
/// </summary>
public sealed record MembershipPause(DateTime At, Guid? By);

/// <summary>How a subject became a member of a tenant.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MembershipJoinHow>))]
public enum MembershipJoinHow
{
    /// <summary>They accepted an invite.</summary>
    Invite,

    /// <summary>Their membership request or access request was approved.</summary>
    Request,

    /// <summary>A manager or a platform administrator added them, with no invite or request.</summary>
    Direct,

    /// <summary>They are the owner the tenant was created or set up with.</summary>
    Setup,

    /// <summary>The platform added them: the Public and device subjects, the demo member, a dev restore.</summary>
    System,

    /// <summary>They are staff of a team the site gave access to.</summary>
    Team,
}

/// <summary>How a subject stopped being a member of a tenant.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MembershipEndHow>))]
public enum MembershipEndHow
{
    /// <summary>Someone else removed them.</summary>
    Removed,

    /// <summary>They removed themselves.</summary>
    Left,

    /// <summary>Their account was deleted.</summary>
    AccountDeleted,

    /// <summary>The membership had ended and was replaced when they joined again.</summary>
    Replaced,

    /// <summary>
    /// The platform removed them: the demo reset, a dev snapshot import, or setup adoption passing their
    /// membership to another subject.
    /// </summary>
    System,

    /// <summary>They stopped being staff of a team the site gave access to, or the team's access stopped.</summary>
    Team,
}

/// <summary>Who made a membership, as its audit rows record it.</summary>
public enum MembershipMadeBy
{
    /// <summary>The scope's audit actor.</summary>
    Caller,

    /// <summary>
    /// The member's own subject, for a membership made before the person has a session: the invitee
    /// accepting an invite, the owner a first-run setup creates, or the owner redeeming a
    /// tenant-creation invite.
    /// </summary>
    Member,

    /// <summary>The platform, for a membership every tenant is given when it is created.</summary>
    System,
}

/// <summary>A row of <c>tenant_roles</c>, with how many members hold it.</summary>
public sealed record TenantRoleRecord(
    Guid Id,
    Guid TenantId,
    string Name,
    string Slug,
    string? Description,
    IReadOnlyList<string> Permissions,
    bool IsSystem,
    int MemberCount,
    DateTime SysCreatedAt);

public sealed record NewTenantRole(
    Guid TenantId,
    string Name,
    string Slug,
    string? Description,
    IReadOnlyList<string> Permissions,
    bool IsSystem);

/// <param name="Permissions">The role's whole permission set after the edit.</param>
public sealed record TenantRoleEdit(string Name, string Slug, string? Description, IReadOnlyList<string> Permissions)
{
    /// <summary>
    /// The role the edit was made from, so the write applies only the change from it: a name or a description equal
    /// to the one read stays as it is stored, and so does each permission the edit neither adds nor removes
    /// (<see cref="PermissionEdit.Onto"/>). Null to write the edit as it is.
    /// </summary>
    public TenantRoleRead? Read { get; init; }

    /// <summary>
    /// Whether the editor may make the edit to a role that holds the permissions it is given, asked under the locks of
    /// the write. Null asks nothing.
    /// </summary>
    public Func<IReadOnlyList<string>, bool>? Allows { get; init; }
}

/// <summary>What an editor of a role saw of it.</summary>
public sealed record TenantRoleRead(string Name, string? Description, IReadOnlyList<string> Permissions);

/// <summary>What an edit of a member's direct permissions found.</summary>
public enum DirectPermissionEditOutcome
{
    Changed,

    /// <summary>There is no such membership, or it holds no direct reason.</summary>
    NotFound,

    /// <summary>The direct reason has no role, and the edit would leave it with no permission either.</summary>
    LeavesNoAccess,
}

/// <summary>What a role edit or deletion found.</summary>
public enum RoleChangeOutcome
{
    Changed,
    NotFound,

    /// <summary>A team's access gives the role, which may then be neither deleted nor given a permission that runs the site.</summary>
    HeldByTeam,

    /// <summary>A team's access gives the role, and only an owner of the site may make this change to its permissions.</summary>
    HeldByTeamOwnerOnly,

    /// <summary>A member holds no permission but those the role gives, so it may not be deleted.</summary>
    LeavesMembersWithNone,

    /// <summary>The editor may not make the edit to the role as it is now (<see cref="TenantRoleEdit.Allows"/>).</summary>
    NotAllowed,
}

/// <summary>What a role edit found, and the role after it when it changed.</summary>
public sealed record TenantRoleUpdate(RoleChangeOutcome Outcome, TenantRoleRecord? Role);

/// <summary>A row of <c>membership_requests</c>.</summary>
public sealed record MembershipRequestRecord(
    Guid Id,
    Guid TenantId,
    Guid SubjectId,
    string? Message,
    string Status,
    Guid? DecidedBySubjectId,
    DateTime? DecidedAt,
    IReadOnlyList<Guid>? RoleIds,
    DateTime CreatedAt)
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Denied = "denied";
}

public sealed record NewMembershipRequest(Guid TenantId, Guid SubjectId, string? Message, DateTime CreatedAt);

/// <summary>The outcome written onto a pending request.</summary>
public sealed record MembershipRequestDecision(string Status, Guid? DecidedBySubjectId, DateTime DecidedAt, IReadOnlyList<Guid>? RoleIds);

/// <summary>One of a subject's memberships with the tenant it is of.</summary>
public sealed record SubjectMembership(TenantRecord Tenant, TenantMemberRecord Membership);

/// <summary>
/// What the setup gate decides from. Null is read when the tenant has no member.
/// </summary>
/// <param name="HasCredentials">Whether any member holds a passkey or an identity at any provider,
/// enabled or not (<c>SetupCredentialFilter</c>). Until one does the site is in first-run setup.</param>
/// <param name="RecoveryMode">Whether the site is in recovery mode, as
/// <c>ITenantMembershipRepository.ReadSetupGateAsync</c> decides it. A site with a stuck member that
/// is not in recovery mode keeps serving; whether a given administrator may recover a given member
/// is decided when they try.</param>
public sealed record SetupGate(bool HasCredentials, bool RecoveryMode);

/// <summary>A member who holds no passkey and no working OIDC identity.</summary>
public sealed record OrphanedMember(Guid SubjectId, string Name, string? Username);

/// <summary>A platform admin's membership, in the tenant it belongs to.</summary>
public sealed record PlatformAdminMembership(Guid SubjectId, Guid TenantId, string Slug, string DisplayName);

/// <summary>
/// Each platform admin once, in the active tenant they joined first, beside how many active
/// platform admins there are, so the caller can tell how many have no tenant to be told in.
/// </summary>
public sealed record PlatformAdminDirectory(IReadOnlyList<PlatformAdminMembership> Memberships, int ActivePlatformAdmins);

/// <summary>A change to what a member's direct reason gives, made as a whole or not at all. A part it does not name stays as it is.</summary>
public sealed record MemberChange
{
    public IReadOnlyCollection<Guid> RemovedRoleIds { get; init; } = [];

    public IReadOnlyCollection<Guid> AddedRoleIds { get; init; } = [];

    /// <summary>Null leaves the direct permissions as they are.</summary>
    public MemberPermissionsChange? DirectPermissions { get; init; }

    /// <summary>Null leaves the 24-hour limit as it is.</summary>
    public bool? LimitTo24Hours { get; init; }

    /// <summary>Null leaves the end as it is; an end of null clears it.</summary>
    public MemberAccessEnd? AccessEnd { get; init; }

    /// <summary>What of the change <paramref name="direct"/> does not give already; null when that is nothing.</summary>
    public MemberChange? Beyond(TenantMemberReasonRecord direct)
    {
        var roles = direct.Roles.Select(r => r.RoleId).ToHashSet();
        var permissions = direct.DirectPermissions ?? [];
        var left = this with
        {
            RemovedRoleIds = [.. RemovedRoleIds.Where(roles.Contains)],
            AddedRoleIds = [.. AddedRoleIds.Where(id => !roles.Contains(id))],
            DirectPermissions = DirectPermissions is { } edit && !permissions.ToHashSet().SetEquals(edit.Onto(permissions)) ? edit : null,
            LimitTo24Hours = LimitTo24Hours == direct.LimitTo24Hours ? null : LimitTo24Hours,
            AccessEnd = AccessEnd is { } end && end.EndsAt != direct.AccessEndsAt ? end : null,
        };
        return left is
        {
            RemovedRoleIds.Count: 0, AddedRoleIds.Count: 0, DirectPermissions: null, LimitTo24Hours: null, AccessEnd: null,
        }
            ? null
            : left;
    }
}

/// <summary>An edit of direct permissions from what the editor read to the whole set they asked for.</summary>
public sealed record MemberPermissionsChange(IReadOnlyList<string> Read, IReadOnlyList<string> Wanted)
{
    /// <summary>The set the edit leaves when <paramref name="current"/> is stored (<see cref="PermissionEdit.Onto"/>).</summary>
    public IReadOnlyList<string> Onto(IReadOnlyList<string> current) => PermissionEdit.Onto(current, Read, Wanted);
}

/// <param name="EndsAt">When the direct reason ends, in UTC; null when it does not.</param>
public sealed record MemberAccessEnd(DateTime? EndsAt);

/// <summary>What a <see cref="MemberChange"/> is judged on.</summary>
/// <param name="Member">The member, who holds a direct reason, before the change.</param>
/// <param name="AddedRolePermissions">The permissions of each role the change adds; a role the tenant does not have is not in it.</param>
/// <param name="Now">The instant the change is made at.</param>
/// <param name="ShareLinkOff">The member is the Public member of a share link that is off, which has nothing to change.</param>
public sealed record MemberChangeBasis(
    TenantMemberRecord Member, IReadOnlyList<IReadOnlyList<string>> AddedRolePermissions, DateTime Now, bool ShareLinkOff);

/// <summary>What removing a membership's direct reason did.</summary>
/// <param name="Outcome">Whether it was removed, or why not.</param>
/// <param name="MembershipKept">Whether the membership stays for another reason; false when it went with the direct reason.</param>
/// <param name="AccessEndLoweredTo">
/// The end the membership that stays now has when that is earlier than the one it had, or it had none; null
/// when the end was left as it was or the membership did not stay. What the member made outlives that end
/// until it is capped there.
/// </param>
public sealed record DirectReasonRemoval(OwnerGuardedChange Outcome, bool MembershipKept, DateTime? AccessEndLoweredTo);

/// <summary>What setting a membership's access end did.</summary>
/// <param name="Outcome">Whether it was set, or why not.</param>
/// <param name="AccessEndLoweredTo">
/// The end the membership now has when that is earlier than the one it had, or it had none; null when the
/// end was widened, cleared or left as it was. What the member made outlives that end until it is capped there.
/// </param>
public sealed record AccessEndChange(OwnerGuardedChange Outcome, DateTime? AccessEndLoweredTo);

/// <summary>What pausing or resuming a membership did.</summary>
public enum MemberPauseOutcome
{
    /// <summary>The membership is as asked, also when it already was.</summary>
    Done,

    NotFound,

    /// <summary>The caller may not pause or resume the member as they are now, so nothing was changed.</summary>
    NotAllowed,

    /// <summary>The member is an owner, who cannot be paused.</summary>
    Owner,

    /// <summary>The member is a system subject, which cannot be paused.</summary>
    SystemSubject,

    /// <summary>The member reaches the site through a team, and the caller is not an owner of it.</summary>
    OwnerOnly,
}

/// <summary>What a membership change that may not leave the tenant without an owner found.</summary>
public enum OwnerGuardedChange
{
    Changed,
    NotFound,
    LastOwner,

    /// <summary>
    /// The change would leave an owner's membership with an end date: an end date set on an owner,
    /// or the owner role given to a membership that has one.
    /// </summary>
    OwnerAccessEnds,

    /// <summary>
    /// The member holds no direct reason: what they hold comes from a team's access to the tenant,
    /// which only stopping the team's access changes.
    /// </summary>
    FromTeam,

    /// <summary>The caller may not make the change to the member as they are now, so nothing was changed.</summary>
    NotAllowed,
}
