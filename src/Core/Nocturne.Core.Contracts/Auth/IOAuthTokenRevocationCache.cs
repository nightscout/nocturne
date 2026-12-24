namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// Cache for tracking revoked OAuth access tokens.
/// Since access tokens are stateless JWTs, we need a blocklist to handle
/// revocation before natural expiry. Uses in-memory cache with TTL matching
/// the token's remaining lifetime.
/// </summary>
public interface IOAuthTokenRevocationCache
{
    /// <summary>
    /// Mark a token (by JTI claim) as revoked. The cache entry automatically expires after
    /// <paramref name="remainingLifetime"/>, when the token would have expired.
    /// </summary>
    Task RevokeAsync(string jti, TimeSpan remainingLifetime, CancellationToken ct = default);

    /// <summary>
    /// Check if a token (by JTI claim) has been revoked.
    /// </summary>
    Task<bool> IsRevokedAsync(string jti, CancellationToken ct = default);
}
