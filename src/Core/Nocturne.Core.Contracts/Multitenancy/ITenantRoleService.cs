using System.Diagnostics.CodeAnalysis;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;

namespace Nocturne.Core.Contracts.Multitenancy;

/// <summary>
/// Manages tenant-scoped roles: CRUD for custom roles and seeding of system roles
/// (owner, member, follower). Each role carries a set of permission strings.
/// </summary>
/// <seealso cref="ITenantService"/>
/// <seealso cref="IMemberInviteService"/>
public interface ITenantRoleService
{
    /// <summary>
    /// Every role of <paramref name="tenantId"/>, each marked with whether
    /// <paramref name="granterScopes"/> could confer it.
    /// </summary>
    Task<List<TenantRoleDto>> GetRolesAsync(
        Guid tenantId, IReadOnlyCollection<string> granterScopes, CancellationToken ct = default);

    /// <summary>
    /// The roles of <paramref name="tenantId"/> that <paramref name="granterScopes"/> could confer:
    /// exactly those for which <see cref="ValidateRoleGrantAsync"/> succeeds.
    /// </summary>
    Task<List<TenantRoleDto>> GetAssignableRolesAsync(
        Guid tenantId, IReadOnlyCollection<string> granterScopes, CancellationToken ct = default);

    /// <summary>
    /// Who holds the roles of <paramref name="tenantId"/>, from one read of its members and, for a caller
    /// whose access ends at <paramref name="callerEnd"/> or who gives only the last 24 hours
    /// (<paramref name="callerLimited"/>), its invites. See <see cref="RoleHolders"/>.
    /// </summary>
    Task<RoleHolders> GetRoleHoldersAsync(
        Guid tenantId, DateTime? callerEnd, bool callerLimited, CancellationToken ct = default);

    /// <summary>
    /// Returns a role by its ID within <paramref name="tenantId"/>, or null if the tenant has
    /// no such role. A role ID belonging to another tenant resolves to null.
    /// </summary>
    Task<TenantRoleDto?> GetRoleByIdAsync(
        Guid tenantId, Guid roleId, IReadOnlyCollection<string> granterScopes, CancellationToken ct = default);

    /// <summary>
    /// Creates a new custom role with the specified permissions. A name whose slug is reserved or
    /// already used by another role of the tenant is refused with <see cref="SaveRoleResult"/>.
    /// </summary>
    Task<SaveRoleResult> CreateRoleAsync(
        Guid tenantId,
        string name,
        string? description,
        List<string> permissions,
        IReadOnlyCollection<string> granterScopes,
        CancellationToken ct = default);

    /// <summary>
    /// Updates a role's name, description, and permissions. Returns null when
    /// <paramref name="tenantId"/> has no role with that ID. A new name whose slug is reserved or
    /// already used by another role of the tenant is refused with <see cref="SaveRoleResult"/>; a
    /// name that keeps the role's own slug is not. <paramref name="editor"/> is the member
    /// making the edit: only an owner may change the permissions of a role a team holds. Null is a caller held to
    /// no membership, which may remove a permission from such a role but not add one.
    /// <paramref name="read"/> is the role the edit was made from, so the write applies only the change from it to
    /// what is stored by then (<see cref="TenantRoleEdit.Read"/>), once <paramref name="allows"/> lets it
    /// (<see cref="TenantRoleEdit.Allows"/>).
    /// </summary>
    /// <exception cref="CallerAccessLoweredException"><paramref name="editor"/> holds less than the request judged the edit on.</exception>
    Task<SaveRoleResult?> UpdateRoleAsync(
        Guid tenantId,
        Guid roleId,
        string name,
        string? description,
        List<string> permissions,
        TenantRoleRead read,
        IReadOnlyCollection<string> granterScopes,
        CallerStanding? editor,
        Func<IReadOnlyList<string>, bool>? allows,
        CancellationToken ct = default);

    /// <summary>
    /// Deletes a role. Refused for the owner role, for a role a team has, and when a member would be left
    /// with no permissions. A role ID belonging to another tenant is reported as not found.
    /// <paramref name="caller"/> is the member who deletes it; null for a caller held to no membership.
    /// </summary>
    /// <exception cref="CallerAccessLoweredException"><paramref name="caller"/> holds less than the request judged the deletion on.</exception>
    Task<DeleteRoleResult> DeleteRoleAsync(
        Guid tenantId, Guid roleId, CallerStanding? caller, CancellationToken ct = default);

    /// <summary>Creates the default system roles (owner, member, follower) for a newly provisioned tenant.</summary>
    Task SeedRolesForTenantAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>
    /// Returns the combined set of permissions a member has through their roles and direct grants,
    /// or an empty set when the membership does not resolve. Keyed on the membership id alone, so
    /// the caller must have established that the id belongs to its tenant.
    /// </summary>
    Task<List<string>> GetEffectivePermissionsAsync(Guid memberId, CancellationToken ct = default);

    /// <summary>
    /// The permissions the roles in <paramref name="roleIds"/> confer on <paramref name="tenantId"/>.
    /// Ids that name no role of the tenant contribute nothing.
    /// </summary>
    Task<List<string>> GetRolePermissionsAsync(
        Guid tenantId, IReadOnlyCollection<Guid> roleIds, CancellationToken ct = default);

    /// <summary>
    /// Checks that every id in <paramref name="roleIds"/> names a role of
    /// <paramref name="tenantId"/>, and that <paramref name="granterScopes"/> already holds every
    /// permission those roles confer.
    /// </summary>
    /// <remarks>
    /// The single entry point for conferring a role, so that no conferring path can be added
    /// without both checks. Assigning a role hands out its permissions, so the grant ceiling that
    /// applies to a direct permission edit applies here too: the Administrator seed role holds
    /// <c>members.manage</c> and <c>roles.manage</c>, which without the ceiling is enough to attach
    /// the Owner role to a chosen subject and reach <c>*</c>.
    /// </remarks>
    /// <param name="tenantId">The tenant whose roles may be conferred.</param>
    /// <param name="roleIds">The roles being conferred. An empty set is valid.</param>
    /// <param name="granterScopes">
    /// The caller's resolved scopes. Passed rather than read so a background or service caller has
    /// to name the authority it is acting on. <see cref="Scope"/> atoms are a subset of
    /// the member-grantable scope vocabulary, so a resolved scope set is a valid granter set.
    /// </param>
    /// <param name="ct">Stops the read.</param>
    Task<RoleGrantValidation> ValidateRoleGrantAsync(
        Guid tenantId,
        IReadOnlyCollection<Guid> roleIds,
        IReadOnlyCollection<string> granterScopes,
        CancellationToken ct = default);
}

/// <summary>
/// Outcome of <see cref="ITenantRoleService.ValidateRoleGrantAsync"/>. A refusal always carries a
/// <see cref="RoleGrantRefusal"/>.
/// </summary>
public sealed record RoleGrantValidation
{
    /// <summary>A role id does not belong to the tenant.</summary>
    public const string ForeignRole = "role_not_in_tenant";

    /// <summary>The roles confer a permission the caller does not hold.</summary>
    public const string ExceedsGranter = GrantCeilingViolation.ExceedsGranter;

    private RoleGrantValidation(RoleGrantRefusal? refusal) => Refusal = refusal;

    public static RoleGrantValidation Valid { get; } = new((RoleGrantRefusal?)null);

    /// <summary>Why the grant was refused; null when it is valid.</summary>
    public RoleGrantRefusal? Refusal { get; }

    [MemberNotNullWhen(false, nameof(Refusal))]
    public bool Ok => Refusal is null;

    public static RoleGrantValidation Refused(string code, string description) =>
        new(new RoleGrantRefusal(code, description));

    /// <summary>
    /// The check of <see cref="ITenantRoleService.ValidateRoleGrantAsync"/> on roles already read.
    /// </summary>
    /// <param name="roleIds">The roles being conferred.</param>
    /// <param name="permissionSets">The permissions of each of them the tenant has, one set a role.</param>
    /// <param name="granterScopes">As on <see cref="ITenantRoleService.ValidateRoleGrantAsync"/>.</param>
    public static RoleGrantValidation Of(
        IReadOnlyCollection<Guid> roleIds,
        IReadOnlyCollection<IReadOnlyList<string>> permissionSets,
        IReadOnlyCollection<string> granterScopes)
    {
        // Counted rather than compared by id: a duplicate id would otherwise pass a set comparison
        // while resolving fewer rows than requested.
        if (permissionSets.Count != roleIds.Distinct().Count())
            return Refused(ForeignRole, "One or more role IDs do not belong to this tenant.");

        return Scope.ValidateGrant(permissionSets.SelectMany(permissions => permissions), granterScopes) is { } exceeded
            ? Refused(exceeded.Code, exceeded.Description)
            : Valid;
    }
}

/// <summary>
/// Why a role grant was refused. Its fields mean what they mean on <see cref="GrantCeilingViolation"/>.
/// </summary>
public sealed record RoleGrantRefusal(string Code, string Description);

/// <summary>
/// The roles held, by group, for a caller whose access may end or be limited to the last 24 hours.
/// </summary>
/// <param name="HeldPast">Roles held by a member whose access outlasts the caller's, which includes the Public member since its access never ends. Empty for a caller whose access does not end.</param>
/// <param name="InvitedPast">Roles a live invite gives, where the invite's access outlasts the caller's. Empty for a caller whose access does not end.</param>
/// <param name="HeldByTeam">Roles a team's access gives, for any caller.</param>
public sealed record RoleHolders(
    HashSet<Guid> HeldPast, HashSet<Guid> InvitedPast, IReadOnlySet<Guid> HeldByTeam)
{
    /// <summary>
    /// Roles held by a member who reads full history (<see cref="MemberHeldAccess.ReadsFullHistory"/>), the
    /// Public member included, with the limit of its link (<see cref="TenantMemberRecord.WithLimitOfLink"/>).
    /// Empty for a caller who is not limited to the last 24 hours.
    /// </summary>
    public IReadOnlySet<Guid> HeldWithFullHistory { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// Roles a live invite gives without the 24-hour limit. Empty for a caller who is not limited to the
    /// last 24 hours.
    /// </summary>
    public IReadOnlySet<Guid> InvitedWithFullHistory { get; init; } = new HashSet<Guid>();
}

/// <summary>
/// Projection of a tenant role including its permission set and member count.
/// </summary>
/// <param name="Id">The role's id.</param>
/// <param name="Name">The name people see.</param>
/// <param name="Slug">The role's identifier within the tenant.</param>
/// <param name="Description">What the role is for, when it has a description.</param>
/// <param name="Permissions">The permission atoms the role gives.</param>
/// <param name="IsSystem">
/// Whether the role is one Nocturne gives every tenant. It keeps its slug when it is renamed.
/// </param>
/// <param name="MemberCount">How many members hold the role.</param>
/// <param name="SysCreatedAt">When the role was made, in UTC.</param>
/// <param name="CanGrant">
/// Whether the caller the role was read for may confer it: what
/// <see cref="ITenantRoleService.ValidateRoleGrantAsync"/> would say for this role alone.
/// </param>
/// <param name="OutlastsCaller">
/// Whether the caller the role was read for has an end date and a member whose access outlasts it
/// holds this role, so the caller may not change or delete it. Always false when read for no caller.
/// </param>
/// <param name="InviteOutlastsCaller">
/// Whether the caller has an end date and a live invite whose access outlasts it gives this role,
/// so the caller may not change or delete it. Always false when read for no caller.
/// </param>
public record TenantRoleDto(
    Guid Id,
    string Name,
    string Slug,
    string? Description,
    List<string> Permissions,
    bool IsSystem,
    int MemberCount,
    DateTime SysCreatedAt,
    bool CanGrant,
    bool OutlastsCaller = false,
    bool InviteOutlastsCaller = false
)
{
    public RoleAccessLevel? AccessLevel => RoleAccessLevels.Of(Permissions);

    /// <summary>
    /// Whether a team's access gives this role, so it may not be deleted or given a permission that
    /// runs the site (<see cref="Scope.IsDataOnly"/>).
    /// </summary>
    public bool HeldByTeam { get; init; }

    /// <summary>
    /// Whether a team's access gives this role and the caller it was read for is a member who is not an
    /// owner of the site, so the caller may neither add a permission to it nor remove one.
    /// </summary>
    public bool OnlyOwnersMayChangePermissions { get; init; }

    /// <summary>
    /// Whether a team's access gives this role and the caller it was read for is held to no membership (the
    /// instance key, platform access), so the caller may remove a permission from it but not add one.
    /// </summary>
    public bool OnlyOwnersMayAddPermissions { get; init; }

    /// <summary>
    /// Whether the caller the role was read for gives only the last 24 hours and a member with full
    /// history holds this role, so the caller may not change or delete it. Always false when read for no caller.
    /// </summary>
    public bool HeldWithFullHistory { get; init; }

    /// <summary>
    /// Whether the caller the role was read for gives only the last 24 hours and a live invite gives this
    /// role with full history, so the caller may not change or delete it. Always false when read for no caller.
    /// </summary>
    public bool InvitedWithFullHistory { get; init; }

    /// <summary>
    /// The permissions the caller may not give this role while a team holds it: the
    /// <see cref="Scope.AdministrativePermissions"/>, which no one may, and when
    /// <see cref="OnlyOwnersMayAddPermissions"/> every one the role does not already satisfy. Empty when no
    /// team holds the role.
    /// </summary>
    public IReadOnlyList<string> TeamRefusedPermissions { get; init; } = [];

    /// <summary>
    /// Whether the caller the role was read for may give it to a team: they may confer it, and it holds
    /// permissions for data only.
    /// </summary>
    public bool CanGiveToTeam { get; init; }

    /// <summary>
    /// Whether the role holds a permission the caller it was read for could not grant, so the caller may
    /// not delete it. Always false when read for no caller.
    /// </summary>
    public bool AboveCaller { get; init; }

    /// <summary>
    /// Every permission atom the caller the role was read for could not grant, so may neither add to the
    /// role nor remove from it.
    /// </summary>
    public IReadOnlyList<string> LockedPermissions { get; init; } = [];
}

/// <summary>
/// Outcome of creating or changing a role. A refusal always carries a <see cref="RoleChangeRefusal"/>.
/// </summary>
public sealed record SaveRoleResult
{
    /// <summary>Another role of the tenant already has this name's slug.</summary>
    public const string NameTaken = "role_name_taken";

    /// <summary>The slug belongs to a seed role, whether or not the tenant still holds it.</summary>
    public const string NameReserved = "role_name_reserved";

    /// <summary>
    /// A team's access gives the role, and the change would give it a permission that runs the site,
    /// or delete it.
    /// </summary>
    public const string RoleHeldByTeam = "role_held_by_team";

    /// <summary>A team's access gives the role, and only an owner of the site may make this change to its permissions.</summary>
    public const string RoleHeldByTeamOwnerOnly = "role_held_by_team_owner_only";

    private SaveRoleResult(TenantRoleDto? role, RoleChangeRefusal? refusal) => (Role, Refusal) = (role, refusal);

    /// <summary>The role as saved; null when the change was refused.</summary>
    public TenantRoleDto? Role { get; }

    /// <summary>Why the change was refused; null when the role was saved.</summary>
    public RoleChangeRefusal? Refusal { get; }

    [MemberNotNullWhen(true, nameof(Role))]
    [MemberNotNullWhen(false, nameof(Refusal))]
    public bool Ok => Refusal is null;

    public static SaveRoleResult Saved(TenantRoleDto role) => new(role, null);

    public static SaveRoleResult Taken { get; } =
        Refused(NameTaken, "A role with this name already exists.");

    public static SaveRoleResult Reserved { get; } =
        Refused(NameReserved, "This name is reserved.");

    public static SaveRoleResult HeldByTeam { get; } =
        Refused(RoleHeldByTeam, "A team has this role, so it can hold only permissions for data.");

    public static SaveRoleResult HeldByTeamOwnerOnly { get; } =
        Refused(RoleHeldByTeamOwnerOnly, "A team has this role, so only an owner can make this change.");

    /// <summary>The editor may not make the change to the role as it is now (<see cref="TenantRoleEdit.Allows"/>).</summary>
    public static SaveRoleResult NotAllowed { get; } =
        Refused("role_change_not_allowed", "You may not make this change to the role as it is now.");

    private static SaveRoleResult Refused(string code, string description) =>
        new(null, new RoleChangeRefusal(code, description));
}

/// <summary>Outcome of deleting a role. A refusal always carries a <see cref="RoleChangeRefusal"/>.</summary>
public sealed record DeleteRoleResult
{
    private DeleteRoleResult(RoleChangeRefusal? refusal) => Refusal = refusal;

    /// <summary>Why the role was not deleted; null when it was.</summary>
    public RoleChangeRefusal? Refusal { get; }

    [MemberNotNullWhen(false, nameof(Refusal))]
    public bool Ok => Refusal is null;

    public static DeleteRoleResult Deleted { get; } = new((RoleChangeRefusal?)null);

    public static DeleteRoleResult NotFound { get; } =
        Refused("role_not_found", "The specified role does not exist.");

    public static DeleteRoleResult OwnerProtected { get; } =
        Refused("owner_role_protected", "The owner role cannot be deleted.");

    /// <summary>A member holds no permission but those the role gives.</summary>
    public static DeleteRoleResult LeavesMembersWithNone { get; } =
        Refused(
            "members_would_lose_all_permissions",
            "Deleting this role would leave one or more members with no permissions.");

    public static DeleteRoleResult HeldByTeam { get; } =
        Refused(SaveRoleResult.RoleHeldByTeam, "A team has this role, so it cannot be deleted.");

    private static DeleteRoleResult Refused(string code, string description) =>
        new(new RoleChangeRefusal(code, description));
}

/// <summary>Why a role was not saved or deleted.</summary>
/// <param name="Code">The stable code the response carries.</param>
/// <param name="Description">The reason, in English, for the response's detail.</param>
public sealed record RoleChangeRefusal(string Code, string Description);
