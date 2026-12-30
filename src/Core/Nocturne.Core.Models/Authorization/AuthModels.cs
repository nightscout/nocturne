namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// Authentication result from auth handlers.
/// </summary>
/// <seealso cref="AuthContext"/>
/// <seealso cref="AuthType"/>
public class AuthResult
{
    public bool Succeeded { get; set; }

    /// <summary>
    /// Authentication context if succeeded
    /// </summary>
    public AuthContext? AuthContext { get; set; }

    /// <summary>
    /// Error message if failed
    /// </summary>
    public string? Error { get; set; }

    /// <summary>
    /// Whether the handler should skip and let the next handler try
    /// </summary>
    public bool ShouldSkip { get; set; }

    /// <param name="context">The authentication context for the authenticated request.</param>
    /// <returns>An <see cref="AuthResult"/> with <see cref="Succeeded"/> set to <c>true</c>.</returns>
    public static AuthResult Success(AuthContext context) =>
        new() { Succeeded = true, AuthContext = context };

    /// <param name="error">Human-readable error message describing the failure.</param>
    /// <returns>An <see cref="AuthResult"/> with <see cref="Succeeded"/> set to <c>false</c>.</returns>
    public static AuthResult Failure(string error) =>
        new() { Succeeded = false, Error = error };

    /// <summary>
    /// Create a skip result (handler didn't find credentials it can handle).
    /// </summary>
    /// <returns>An <see cref="AuthResult"/> with <see cref="ShouldSkip"/> set to <c>true</c>.</returns>
    public static AuthResult Skip() =>
        new() { Succeeded = false, ShouldSkip = true };
}

/// <summary>
/// Authentication context containing user identity and permissions.
/// MemberScopeMiddleware enriches this with effective permissions from
/// the RBAC system (role permissions + direct permissions).
///
/// Follower Access Pattern:
/// When a user (the "follower") has been granted access to another user's (the "data owner's")
/// data via a follower grant, they can make requests on behalf of the data owner. In this case:
/// - SubjectId remains the follower's own ID (who is making the request)
/// - ActingAsSubjectId is set to the data owner's ID (whose data is being accessed)
/// - EffectiveSubjectId returns ActingAsSubjectId for use in data queries
/// - Scopes are limited to what the data owner granted to the follower
///
/// Controllers should use EffectiveSubjectId when querying user-specific data to ensure
/// followers see the data owner's data, not their own.
/// </summary>
public class AuthContext
{
    public bool IsAuthenticated { get; set; }

    public AuthType AuthType { get; set; }

    /// <summary>
    /// Subject (user/device) identifier
    /// </summary>
    public Guid? SubjectId { get; set; }

    public Guid? TenantId { get; set; }

    public string? SubjectName { get; set; }

    /// <summary>
    /// Email address (from OIDC or subject record)
    /// </summary>
    public string? Email { get; set; }

    /// <summary>
    /// Resolved Shiro-style permissions
    /// </summary>
    public List<string> Permissions { get; set; } = new();

    /// <summary>
    /// Assigned role names
    /// </summary>
    public List<string> Roles { get; set; } = new();

    /// <summary>
    /// OAuth2 scopes
    /// </summary>
    public List<string> Scopes { get; set; } = new();

    /// <summary>
    /// Token ID (if token-based auth)
    /// </summary>
    public Guid? TokenId { get; set; }

    /// <summary>
    /// The refresh-token family a session login belongs to; null for every other credential and
    /// for a session token minted without one.
    /// </summary>
    public string? SessionId { get; set; }

    /// <summary>
    /// Whether a session login was redeemed from a login code someone else issued, rather than
    /// signed in for by the subject. Such a session reads and writes as the subject but is not
    /// their own sign-in until they sign in on it. False for every other credential.
    /// </summary>
    public bool IsHandedOff { get; set; }

    /// <summary>
    /// The OAuth client an access token was issued to; null for every other credential.
    /// </summary>
    public string? ClientId { get; set; }

    /// <summary>
    /// Raw token string (for legacy compatibility)
    /// </summary>
    public string? RawToken { get; set; }

    /// <summary>
    /// Distinguishes one credential from another, so the audit trail can name which credential
    /// acted — the only identity available for a caller with no subject of its own, such as the
    /// instance key. Non-reversible: it can neither be presented as a credential nor reduced back
    /// to one.
    /// </summary>
    public string? CredentialFingerprint { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>The <c>jti</c> of an OAuth access token; null for every other credential.</summary>
    public string? JwtId { get; set; }

    /// <summary>When an OAuth access token was issued, in whole seconds; null for every other credential.</summary>
    public DateTimeOffset? IssuedAt { get; set; }

    /// <summary>
    /// When a follower is acting on behalf of a data owner, this is the data owner's subject ID.
    /// Null when acting as self.
    /// </summary>
    public Guid? ActingAsSubjectId { get; set; }

    /// <summary>
    /// When a follower is acting on behalf of a data owner, this is the data owner's display name.
    /// </summary>
    public string? ActingAsSubjectName { get; set; }

    /// <summary>
    /// When true, data requests should only return data from the last 24 hours
    /// (rolling window from current request time). Used for "only share data from
    /// last 24 hours" feature.
    /// </summary>
    public bool LimitTo24Hours { get; set; }

    private bool? _credentialLimitTo24Hours;

    /// <summary>
    /// The credential's own 24-hour limit: <see cref="LimitTo24Hours"/> as the credential set it,
    /// before <see cref="FoldMembershipLimit"/> folded the request tenant's membership into it. A
    /// decision about a tenant other than the request's reads this.
    /// </summary>
    public bool CredentialLimitTo24Hours => _credentialLimitTo24Hours ?? LimitTo24Hours;

    /// <summary>Sets <see cref="LimitTo24Hours"/> to the clamp the request tenant's membership resolved to.</summary>
    public void FoldMembershipLimit(bool clamped)
    {
        _credentialLimitTo24Hours ??= LimitTo24Hours;
        LimitTo24Hours = clamped;
    }

    /// <summary>
    /// Whether this subject has platform-level admin access.
    /// Set by AuthenticationMiddleware from <see cref="SubjectSignInState.IsActivePlatformAdmin"/>.
    /// </summary>
    public bool IsPlatformAdmin { get; set; }

    /// <summary>
    /// The effective subject ID for data queries. Returns ActingAsSubjectId if set, otherwise SubjectId.
    /// </summary>
    public Guid? EffectiveSubjectId => ActingAsSubjectId ?? SubjectId;

    /// <summary>
    /// Whether the current request is acting on behalf of another user.
    /// </summary>
    public bool IsActingAsFollower => ActingAsSubjectId.HasValue;

    /// <returns>An <see cref="AuthContext"/> with <see cref="IsAuthenticated"/> set to <c>false</c>.</returns>
    public static AuthContext Unauthenticated() =>
        new() { IsAuthenticated = false, AuthType = AuthType.None };

    /// <summary>
    /// Check if this context has a specific Shiro-style permission.
    /// Supports exact match, hierarchical wildcards (e.g., <c>api:entries:*</c>),
    /// and the global wildcard (<c>*</c>).
    /// </summary>
    /// <param name="permission">The Shiro-style permission string to check (e.g., <c>api:entries:read</c>).</param>
    /// <returns><c>true</c> if the context satisfies the required permission.</returns>
    public bool HasPermission(string permission)
    {
        // Check for admin permission
        if (Permissions.Contains("*"))
            return true;

        // Check exact match
        if (Permissions.Contains(permission))
            return true;

        // Check hierarchical wildcards
        var parts = permission.Split(':');
        for (int i = 1; i <= parts.Length; i++)
        {
            var wildcardPermission = string.Join(":", parts.Take(i)) + ":*";
            if (Permissions.Contains(wildcardPermission))
                return true;
        }

        // Check *:*:action pattern
        if (parts.Length >= 3)
        {
            var actionWildcard = $"*:*:{parts[^1]}";
            if (Permissions.Contains(actionWildcard))
                return true;
        }

        return false;
    }
}

public enum AuthType
{
    /// <summary>
    /// No authentication
    /// </summary>
    None,

    /// <summary>
    /// A first-party session JWT presented as a bearer token. A Nightscout exchange JWT carries its
    /// grant and resolves as <see cref="OAuthAccessToken"/>. The member name is stored in audit rows.
    /// </summary>
    LegacyJwt,

    /// <summary>
    /// API key (resolved via DirectGrant lookup by SHA-256 or legacy SHA-1 hash)
    /// </summary>
    ApiKey,

    SessionCookie,

    /// <summary>
    /// OAuth 2.0 access token (JWT with scope claims)
    /// </summary>
    OAuthAccessToken,

    /// <summary>
    /// Direct grant token (opaque API token with no OAuth client)
    /// </summary>
    DirectGrant,

    /// <summary>
    /// Instance key (infrastructure service authentication)
    /// </summary>
    InstanceKey,

    /// <summary>
    /// Guest session (temporary read-only access via guest code)
    /// </summary>
    Guest,

    /// <summary>
    /// Platform-admin tenant access. A short-lived, tenant-pinned grant minted by
    /// <c>PlatformAccessController</c> that lets a platform admin act on a tenant they
    /// are not a member of, with full (superuser) permissions. Distinct from a normal
    /// session so audit entries are marked as out-of-tenant platform access.
    /// </summary>
    PlatformAccess,

    /// <summary>
    /// A session whose account belongs to another server (<see cref="SubjectKind.Remote"/>). Never
    /// produced by a handler: <see cref="SessionCredentials.TypeFor"/> gives it to any session of
    /// such an account. The member name is stored in audit rows.
    /// </summary>
    RemoteSession
}
