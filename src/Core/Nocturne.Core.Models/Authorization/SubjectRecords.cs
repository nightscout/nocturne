namespace Nocturne.Core.Models.Authorization;

/// <summary>A subject to store.</summary>
/// <param name="ApprovalStatus">An <see cref="Authorization.ApprovalStatus"/> member name.</param>
/// <param name="Id">The id to store under; null lets the store choose one.</param>
/// <param name="RoleNames">
/// Global roles to assign on creation, by name. A name no role carries is skipped; duplicates,
/// in any case, assign once.
/// </param>
/// <param name="OidcIdentity">
/// The provider identity the subject is created from, linked in the same save as the subject, so
/// two first sign-ins racing on one identity cannot leave a subject with no way in.
/// </param>
/// <param name="EmailConfirmedAt">
/// When the provider asserted <paramref name="Email"/> as verified, for a subject created from
/// that assertion. Ignored without an email.
/// </param>
public sealed record NewSubject(
    string Name,
    string? Username = null,
    string? Email = null,
    string? Notes = null,
    bool IsActive = true,
    bool IsSystemSubject = false,
    bool IsDemoSubject = false,
    string ApprovalStatus = "Approved",
    string? AccessRequestMessage = null,
    Guid? AccessRequestTenantId = null,
    Guid? Id = null,
    IReadOnlyList<string>? RoleNames = null,
    NewOidcLink? OidcIdentity = null,
    DateTime? EmailConfirmedAt = null);

/// <summary>An OIDC identity to link to the subject it is stored with.</summary>
/// <param name="UpstreamProvider">The account provider Nocturne Relay signed the person in with; null for any other provider.</param>
public sealed record NewOidcLink(
    Guid ProviderId,
    string OidcSubjectId,
    string Issuer,
    string? Email,
    DateTime LinkedAt,
    OidcAccountName? AccountName = null,
    string? UpstreamProvider = null);

/// <summary>A stored subject.</summary>
/// <param name="Roles">
/// The subject's global roles. Read with the subject by the single-subject reads
/// (<c>GetAsync</c>, <c>FindSystemSubjectAsync</c>, <c>FindMemberByUsernameAsync</c>,
/// <c>FindByOidcIdentityAsync</c>); a list read and a passkey's holder leave it empty.
/// </param>
public sealed record SubjectRecord(
    Guid Id,
    string Name,
    string? Username,
    string? Email,
    DateTime? EmailConfirmedAt,
    string? Notes,
    bool IsActive,
    bool IsSystemSubject,
    bool IsDemoSubject,
    SubjectKind Kind,
    bool IsPlatformAdmin,
    string ApprovalStatus,
    string? AccessRequestMessage,
    string? PreferredLanguage,
    string? Preferences,
    string? AvatarUrl,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? LastLoginAt,
    IReadOnlyList<Role> Roles)
{
    /// <summary>The tenant this subject's access request was made on; null when it made none or it is not known.</summary>
    public Guid? AccessRequestTenantId { get; init; }

    /// <summary>Whether this is an active account of a person who signs in on this server.</summary>
    public bool HoldsStanding => SubjectStanding.Holds(IsActive, IsSystemSubject, IsDemoSubject, Kind);
}

/// <summary>
/// What a subject edit changes; a null member leaves the stored value as it is. A field that can
/// be stored as null (email, notes, the access-request message) is set through
/// <see cref="SubjectProfile"/> or its own method instead. An address it stores is unconfirmed
/// unless it is the one already confirmed.
/// </summary>
public sealed record SubjectEdit(
    string? Name = null,
    string? Username = null,
    string? Email = null,
    bool? IsActive = null,
    bool? IsPlatformAdmin = null,
    string? ApprovalStatus = null,
    string? PreferredLanguage = null,
    string? Preferences = null,
    DateTime? LastLoginAt = null)
{
    /// <summary>Grants a subject that asked for access: it becomes active and can sign in.</summary>
    public static readonly SubjectEdit AccessApproved =
        new(IsActive: true, ApprovalStatus: nameof(Authorization.ApprovalStatus.Approved));

    /// <summary>Refuses a subject that asked for access. It stays inactive.</summary>
    public static readonly SubjectEdit AccessDenied =
        new(ApprovalStatus: nameof(Authorization.ApprovalStatus.Denied));
}

/// <summary>The profile fields an administrator's edit replaces together, null members included.</summary>
public sealed record SubjectProfile(string Name, string? Email, string? Notes);

/// <summary>What confirming a subject's email address found.</summary>
public abstract record EmailConfirmation
{
    private EmailConfirmation() { }

    /// <summary>
    /// The address is confirmed, since <paramref name="At"/>. <paramref name="JustNow"/> when this
    /// call is what confirmed it, false when it already was. <paramref name="ReplacedConfirmed"/>
    /// when this call replaced a different address that was confirmed.
    /// </summary>
    public sealed record Confirmed(DateTime At, bool JustNow = false, bool ReplacedConfirmed = false) : EmailConfirmation;

    /// <summary>There is no such subject.</summary>
    public sealed record NotFound : EmailConfirmation;

    /// <summary>
    /// The address named is not the one the subject holds, or the subject holds none, and the write
    /// may not put it in place (<see cref="EmailReplacement"/>).
    /// </summary>
    public sealed record AddressMismatch : EmailConfirmation;

    /// <summary>The account is another server's, which stores no address here. Asking again gets the same answer.</summary>
    public sealed record RemoteAccount : EmailConfirmation;

    /// <summary>
    /// The address or its confirmation changed twice while this ran, and nothing was written. Asking
    /// again reads the account again.
    /// </summary>
    public sealed record Contended : EmailConfirmation;
}

/// <summary>What a confirmed write of an address may do when the account holds a different one.</summary>
public enum EmailReplacement
{
    /// <summary>Nothing: it only confirms the address the account holds.</summary>
    None,

    /// <summary>Store the address on an account that holds none.</summary>
    Empty,

    /// <summary>Replace any address, confirmed or not.</summary>
    Any,
}

/// <summary>A tenant whose last owner a subject is, by <c>TenantOwnerFilter.IsLastOwnerAsync</c>.</summary>
public sealed record LastOwnerTenant(Guid TenantId, string Slug);

/// <summary>A team whose last manager a subject is, by <c>TeamManagerFilter.IsLastManagerAsync</c>.</summary>
public sealed record LastManagerTeam(Guid TeamId, string Name);

/// <summary>
/// What a change to a subject that may not leave a tenant without an owner, or the instance without
/// an active platform admin, found. It is refused with <see cref="LastOwnerOf"/> while the subject is
/// the last owner of any tenant, a deletion with <see cref="LastManagerOf"/> while the subject is the
/// last manager of a team others belong to, and with <see cref="LastActivePlatformAdmin"/> while it is
/// the instance's last active platform admin.
/// </summary>
public abstract record SubjectChange
{
    private SubjectChange() { }

    public sealed record Changed : SubjectChange
    {
        /// <summary>
        /// The notices a deletion removed from people other than the deleted subject, whose open apps
        /// still list them. Empty for any other change.
        /// </summary>
        public IReadOnlyList<RemovedNotice> RemovedNotices { get; init; } = [];
    }

    public sealed record NotFound : SubjectChange;

    public sealed record LastOwnerOf(IReadOnlyList<LastOwnerTenant> OwnedTenants) : SubjectChange;

    public sealed record LastManagerOf(IReadOnlyList<LastManagerTeam> ManagedTeams) : SubjectChange;

    public sealed record LastActivePlatformAdmin : SubjectChange;
}

/// <summary>A notice <paramref name="UserId"/> held on <paramref name="TenantId"/>, which a deletion removed.</summary>
public sealed record RemovedNotice(Guid TenantId, string UserId, InAppNotificationDto Notice);

/// <summary>
/// What deleting a subject found, with the tenants a delete that removes even a last owner's
/// memberships left without an owner who can sign in.
/// </summary>
public sealed record SubjectDeletionOutcome(SubjectChange Change, IReadOnlyList<LastOwnerTenant> TenantsLeftWithoutOwner);

/// <summary>What keeps a subject's credentials valid between requests, and the kind of account its session is of.</summary>
public sealed record SubjectSignInState(bool IsActive, bool IsPlatformAdmin, SubjectKind Kind)
{
    /// <summary>
    /// Platform administration is a right of an active account of this server: the flag alone confers nothing.
    /// </summary>
    public bool IsActivePlatformAdmin => IsActive && IsPlatformAdmin && AccountOfThisServer.Is(Kind);
}

/// <summary>What assigning a global role to a subject found.</summary>
public enum RoleAssignment
{
    RoleNotFound,
    AlreadyAssigned,
    Assigned,
}

/// <summary>
/// What an anonymous enrolment's options step creates: the kind of subject, under the name the
/// caller typed. The complete step checks the subject its challenge was issued for against it.
/// </summary>
public abstract record EnrolmentMatch
{
    private EnrolmentMatch() { }

    /// <summary>An invite acceptance: an active, approved subject under <paramref name="Username"/>.</summary>
    public sealed record Invite(string Username) : EnrolmentMatch;

    /// <summary>An access request: an inactive, pending subject named <paramref name="DisplayName"/>.</summary>
    public sealed record AccessRequest(string DisplayName) : EnrolmentMatch;
}

/// <summary>A primary sign-in factor of a subject: a passkey or a linked provider identity.</summary>
public abstract record SignInFactor
{
    private SignInFactor() { }

    public sealed record Passkey(Guid CredentialId) : SignInFactor;

    public sealed record OidcIdentity(Guid IdentityId) : SignInFactor;
}

/// <summary>
/// What a sign-in proved its subject with. Its session is stored only while the subject still holds all of it.
/// </summary>
/// <param name="Primary">The passkey or provider identity the sign-in started with.</param>
/// <param name="AuthenticatorId">The authenticator whose code was accepted; null when no code was asked for.</param>
/// <param name="TrustedDeviceTokenHash">The trusted device that stood in for a code, by the hash of its token.</param>
public sealed record SignInProof(
    SignInFactor Primary, Guid? AuthenticatorId = null, string? TrustedDeviceTokenHash = null);

/// <summary>An OIDC identity to link to a subject.</summary>
/// <param name="UpstreamProvider">The account provider Nocturne Relay signed the person in with; null for any other provider.</param>
public sealed record NewSubjectOidcIdentity(
    Guid SubjectId,
    Guid ProviderId,
    string OidcSubjectId,
    string Issuer,
    string? Email,
    DateTime LinkedAt,
    OidcAccountName? AccountName = null,
    string? UpstreamProvider = null);

/// <summary>What the audit row of a link records beside the subject, the actor and the identity.</summary>
/// <param name="TenantId">The tenant the link is made for, when it is not the request's.</param>
/// <param name="Method">
/// How the identity came to be linked (<see cref="OidcIdentityAuditMethod"/>); null for a link the person or
/// an administrator asked for, and for the identity a new subject is made with.
/// </param>
public sealed record OidcLinkAudit(Guid? TenantId = null, string? Method = null);

/// <summary>The values of <c>method</c> in the audit row of a provider identity linked or unlinked.</summary>
public static class OidcIdentityAuditMethod
{
    /// <summary>Linked under a recovery session.</summary>
    public const string Recovery = "recovery";

    /// <summary>Linked by the account's answer to an offer made because its confirmed address matched.</summary>
    public const string EmailMatch = "email_match";

    /// <summary>Unlinked because Apple said its account is deleted.</summary>
    public const string AppleNotification = "apple_notification";

    /// <summary>Unlinked because a new Nocturne Relay identity took the place of one of an earlier client id.</summary>
    public const string RelayReplaced = "relay_replaced";
}

/// <summary>An OIDC identity with the subject it links to.</summary>
public sealed record OidcIdentityMatch(SubjectOidcIdentity Identity, SubjectRecord Subject);

/// <summary>The refresh token a provider issued for a linked identity, as stored: ciphertext.</summary>
public sealed record KeptProviderRefreshToken(Guid ProviderId, byte[] TokenEncrypted);
