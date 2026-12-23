namespace Nocturne.Core.Models.Authorization;

/// <summary>An authorization code to store, hashed by the caller.</summary>
public sealed record NewAuthorizationCode(
    Guid ClientEntityId,
    Guid SubjectId,
    string CodeHash,
    IReadOnlyList<string> Scopes,
    string RedirectUri,
    string CodeChallenge,
    DateTime ExpiresAt,
    bool LimitTo24Hours);

/// <summary>A stored authorization code with the public <c>client_id</c> of its client.</summary>
/// <param name="ClientId">Null when the client row is gone.</param>
public sealed record AuthorizationCodeRecord(
    Guid Id,
    Guid ClientEntityId,
    string? ClientId,
    Guid SubjectId,
    IReadOnlyList<string> Scopes,
    string RedirectUri,
    string CodeChallenge,
    DateTime ExpiresAt,
    DateTime? RedeemedAt,
    bool LimitTo24Hours);

/// <summary>An OAuth refresh token to store under a grant, hashed by the caller.</summary>
public sealed record NewOAuthRefreshToken(Guid TenantId, Guid GrantId, string TokenHash, DateTime ExpiresAt);

/// <summary>
/// How a rotated refresh token stays redeemable for requests that race: for <paramref name="Window"/>
/// after its rotation, <paramref name="Redemptions"/> times.
/// </summary>
public sealed record RefreshReuseGrace(TimeSpan Window, int Redemptions);

/// <summary>What the presentation of a stored refresh token means.</summary>
public enum RefreshTokenStanding
{
    /// <summary>Neither rotated nor signed out.</summary>
    Live,

    /// <summary>Rotated a moment ago, so another request of the same client is refreshing beside this one.</summary>
    Concurrent,

    /// <summary>
    /// Rotated, but no replacement was ever refreshed or signed out, so the client most likely never
    /// received one.
    /// </summary>
    AnswerLost,

    /// <summary>Revoked, or rotated into tokens that all were, so nothing is live in its place.</summary>
    SignedOut,

    /// <summary>Rotated into a token that has been used.</summary>
    Reused,

    /// <summary>
    /// A replacement that a later rotation of its origin superseded, taking it for lost. Someone holds
    /// it after all, so two parties hold the chain.
    /// </summary>
    Retired,
}

public static class RefreshTokenStandingExtensions
{
    /// <summary>Whether a token of this standing may be exchanged for a new one.</summary>
    public static bool IsRedeemable(this RefreshTokenStanding standing) =>
        standing is RefreshTokenStanding.Live or RefreshTokenStanding.Concurrent or RefreshTokenStanding.AnswerLost;
}

/// <summary>A stored OAuth refresh token with the grant it was issued under.</summary>
/// <param name="Grant">Null when the grant row is gone.</param>
public sealed record OAuthRefreshTokenRecord(
    Guid Id,
    Guid TenantId,
    Guid GrantId,
    DateTime ExpiresAt,
    DateTime? RevokedAt,
    OAuthRefreshTokenGrant? Grant)
{
    public bool IsRevoked => RevokedAt.HasValue;
}

/// <summary>What a refresh token needs of its grant to mint an access token.</summary>
/// <param name="ClientId">The public <c>client_id</c>; null for a grant with no client row.</param>
/// <param name="ExpiresAt">When the grant stops authorizing; null when it does not.</param>
public sealed record OAuthRefreshTokenGrant(
    Guid Id,
    Guid TenantId,
    Guid SubjectId,
    IReadOnlyList<string> Scopes,
    string? ClientId,
    bool LimitTo24Hours,
    bool IsRevoked,
    DateTime? ExpiresAt);

/// <summary>A device code to store, hashed by the caller, with its user code already normalized.</summary>
public sealed record NewDeviceCode(
    string ClientId,
    string DeviceCodeHash,
    string UserCode,
    IReadOnlyList<string> Scopes,
    DateTime ExpiresAt,
    int Interval);

/// <summary>A stored device code (RFC 8628).</summary>
public sealed record DeviceCodeRecord(
    Guid Id,
    string ClientId,
    string UserCode,
    IReadOnlyList<string> Scopes,
    DateTime ExpiresAt,
    DateTime? ApprovedAt,
    DateTime? DeniedAt,
    DateTime? RedeemedAt,
    Guid? GrantId,
    Guid? SubjectId,
    int Interval,
    DateTime? LastPolledAt)
{
    public bool IsApproved => ApprovedAt.HasValue;

    public bool IsDenied => DeniedAt.HasValue;
}

/// <summary>How many expired rows of each kind a sweep deleted.</summary>
public sealed record ExpiredTokenDeletion(int DeviceCodes, int AuthorizationCodes, int RefreshTokens);
