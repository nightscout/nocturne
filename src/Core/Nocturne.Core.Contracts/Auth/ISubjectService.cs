using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// Service for managing authentication subjects (users, devices, API keys).
/// </summary>
/// <seealso cref="IRoleService"/>
/// <seealso cref="IPasskeyService"/>
/// <seealso cref="ITotpService"/>
/// <seealso cref="IOidcAuthService"/>
public interface ISubjectService
{
    /// <returns>Subject if found, null otherwise</returns>
    Task<Subject?> GetSubjectByIdAsync(Guid subjectId);

    /// <summary>
    /// The subject an OIDC identity is linked to, or null. Reads only, so a sign-in can decide
    /// admission before <see cref="FindOrCreateFromOidcAsync"/> writes anything.
    /// </summary>
    /// <param name="oidcSubjectId">OIDC subject identifier (sub claim)</param>
    /// <param name="issuer">OIDC issuer URL</param>
    Task<Subject?> FindFromOidcAsync(string oidcSubjectId, string issuer);

    /// <summary>
    /// The id of the OIDC identity while it is linked to <paramref name="subjectId"/>, or null.
    /// </summary>
    /// <param name="subjectId">The subject a sign-in with the identity is for.</param>
    /// <param name="oidcSubjectId">OIDC subject identifier (sub claim)</param>
    /// <param name="issuer">OIDC issuer URL</param>
    Task<Guid?> FindOidcIdentityIdAsync(Guid subjectId, string oidcSubjectId, string issuer);

    /// <param name="providerId">The configured provider the identity signed in through.</param>
    /// <param name="oidcSubjectId">OIDC subject identifier (sub claim)</param>
    /// <param name="issuer">OIDC issuer URL</param>
    /// <param name="email">
    /// Email from OIDC claims. Always recorded on the identity link; it becomes the email of an
    /// account this creates, confirmed, only when <paramref name="emailVerified"/> is true, because
    /// the subject's email is matched on elsewhere and a provider can assert any address it has not
    /// verified. An existing account's address is left to <see cref="AdoptSignInEmailAsync"/>.
    /// </param>
    /// <param name="emailVerified">Whether the provider asserted <paramref name="email"/> as verified.</param>
    /// <param name="name">Name from OIDC claims</param>
    /// <param name="defaultRoles">Default roles to assign if creating</param>
    /// <param name="accountName">What the identity's account is called at the provider, recorded on its link.</param>
    /// <param name="upstreamProvider">For Nocturne Relay, the account provider it signed the person in with.</param>
    /// <returns>Found or created subject</returns>
    Task<Subject> FindOrCreateFromOidcAsync(
        Guid providerId,
        string oidcSubjectId,
        string issuer,
        string? email = null,
        bool emailVerified = false,
        string? name = null,
        IEnumerable<string>? defaultRoles = null,
        OidcAccountName? accountName = null,
        string? upstreamProvider = null);

    Task<IReadOnlyList<SubjectOidcIdentity>> GetLinkedOidcIdentitiesAsync(Guid subjectId);

    /// <summary>Returns the OIDC identity most recently used to authenticate the subject, or null if none.</summary>
    Task<SubjectOidcIdentity?> GetMostRecentlyUsedIdentityAsync(Guid subjectId);

    /// <summary>
    /// Attaches an OIDC identity to an existing subject. Returns the outcome and the identity ID on success.
    /// </summary>
    /// <param name="subjectId">The subject the identity is linked to.</param>
    /// <param name="providerId">The configured provider the identity is at.</param>
    /// <param name="oidcSubjectId">The subject identifier from the OIDC provider (sub claim).</param>
    /// <param name="issuer">The OIDC issuer URL.</param>
    /// <param name="email">The email from OIDC claims, if any.</param>
    /// <param name="emailVerified">
    /// Whether the provider asserted <paramref name="email"/> as verified. When it did and the
    /// email is the subject's own address, the address is confirmed; linking never changes it.
    /// </param>
    /// <param name="accountName">What the identity's account is called at the provider, recorded on its link.</param>
    /// <param name="upstreamProvider">For Nocturne Relay, the account provider it signed the person in with.</param>
    /// <param name="audit">What the link's audit row records beyond the identity. An identity already linked writes no row.</param>
    Task<(OidcLinkOutcome Outcome, Guid? IdentityId)> AttachOidcIdentityAsync(
        Guid subjectId, Guid providerId, string oidcSubjectId, string issuer, string? email,
        bool emailVerified, OidcAccountName? accountName = null, string? upstreamProvider = null,
        OidcLinkAudit? audit = null);

    /// <summary>
    /// For a setup caller who has just proved the identity: links it to <paramref name="subjectId"/>,
    /// the owner the setup run for <paramref name="tenantId"/> recorded, as the first credential
    /// store, which claims the setup (<see cref="ISubjectRepository.AddSetupOwnerOidcIdentityAsync"/>).
    /// </summary>
    /// <returns>
    /// <see cref="OidcLinkOutcome.Created"/> when linked, the address handled as
    /// <see cref="AttachOidcIdentityAsync"/> handles it; <see cref="OidcLinkOutcome.AlreadyLinkedToOther"/>,
    /// with nothing written, when another subject holds the identity; null, with nothing written,
    /// when another completion has claimed the setup, which includes the identity already being
    /// <paramref name="subjectId"/>'s, since only a completion links it there.
    /// </returns>
    Task<OidcLinkOutcome?> AttachSetupOwnerOidcIdentityAsync(
        Guid tenantId, Guid subjectId, Guid providerId, string oidcSubjectId, string issuer, string? email,
        bool emailVerified, OidcAccountName? accountName = null);

    /// <summary>
    /// For a setup caller who has just proved the identity: makes the subject holding it the one
    /// setup completes, in place of <paramref name="createdSubjectId"/>, the owner the setup run for
    /// tenant <paramref name="tenantSlug"/> created, and returns its id; null when either does not
    /// qualify (<see cref="ISubjectRepository.AdoptForSetupAsync"/>).
    /// </summary>
    Task<Guid?> AdoptForSetupAsync(Guid createdSubjectId, string oidcSubjectId, string issuer, string tenantSlug);

    /// <summary>
    /// For a caller who has just proved the identity as <paramref name="subjectId"/>: links it to
    /// that subject and deletes the unclaimed subject holding it, returning the new link's id; null
    /// when the holder is not unclaimed (<see cref="ISubjectRepository.TakeUnclaimedOidcIdentityAsync"/>).
    /// </summary>
    /// <remarks>The address is handled as <see cref="AttachOidcIdentityAsync"/> handles it.</remarks>
    Task<Guid?> TakeUnclaimedOidcIdentityAsync(
        Guid subjectId, string oidcSubjectId, string issuer, string? email, bool emailVerified,
        OidcLinkAudit? audit = null);

    /// <summary>
    /// For a provider sign-in that has completed: confirms the address the provider asserted as
    /// verified, by <see cref="ISubjectRepository.SetConfirmedEmailAsync"/> with
    /// <see cref="EmailReplacement.Empty"/>. It fills an account that holds no address and confirms
    /// the same address, and never replaces a different one, confirmed or not: a provider's primary
    /// address can be one the member does not read, and replacing an unconfirmed address would void
    /// the confirmation link sent to it. An unverified assertion changes nothing.
    /// </summary>
    /// <remarks>
    /// A confirmed address receives recovery links, so only a sign-in that completed may set one; one
    /// held at the second factor or refused must not. A sign-in that needs a second factor therefore
    /// leaves the address as it was.
    /// </remarks>
    Task AdoptSignInEmailAsync(Guid subjectId, string? email, bool emailVerified);

    /// <summary>
    /// Confirms the subject's address when <paramref name="email"/> is the one it holds, by the rule of
    /// <see cref="ISubjectRepository.ConfirmEmailAsync"/>, for an operator that has its own proof.
    /// </summary>
    Task<EmailConfirmation> ConfirmEmailAsync(Guid subjectId, string email);

    /// <summary>
    /// Stores <paramref name="email"/> as the subject's address, confirmed, for an operator that
    /// proved the person controls it, by <see cref="ISubjectRepository.SetConfirmedEmailAsync"/> with
    /// <see cref="EmailReplacement.Any"/>.
    /// </summary>
    Task<EmailConfirmation> SetEmailForOperatorAsync(Guid subjectId, string email);

    /// <summary>
    /// Atomically remove an OIDC identity from a subject, enforcing the primary-factor rule
    /// (at least one factor counted by <see cref="CountPrimaryAuthFactorsAsync"/> must remain).
    /// The check and the delete run inside a serializable transaction to prevent TOCTOU races.
    /// </summary>
    /// <param name="subjectId">The subject who holds the identity.</param>
    /// <param name="identityId">The identity to remove.</param>
    /// <param name="auditTenantId">
    /// The tenant the removal is recorded on. Defaults to the request's; pass one for a removal made for another tenant.
    /// </param>
    Task<FactorRemovalResult> TryRemoveOidcIdentityAsync(Guid subjectId, Guid identityId, Guid? auditTenantId = null);

    /// <summary>
    /// Atomically remove a passkey credential from a subject, enforcing the primary-factor rule
    /// (at least one factor counted by <see cref="CountPrimaryAuthFactorsAsync"/> must remain).
    /// The check and the delete run inside a serializable transaction to prevent TOCTOU races.
    /// </summary>
    /// <param name="subjectId">The subject who holds the passkey.</param>
    /// <param name="credentialId">The passkey's row.</param>
    /// <param name="auditTenantId">
    /// The tenant the removal is recorded on. Defaults to the request's; pass one for a removal made for another tenant.
    /// </param>
    Task<FactorRemovalResult> TryRemovePasskeyCredentialAsync(Guid subjectId, Guid credentialId, Guid? auditTenantId = null);

    /// <inheritdoc cref="ISubjectRepository.GetRelayPasskeyStandingAsync"/>
    Task<RelayPasskeyStanding> GetRelayPasskeyStandingAsync(Guid subjectId);

    /// <inheritdoc cref="ISubjectRepository.ListWorkingRelayUpstreamsAsync"/>
    Task<IReadOnlyList<string?>> ListWorkingRelayUpstreamsAsync();

    /// <summary>
    /// Returns the total number of primary authentication factors for a subject: passkeys plus
    /// OIDC identities whose provider is enabled.
    /// </summary>
    Task<int> CountPrimaryAuthFactorsAsync(Guid subjectId);

    /// <summary>
    /// Returns whether the subject can sign in exactly one way — a single primary factor with no
    /// unused recovery codes behind it — so that losing that one credential locks the account out.
    /// </summary>
    Task<bool> HasSingleSignInMethodAsync(Guid subjectId);

    /// <summary>Updates the last-used timestamp on an OIDC identity to track recent activity.</summary>
    Task UpdateOidcIdentityLastUsedAsync(Guid identityId);

    /// <summary>
    /// Create a new subject (device/API key)
    /// </summary>
    /// <returns>Created subject with generated token if applicable</returns>
    Task<SubjectCreationResult> CreateSubjectAsync(Subject subject);

    /// <returns>Updated subject or null if not found</returns>
    Task<Subject?> UpdateSubjectAsync(Subject subject);

    /// <returns>True if activated, false if not found</returns>
    Task<bool> ActivateSubjectAsync(Guid subjectId);

    /// <returns>
    /// <see cref="SubjectChange.Changed"/> when deactivated, <see cref="SubjectChange.LastOwnerOf"/>
    /// naming the tenants when the subject is the last owner of any,
    /// <see cref="SubjectChange.LastActivePlatformAdmin"/> when it is the instance's last active
    /// platform admin, <see cref="SubjectChange.NotFound"/> when it does not exist
    /// </returns>
    Task<SubjectChange> DeactivateSubjectAsync(Guid subjectId);

    /// <returns>List of role names</returns>
    Task<List<string>> GetSubjectRolesAsync(Guid subjectId);

    /// <summary>
    /// Get all permissions for a subject (aggregated from all roles)
    /// </summary>
    Task<List<string>> GetSubjectPermissionsAsync(Guid subjectId);

    /// <returns>True if assigned, false if already assigned or not found</returns>
    Task<bool> AssignRoleAsync(Guid subjectId, string roleName, Guid? assignedBy = null);

    /// <returns>True if removed, false if not assigned or not found</returns>
    Task<bool> RemoveRoleAsync(Guid subjectId, string roleName);

    /// <summary>
    /// Check if a subject has a specific permission, written Shiro-style
    /// </summary>
    /// <returns>True if subject has the permission</returns>
    Task<bool> HasPermissionAsync(Guid subjectId, string permission);

    Task UpdateLastLoginAsync(Guid subjectId);

    /// <summary>
    /// Initialize the Public system subject for unauthenticated access
    /// </summary>
    Task<Subject?> InitializePublicSubjectAsync();
}

/// <summary>
/// Outcome of an atomic primary-factor removal attempt.
/// </summary>
public enum FactorRemovalResult
{
    Removed,

    /// <summary>
    /// The factor was not found or was not owned by the caller.
    /// </summary>
    NotFound,

    /// <summary>
    /// Removing the factor would leave the subject with zero primary auth factors.
    /// </summary>
    LastPrimaryFactor,

    /// <summary>
    /// The subject owns a site, and without the factor its only way in would be Nocturne Relay
    /// (<see cref="RelayPasskeyStanding.KeepsLastPasskey"/>, <see cref="RelayPasskeyStanding.KeepsWorkingIdentity"/>).
    /// </summary>
    OwnerPasskeyRequired,
}

public class SubjectCreationResult
{
    public required Subject Subject { get; set; }
}
