using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// Service for managing refresh tokens (stored in database)
/// </summary>
public interface IRefreshTokenService
{
    /// <summary>
    /// Create and store a new refresh token for a subject
    /// </summary>
    /// <param name="oidcSessionId">OIDC session ID (for logout)</param>
    /// <param name="deviceDescription">Device description for session management</param>
    /// <param name="ipAddress">Client IP address</param>
    /// <param name="loginCodeId">The login code the session was redeemed from, which its rotation
    /// chain carries; null for a session the subject signed in for.</param>
    /// <param name="proof">What the sign-in proved the subject with
    /// (<see cref="IFirstPartyTokenRepository.CreateAsync"/>).</param>
    /// <returns>Plain refresh token string (only returned once)</returns>
    /// <exception cref="SignInProofEndedException">Part of <paramref name="proof"/> is gone.</exception>
    Task<string> CreateRefreshTokenAsync(
        Guid subjectId,
        string? oidcSessionId = null,
        string? deviceDescription = null,
        string? ipAddress = null,
        string? userAgent = null,
        Guid? loginCodeId = null,
        SignInProof? proof = null);

    /// <summary>
    /// Validate a refresh token and return its owner if valid
    /// </summary>
    /// <param name="refreshToken">Plain refresh token string</param>
    /// <returns>The token's subject and session, null if invalid/expired/revoked</returns>
    Task<RefreshTokenSession?> ValidateRefreshTokenAsync(string refreshToken);

    /// <summary>
    /// The token's subject and session when it is live, by the rule of
    /// <see cref="ValidateRefreshTokenAsync"/>, for a caller that only looks a token up on someone
    /// else's behalf: a revoked or replaced token is an ordinary answer for it, not a presentation, so
    /// it is not logged as an attempted use. Nothing about the token changes.
    /// </summary>
    Task<RefreshTokenSession?> FindLiveSessionAsync(string refreshToken);

    /// <summary>
    /// Rotate a refresh token - invalidate old one and create new one
    /// Used for refresh token rotation security pattern
    /// </summary>
    /// <param name="ipAddress">Client IP address</param>
    /// <returns>New refresh token if rotation succeeded, null if old token invalid</returns>
    Task<string?> RotateRefreshTokenAsync(
        string oldRefreshToken,
        string? ipAddress = null,
        string? userAgent = null);

    /// <summary>
    /// Ends the session of a refresh token, including the successor a refresh stored before or stores at the
    /// same time. A token that was revoked and has no successor ends nothing more.
    /// </summary>
    /// <param name="refreshToken">Plain refresh token string</param>
    /// <param name="reason">Reason for revocation</param>
    /// <returns>True if revoked, false if not found</returns>
    Task<bool> RevokeRefreshTokenAsync(string refreshToken, string reason);

    /// <summary>
    /// Get all active sessions for a subject (for session management UI).
    /// Tokens are grouped by OIDC session ID — one entry per login/device,
    /// since a rotation chain shares a single session ID.
    /// </summary>
    Task<List<RefreshTokenInfo>> GetActiveSessionsForSubjectAsync(Guid subjectId);

    /// <summary>
    /// Resolve the owner of a presented refresh token, whatever its state: its subject and session
    /// key (OIDC session ID, or token ID for legacy tokens issued before sessions were tagged).
    /// A rotation carries both to the token's successor.
    /// </summary>
    /// <param name="refreshToken">Plain refresh token string</param>
    /// <returns>The owner, or null if the token is unknown</returns>
    Task<RefreshTokenSession?> FindOwnerAsync(string refreshToken);

    /// <summary>
    /// Revoke a single session belonging to a subject. The subject scope makes
    /// this safe to call with a client-supplied session ID.
    /// </summary>
    /// <param name="subjectId">Subject identifier (ownership guard)</param>
    /// <param name="sessionId">Session key as returned by <see cref="GetActiveSessionsForSubjectAsync"/></param>
    /// <param name="reason">Reason for revocation</param>
    /// <returns>Number of tokens revoked</returns>
    Task<int> RevokeSessionForSubjectAsync(Guid subjectId, string sessionId, string reason);

    /// <summary>
    /// Revoke every session of a subject except the given one, and stop trusting every device except the calling
    /// one (log out everywhere else), as one step.
    /// </summary>
    /// <param name="currentSessionId">Session key to keep</param>
    /// <param name="trustedDeviceToken">The trusted-device token the caller presents, whose device stays trusted.
    /// With none, or one that names no device of the subject, every device is removed.</param>
    /// <param name="reason">Reason for revocation</param>
    Task<EndedElsewhere> EndOthersForSubjectAsync(
        Guid subjectId, string currentSessionId, string? trustedDeviceToken, string reason);

    /// <summary>Revoke every session of a subject.</summary>
    /// <param name="reason">Reason for revocation</param>
    /// <returns>Number of tokens revoked</returns>
    Task<int> RevokeAllSessionsForSubjectAsync(Guid subjectId, string reason, CancellationToken ct = default);

    /// <param name="refreshToken">Plain refresh token string</param>
    Task UpdateLastUsedAsync(string refreshToken);
}

/// <summary>
/// The subject a refresh token was issued to and the session its rotation chain belongs to.
/// </summary>
/// <param name="SessionId">The OIDC session id the chain shares, or for a legacy chain issued
/// before sessions were tagged, the id of its first token, which rotation carries forward.</param>
/// <param name="HandedOff">Whether the chain began with a redeemed login code.</param>
public sealed record RefreshTokenSession(Guid SubjectId, string SessionId, bool HandedOff = false);

/// <summary>
/// Refresh token information for session management
/// </summary>
public class RefreshTokenInfo
{
    /// <summary>
    /// Token ID (not the token itself)
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Session key: the OIDC session ID shared by the token's rotation chain,
    /// or the token ID for legacy tokens issued before sessions were tagged.
    /// </summary>
    public string? OidcSessionId { get; set; }

    public string? DeviceDescription { get; set; }

    public string? IpAddress { get; set; }

    public DateTime IssuedAt { get; set; }

    public DateTime? LastUsedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    public bool IsCurrent { get; set; }
}
