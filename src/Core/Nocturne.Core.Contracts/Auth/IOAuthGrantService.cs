using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// Service for managing OAuth authorization grants.
/// </summary>
/// <seealso cref="IOAuthClientService"/>
/// <seealso cref="IOAuthTokenService"/>
public interface IOAuthGrantService
{
    /// <summary>
    /// Create a new grant (user approved app for scopes).
    /// If an active grant already exists for this client+subject, it is updated with the new scopes.
    /// </summary>
    /// <param name="subjectId">The subject (user) ID who is granting access</param>
    /// <param name="scopes">The scopes being granted</param>
    /// <param name="limitTo24Hours">
    /// Whether tokens minted from the grant may read only the last 24 hours. The latest consent
    /// sets it.
    /// </param>
    /// <returns>The grant as written; null when the subject holds no membership of the tenant, so nothing was written.</returns>
    Task<OAuthGrantInfo?> CreateOrUpdateGrantAsync(
        Guid clientEntityId,
        Guid subjectId,
        IEnumerable<string> scopes,
        bool limitTo24Hours = false,
        CancellationToken ct = default
    );

    /// <summary>
    /// Get an active (non-revoked) grant for a client+subject combination.
    /// </summary>
    Task<OAuthGrantInfo?> GetActiveGrantAsync(
        Guid clientEntityId,
        Guid subjectId,
        CancellationToken ct = default
    );

    /// <summary>
    /// The live grants of type <see cref="OAuthGrantTypes.App"/> that this subject owns, for the
    /// management UI: the same grants <see cref="RevokeOwnAppGrantAsync"/> and
    /// <see cref="UpdateOwnAppGrantAsync"/> reach. Guest links and direct grants are listed by their
    /// own endpoints.
    /// </summary>
    Task<IReadOnlyList<OAuthGrantInfo>> GetOwnAppGrantsAsync(
        Guid subjectId,
        CancellationToken ct = default
    );

    /// <summary>
    /// Revoke a grant (soft delete). Invalidates all associated refresh tokens and, because access
    /// tokens carry their grant id, every outstanding access token minted from the grant.
    /// </summary>
    Task RevokeGrantAsync(Guid grantId, CancellationToken ct = default);

    /// <summary>
    /// Revoke, as <see cref="RevokeGrantAsync"/> does, a live grant of type
    /// <see cref="OAuthGrantTypes.App"/> that this subject owns: the one rule for which grants a
    /// person lists, edits or revokes from the grants list or the connected apps list. Every
    /// other grant comes back <c>null</c> and stays: another type, another subject's, revoked or
    /// absent alike, so the caller cannot tell them apart. Guest links and direct grants have their
    /// own endpoints, with their own rules.
    /// </summary>
    /// <returns>The grant as it was before the revoke, or <c>null</c> when nothing was revoked.</returns>
    Task<OAuthGrantInfo?> RevokeOwnAppGrantAsync(
        Guid grantId,
        Guid ownerSubjectId,
        CancellationToken ct = default
    );

    /// <summary>
    /// Whether the grant still authorizes, for authenticating an access token that carries a grant
    /// id: not revoked and not past its expiry. A grant that cannot be found is not live.
    /// </summary>
    /// <param name="grantId">The grant id carried by the access token.</param>
    /// <param name="tenantId">The tenant the presented token is pinned to, already verified against
    /// the request's tenant by the caller. Used to scope the lookup.</param>
    Task<bool> IsGrantLiveAsync(Guid grantId, Guid tenantId, CancellationToken ct = default);

    Task UpdateLastUsedAsync(
        Guid grantId,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default
    );

    /// <summary>
    /// Update the label and/or scopes of a live <see cref="OAuthGrantTypes.App"/> grant that this
    /// subject owns, by the rule of <see cref="RevokeOwnAppGrantAsync"/>. Returns null for any other
    /// grant, so the caller cannot tell them apart.
    /// </summary>
    /// <param name="ownerSubjectId">The owner subject ID (for authorization check)</param>
    /// <param name="ownCredential">The scopes the owner holds, which bound the new scopes.</param>
    /// <exception cref="GrantCeilingViolationException">New scopes exceed <paramref name="ownCredential"/>.</exception>
    Task<OAuthGrantInfo?> UpdateOwnAppGrantAsync(
        Guid grantId,
        Guid ownerSubjectId,
        IReadOnlySet<string> ownCredential,
        string? label = null,
        IEnumerable<string>? scopes = null,
        CancellationToken ct = default
    );
}

public class OAuthGrantInfo
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    /// <summary>Internal entity ID of the OAuth client, or null for follower grants without a registered client.</summary>
    public Guid? ClientEntityId { get; set; }

    public string ClientId { get; set; } = string.Empty;

    /// <summary>Display name of the client shown on the consent screen, if any.</summary>
    public string? ClientDisplayName { get; set; }

    /// <summary>Homepage URI of the client, if any.</summary>
    public string? ClientUri { get; set; }

    /// <summary>Logo URI of the client, if any.</summary>
    public string? LogoUri { get; set; }

    /// <summary>How far the grant's tokens are known to belong to the app its client names.</summary>
    public OAuthClientIdentity ClientIdentity { get; set; }

    /// <summary>The subject (user) who granted access.</summary>
    public Guid SubjectId { get; set; }

    /// <summary>Grant type: "app" for standard OAuth apps, "follower" for follower access.</summary>
    public string GrantType { get; set; } = OAuthGrantTypes.App;

    public List<string> Scopes { get; set; } = new();

    /// <summary>User-friendly label for the grant, if any.</summary>
    public string? Label { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>When the grant was last used to exchange or refresh a token, if ever.</summary>
    public DateTime? LastUsedAt { get; set; }

    /// <summary>IP address of the most recent token exchange, if any.</summary>
    public string? LastUsedIp { get; set; }

    /// <summary>User-agent of the most recent token exchange, if any.</summary>
    public string? LastUsedUserAgent { get; set; }

    public bool IsRevoked { get; set; }

    /// <summary>When the grant stops authorizing; null when it does not.</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>Whether tokens minted from the grant may read only the last 24 hours.</summary>
    public bool LimitTo24Hours { get; set; }
}
