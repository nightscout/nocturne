using System.Text.Json.Serialization;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Multitenancy;

/// <summary>
/// Core service for tenant lifecycle management: provisioning, configuration,
/// and membership administration. Tenants are the top-level isolation
/// boundary enforced via PostgreSQL Row Level Security.
/// </summary>
/// <seealso cref="ITenantAccessor"/>
/// <seealso cref="TenantContext"/>
/// <seealso cref="ITenantMemberService"/>
/// <seealso cref="ITenantRoleService"/>
public interface ITenantService
{
    /// <summary>
    /// <see cref="CreateWithOwnerAsync"/> for a caller with a session, whose audit actor is recorded
    /// as having made the owner membership.
    /// </summary>
    Task<TenantCreatedDto> CreateAsync(string slug, string displayName, Guid creatorSubjectId, CancellationToken ct = default);

    /// <summary>
    /// Creates a tenant with <paramref name="ownerSubjectId"/> as its owner, under the subject's own
    /// username when it has one, in one transaction: the tenant is created with its owner or not at
    /// all. It throws when no tenant was made, or when a commit that reported failure could not be
    /// checked: nothing that can fail runs after the commit, and a commit whose acknowledgement is
    /// lost is checked by the tenant's id, not run again. A caller that must know after a throw looks
    /// the tenant up by its slug and owner. The owner is recorded as having made their own membership.
    /// </summary>
    Task<TenantCreatedDto> CreateWithOwnerAsync(
        string slug, string displayName, Guid ownerSubjectId, CancellationToken ct = default);

    /// <summary>Creates a new tenant without assigning an owner.</summary>
    Task<TenantCreatedDto> CreateWithoutOwnerAsync(string slug, string displayName, CancellationToken ct = default);

    /// <summary>Re-seeds roles and public membership for an existing tenant after a data purge.</summary>
    Task SeedAfterResetAsync(Guid tenantId, CancellationToken ct = default);

    Task<List<TenantDto>> GetAllAsync(CancellationToken ct = default);

    /// <summary>Returns the tenant with its member list, or null if not found.</summary>
    Task<TenantDetailDto?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Whether <paramref name="subjectId"/> owns <paramref name="tenantId"/> (<see cref="Models.Authorization.TenantOwnership"/>),
    /// read from a membership pinned to that tenant; false when either is not found.
    /// </summary>
    Task<bool> IsOwnerAsync(Guid tenantId, Guid subjectId, CancellationToken ct = default);

    /// <summary>Updates a tenant's display name, active state, and access-request policy.</summary>
    /// <exception cref="TenantDeletionStartedException">It activates a tenant whose deletion has begun.</exception>
    Task<TenantDto> UpdateAsync(Guid id, string displayName, bool isActive, bool? allowAccessRequests = null, CancellationToken ct = default);

    Task<TenantSettingsDto> GetSettingsAsync(Guid id, CancellationToken ct = default);

    Task<TenantSettingsDto> SetAllowPublicDocsAsync(Guid id, bool allowPublicDocs, CancellationToken ct = default);

    /// <summary>Renames the tenant, leaving its slug and active state as they are.</summary>
    Task<TenantSettingsDto> SetDisplayNameAsync(Guid id, string displayName, CancellationToken ct = default);

    /// <summary>
    /// How long a tenant keeps its subdomain after a change before it may change again. Every
    /// change breaks the uploaders and followers on the old address, so a tenant cannot move
    /// repeatedly while its owner is still updating them.
    /// </summary>
    static readonly TimeSpan SlugChangeInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// Moves the tenant to the subdomain <paramref name="newSlug"/>, after the checks
    /// <see cref="ValidateSlugAsync(string, CancellationToken)"/> makes, at most once per
    /// <see cref="SlugChangeInterval"/>. The old subdomain stops resolving at once: nothing
    /// redirects from it.
    /// </summary>
    /// <returns>The refusal, or a valid result once the tenant has moved.</returns>
    Task<SlugValidationResult> ChangeSlugAsync(Guid id, string newSlug, CancellationToken ct = default);

    Task<PatientRelationship?> GetPatientRelationshipAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Records who the tenant is for, replacing any earlier answer. A caller other than the helper
    /// replacing <see cref="PatientRelationship.Helper"/> is the recipient answering, which marks
    /// the tenant handed over.
    /// </summary>
    Task SetPatientRelationshipAsync(
        Guid id, PatientRelationship relationship, Guid? callerId, CancellationToken ct = default);

    /// <summary>The glucose units the owner chose for the tenant, or null when none was chosen.</summary>
    Task<string?> GetDefaultGlucoseUnitsAsync(Guid id, CancellationToken ct = default);

    /// <summary>Records the owner's choice of tenant glucose units, "mg/dl" or "mmol".</summary>
    Task SetDefaultGlucoseUnitsAsync(Guid id, string units, CancellationToken ct = default);

    /// <summary>
    /// Permanently deletes a tenant and all associated data. A long history takes many commits, and a call that is
    /// cancelled or fails keeps what it deleted, so calling again finishes the deletion.
    /// </summary>
    /// <exception cref="KeyNotFoundException">There is no such tenant, as after a deletion that finished.</exception>
    Task DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Adds <paramref name="subjectId"/> to the tenant with its roles in one save. A person whose direct
    /// access has ended is added again, with nothing of what it gave. False when the subject was let in
    /// directly and that access has not ended, including when another request let them in in the meantime;
    /// any other failure throws. <paramref name="caller"/> is the member who adds them; null for a caller
    /// held to no membership.
    /// </summary>
    /// <exception cref="CallerAccessLoweredException"><paramref name="caller"/> holds less than the request judged the add on.</exception>
    /// <exception cref="Nocturne.Core.Models.Authorization.RemoteAccountAccessException">
    /// The subject has no account on this server and is given more than data access, or does not exist: an
    /// account that is not found is read as another server's (<see cref="Nocturne.Core.Models.Authorization.AccountOfThisServer"/>), whatever it is given.
    /// </exception>
    Task<bool> AddMemberAsync(Guid tenantId, Guid subjectId, List<Guid> roleIds, CallerStanding? caller, List<string>? directPermissions = null, string? label = null, bool limitTo24Hours = false, CancellationToken ct = default);

    /// <summary>
    /// Removes a subject's membership from the specified tenant. Refuses to remove a system
    /// subject's membership or the tenant's last owner; a membership that is already absent
    /// succeeds. Decided on the membership as it is when it is removed, so a person let in again after the
    /// caller read them loses the access they have then.
    /// </summary>
    /// <param name="tenantId">The tenant to remove them from.</param>
    /// <param name="subjectId">The subject whose membership is removed.</param>
    /// <param name="allows">
    /// Whether the caller may remove the member, as read under the locks the removal holds; false changes nothing.
    /// Null when nothing about the member bounds the caller.
    /// </param>
    /// <param name="caller">The member who removes them; null for a caller held to no membership.</param>
    /// <param name="ct">Stops the removal.</param>
    /// <exception cref="CallerAccessLoweredException"><paramref name="caller"/> holds less than the request judged the removal on.</exception>
    /// <returns>A refusal with no reason when <paramref name="allows"/> refused, which knows it.</returns>
    Task<MemberRemovalResult> RemoveMemberAsync(
        Guid tenantId, Guid subjectId, Func<TenantMemberRecord, bool>? allows, CallerStanding? caller,
        CancellationToken ct = default);

    /// <summary>
    /// Changes the roles, direct permissions, 24-hour limit and end date of a member's direct reason in one
    /// transaction: every part of <paramref name="change"/> or none. A part the member already has as asked
    /// writes nothing.
    /// </summary>
    /// <remarks>
    /// The same transaction brings the member's team reasons on the tenant into line, since an owner holds
    /// none: one who loses the owner role gains what the team's rows give, and one who gains it loses them.
    /// When a date is set, every live guest link and device credential the member made in the tenant that
    /// would outlive the membership's end, the sum of its reasons, has its expiry lowered to it, and so does
    /// the stop of every alert channel they added; when the sum has no end, none is. An expiry only ever
    /// shrinks: a later date lengthens none, and clearing the date changes none.
    /// The owner rules read the member as the whole change leaves them:
    /// <see cref="OwnerGuardedChange.LastOwner"/> and <see cref="OwnerGuardedChange.OwnerAccessEnds"/>.
    /// </remarks>
    /// <param name="tenantId">
    /// The tenant the member belongs to; a member of another tenant is not found.
    /// </param>
    /// <param name="memberId">The id of the membership, not of its subject.</param>
    /// <param name="change">The parts to change; a part it does not name stays as it is.</param>
    /// <param name="at">The instant the change is made at, which decides which grants are live; the clock's, read under the locks, when null.</param>
    /// <param name="allows">
    /// Whether the caller may make the change, on what is read under the locks it holds; false changes nothing
    /// and answers <see cref="OwnerGuardedChange.NotAllowed"/>. It also refuses a change that leaves the member
    /// with neither a role nor a direct permission. Null when nothing about the member bounds the caller.
    /// </param>
    /// <param name="caller">The member who makes the change; null for a caller held to no membership.</param>
    /// <param name="ct">Stops the change.</param>
    /// <exception cref="CallerAccessLoweredException"><paramref name="caller"/> holds less than the request judged the change on.</exception>
    Task<OwnerGuardedChange> ChangeMemberAsync(
        Guid tenantId, Guid memberId, MemberChange change, DateTime? at, Func<MemberChangeBasis, bool>? allows,
        CallerStanding? caller, CancellationToken ct = default);

    /// <summary>
    /// Pauses all access of a member to a tenant, direct and through teams, or resumes it. A pause revokes and changes
    /// nothing they hold: it stands until a resume, whatever else about the membership changes meanwhile. A member who
    /// is already as asked is left as they are, with no history row.
    /// </summary>
    /// <remarks>
    /// An owner and a system subject cannot be paused. A member with a reason from a team is paused and resumed only by
    /// an owner of the site, as every decision about a team's staff is.
    /// </remarks>
    /// <param name="tenantId">The tenant the member belongs to; a member of another tenant is not found.</param>
    /// <param name="memberId">The id of the membership, not of its subject.</param>
    /// <param name="paused">True to pause, false to resume.</param>
    /// <param name="allows">
    /// Whether the caller may do it to the member as read under the locks; false changes nothing and answers
    /// <see cref="MemberPauseOutcome.NotAllowed"/>. Null when nothing about the member bounds the caller.
    /// </param>
    /// <param name="caller">The member who does it, whom the pause names; null for a caller held to no membership.</param>
    /// <param name="ct">Stops the change.</param>
    /// <exception cref="CallerAccessLoweredException"><paramref name="caller"/> holds less than the request judged this on.</exception>
    Task<MemberPauseOutcome> SetMemberPausedAsync(
        Guid tenantId, Guid memberId, bool paused, Func<TenantMemberRecord, bool>? allows, CallerStanding? caller,
        CancellationToken ct = default);

    /// <summary>
    /// Returns all tenants that the specified subject is a member of: tenants the subject owns
    /// first, then oldest membership, ties on slug. Callers read the first entry as a tenant
    /// that person owns.
    /// </summary>
    Task<List<TenantDto>> GetTenantsForSubjectAsync(Guid subjectId, CancellationToken ct = default);

    /// <summary>
    /// Returns the tenants the specified subject can go to: those of
    /// <see cref="GetTenantsForSubjectAsync"/> that are active, in the same order. An inactive
    /// tenant's host answers 403 on every path, so it is never somewhere to send anyone.
    /// </summary>
    Task<List<TenantDto>> GetReachableTenantsForSubjectAsync(Guid subjectId, CancellationToken ct = default);

    /// <summary>The form of a tenant slug that is validated, stored and looked up.</summary>
    static string NormalizeSlug(string slug) => slug.Trim().ToLowerInvariant();

    /// <summary>Checks whether a slug is valid and available for use.</summary>
    Task<SlugValidationResult> ValidateSlugAsync(string slug, CancellationToken ct = default);

    /// <summary>
    /// <see cref="ValidateSlugAsync(string, CancellationToken)"/>, except that a reserved name passes
    /// when <paramref name="allowReserved"/> is set. Reserved names keep the platform's own subdomains
    /// out of tenants' hands. Only the dev-only seed endpoint sets it (enabled in Development, or by
    /// <c>NOCTURNE_ENABLE_DEV_ONLY_ENDPOINTS</c>), which already hands out owner sessions to anyone.
    /// </summary>
    Task<SlugValidationResult> ValidateSlugAsync(string slug, bool allowReserved, CancellationToken ct = default);

    /// <summary>Creates a new tenant and its owner subject in a single operation, using either a passkey credential or an OIDC identity.</summary>
    /// <exception cref="ProvisionConflictException">
    /// The credential names an owner subject id that already exists (only an already-linked OIDC
    /// identity resolves the owner to an existing subject), or the OIDC identity's issuer is a
    /// configured provider's that the provider sync gave no row.
    /// </exception>
    /// <exception cref="ProvisionRefusedException">The owner username breaks the username rules.</exception>
    Task<ProvisionResult> ProvisionWithOwnerAsync(
        string slug, string displayName, string ownerUsername, string ownerEmail,
        ProvisionCredentialData? credential, ProvisionOidcIdentityData? oidcIdentity,
        CancellationToken ct = default);
}

public record TenantDto(Guid Id, string Slug, string DisplayName, bool IsActive, DateTime SysCreatedAt);

/// <param name="AllowPublicDocs">Whether the tenant serves its API docs; off, they answer 404.</param>
/// <param name="Slug">The tenant's subdomain.</param>
/// <param name="DisplayName">The name people see.</param>
/// <param name="SysCreatedAt">When the tenant was created, in UTC.</param>
/// <param name="NextSlugChangeAt">
/// When the subdomain may next change, while the last change is less than
/// <see cref="ITenantService.SlugChangeInterval"/> old; otherwise null.
/// </param>
public record TenantSettingsDto(
    bool AllowPublicDocs, string Slug, string DisplayName, DateTime SysCreatedAt, DateTime? NextSlugChangeAt = null);

public record TenantCreatedDto(Guid Id, string Slug, string DisplayName, bool IsActive, DateTime SysCreatedAt);

public record TenantDetailDto(Guid Id, string Slug, string DisplayName, bool IsActive, DateTime SysCreatedAt, List<TenantMemberDto> Members);

/// <summary>
/// Projection of a tenant member, including their assigned roles and direct permissions.
/// </summary>
/// <param name="Id">The id of the membership, not of its subject.</param>
/// <param name="SubjectId">The member's subject.</param>
/// <param name="Name">The member's display name.</param>
/// <param name="IsSystemSubject">
/// Whether the member is a built-in subject, such as Public, and not a person.
/// </param>
/// <param name="Roles">The roles the member holds, from every reason.</param>
/// <param name="DirectPermissions">Permissions the member holds beside the roles, from every reason.</param>
/// <param name="Label">The label recorded on the membership, when it has one.</param>
/// <param name="LimitTo24Hours">Whether the member reads only the last 24 hours.</param>
/// <param name="LastUsedAt">
/// When the membership was last recorded as used; null when it has not been.
/// </param>
/// <param name="SysCreatedAt">When the membership was created, in UTC.</param>
/// <param name="IsPlatformAdmin">Whether the member administers the whole instance.</param>
/// <param name="AccessEndsAt">When the membership ends, in UTC; null when it does not.</param>
/// <param name="HasEnded">Whether the membership has ended, so it grants nothing until the date is moved later.</param>
/// <param name="OutlastsCaller">
/// Whether the caller the member was read for has an end date and this member's access outlasts it,
/// so the caller may not change or remove the member. Always false when read for no caller.
/// </param>
/// <param name="HomeServer">
/// The address of the server the member's account is on, for a person from another server; null
/// for an account of this one. A reader shows it beside the name: two servers can hold a person
/// of the same name.
/// </param>
/// <param name="HasConfirmedRecoveryEmail">
/// Whether the member holds a recovery email they confirmed. Null for a system, demo or remote
/// account, which has no one to recover here, and for every member where this site cannot send the confirming
/// email (<c>IAccountLinkRoute.IsConfigured</c>), so a reader shows nothing for null. Only the
/// boolean is carried, never the address.
/// </param>
/// <param name="HasDirect">
/// Whether the member was let in on the tenant itself. A member who holds access only through a team
/// cannot have their roles, permissions, limit or end changed, nor be removed, from the member list:
/// stopping the team's access is what changes it.
/// </param>
/// <param name="Reasons">
/// Each reason the member holds, the direct one first; the fields above are their sum. A team reason
/// is listed only when its team's access is to this tenant.
/// </param>
/// <param name="DirectLiftsTeamLimit">
/// Whether the member's direct reason gives full history while a team reason limits them to the last
/// 24 hours, so the member reads full history: the sum keeps a limit only when every reason has it.
/// </param>
public record TenantMemberDto(
    Guid Id,
    Guid SubjectId,
    string? Name,
    bool IsSystemSubject,
    List<TenantMemberRoleDto> Roles,
    List<string>? DirectPermissions,
    string? Label,
    bool LimitTo24Hours,
    DateTime? LastUsedAt,
    DateTime SysCreatedAt,
    bool IsPlatformAdmin,
    DateTime? AccessEndsAt,
    bool HasEnded,
    bool? HasConfirmedRecoveryEmail,
    bool HasDirect,
    List<TenantMemberReasonDto> Reasons,
    bool DirectLiftsTeamLimit,
    bool OutlastsCaller = false,
    string? HomeServer = null)
{
    /// <summary>
    /// All the membership holds (<see cref="TenantMemberRecord.HeldAccess"/>), for the server to judge
    /// against a caller. Never sent.
    /// </summary>
    [JsonIgnore]
    public MemberHeldAccess? HeldAccess { get; init; }

    /// <summary>
    /// When the member's access was paused, in UTC; null when it is not paused. While it is set the member has no
    /// access, whatever <see cref="AccessEndsAt"/> says.
    /// </summary>
    public DateTime? PausedAt { get; init; }

    /// <summary>
    /// What of the member's access is above what the caller the member was read for could grant, so the
    /// caller may not remove, pause or resume the member or change their end date or 24-hour limit, nor, for
    /// <see cref="MemberAboveCaller.History"/>, their roles and direct permissions; null when nothing is.
    /// </summary>
    public MemberAboveCaller? AboveCaller { get; init; }

    /// <summary>
    /// Every permission atom the caller the member was read for could not grant, so may neither give the
    /// member directly nor take from them. Empty for a system subject.
    /// </summary>
    public IReadOnlyList<string> LockedPermissions { get; init; } = [];
}

/// <summary>What of a member's access a caller could not grant, in the order a change checks.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MemberAboveCaller>))]
public enum MemberAboveCaller
{
    /// <summary>
    /// The member reads full history and the caller could give only the last 24 hours, so the caller may
    /// change nothing of the member's access.
    /// </summary>
    History,

    /// <summary>The member holds a permission the caller could not grant.</summary>
    Permissions,
}

/// <summary>Why a member holds their access.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MemberReasonKind>))]
public enum MemberReasonKind
{
    /// <summary>They were let in on the tenant itself: an invite, a request, a manager, setup or the system.</summary>
    Direct,

    /// <summary>They are staff of a team the tenant gave access to.</summary>
    Team,
}

/// <summary>One reason a <see cref="TenantMemberDto"/> holds, with what it gives.</summary>
/// <param name="Kind">Whether the member was let in directly or through a team.</param>
/// <param name="TeamId">The team, for a team reason.</param>
/// <param name="TeamName">The team's current name, for a team reason.</param>
/// <param name="Roles">The roles this reason gives.</param>
/// <param name="DirectPermissions">The permissions this reason gives beside its roles.</param>
/// <param name="LimitTo24Hours">Whether this reason limits the member to the last 24 hours.</param>
/// <param name="AccessEndsAt">When the reason ends, in UTC; null when it does not.</param>
/// <param name="HasEnded">Whether the reason has ended, so it gives nothing.</param>
public record TenantMemberReasonDto(
    MemberReasonKind Kind,
    Guid? TeamId,
    string? TeamName,
    List<TenantMemberRoleDto> Roles,
    List<string>? DirectPermissions,
    bool LimitTo24Hours,
    DateTime? AccessEndsAt,
    bool HasEnded);

/// <summary>
/// A role a <see cref="TenantMemberDto"/> holds, with the permissions it confers.
/// </summary>
public record TenantMemberRoleDto(Guid RoleId, string Name, string Slug, List<string> Permissions);

public record SlugValidationResult(bool IsValid, string? Message = null);

/// <summary>
/// Passkey (WebAuthn) credential data provided during tenant provisioning.
/// </summary>
public record ProvisionCredentialData(
    string CredentialId,
    string PublicKey,
    uint SignCount,
    List<string> Transports,
    Guid? AaGuid,
    Guid? SubjectId);

/// <summary>
/// OIDC identity data provided during tenant provisioning for federated login.
/// </summary>
public record ProvisionOidcIdentityData(
    string Provider,
    string OidcSubjectId,
    string Issuer,
    string Email,
    Guid? SubjectId);

/// <summary>
/// Result of a full tenant-plus-owner provisioning operation.
/// </summary>
public record ProvisionResult(Guid TenantId, Guid SubjectId, string Slug);

/// <summary>A provision that would reuse an existing subject it has no claim to.</summary>
public sealed class ProvisionConflictException(string message) : ConflictRefusedException(message);

/// <summary>A provision refused for its input, with the reason as its message.</summary>
public sealed class ProvisionRefusedException(string message) : InputRefusedException(message);

/// <summary>
/// Outcome of removing a membership. <paramref name="Ok"/> is false only for a refusal, which
/// carries the reason; a membership that was already absent is a success.
/// </summary>
public record MemberRemovalResult(bool Ok, string? ErrorDescription = null)
{
    /// <summary>The refusal is <see cref="Nocturne.Core.Models.Identity.OwnerGuardedChange.FromTeam"/>: the member holds no direct reason.</summary>
    public bool AccessFromTeam { get; init; }
}
