using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// Orchestrates first-party session lifecycle: issuing access/refresh token
/// pairs and rotating refresh tokens with fresh claims.
/// </summary>
public interface ISessionService
{
    /// <summary>
    /// Issue a new session (access + refresh token pair) for a subject.
    /// </summary>
    /// <param name="context">Contextual metadata for the session.</param>
    /// <exception cref="SubjectNotFoundException">No subject has <paramref name="subjectId"/>.</exception>
    /// <exception cref="RemoteAccountSessionException">The subject is a remote account.</exception>
    /// <exception cref="SignInProofEndedException">
    /// The subject no longer holds what <see cref="SessionContext.Proof"/> names.
    /// </exception>
    Task<SessionTokenPair> IssueSessionAsync(
        Guid subjectId, SessionContext context, CancellationToken ct = default);

    /// <summary>
    /// Rotate an existing refresh token, issuing a new token pair with
    /// freshly resolved roles and permissions. Everything the pair needs is read before the
    /// rotation commits, so a failed read leaves the presented token valid.
    /// </summary>
    /// <param name="context">Contextual metadata for the session.</param>
    /// <returns>New token pair, or null if the refresh token is invalid.</returns>
    Task<SessionTokenPair?> RotateSessionAsync(
        string refreshToken, SessionContext context, CancellationToken ct = default);

    /// <summary>
    /// Read the claims a refresh of <paramref name="refreshToken"/> mints for its subject. A missing
    /// or inactive subject is refused and the token revoked, so a rotating and a non-rotating
    /// refresh agree on who may refresh.
    /// </summary>
    /// <returns>The subject's claims, or null when the subject may not refresh.</returns>
    Task<SessionClaims?> ReadRefreshClaimsAsync(
        string refreshToken, Guid subjectId, CancellationToken ct = default);
}

/// <summary>
/// <see cref="ISessionService.IssueSessionAsync"/> found no subject to issue a session for.
/// </summary>
public sealed class SubjectNotFoundException(Guid subjectId)
    : InvalidOperationException($"Subject {subjectId} not found.");

/// <summary>
/// <see cref="ISessionService.IssueSessionAsync"/> was asked for a session of a remote account. No
/// sign-in on this server gives one: every caller refuses the account before it asks.
/// </summary>
public sealed class RemoteAccountSessionException(Guid subjectId)
    : InvalidOperationException($"Subject {subjectId} is a remote account and signs in on its home server.");

/// <summary>
/// A session was not stored because part of the <see cref="SignInProof"/> it was asked for with was removed
/// while the sign-in ran.
/// </summary>
/// <param name="subjectId">The subject the sign-in proved.</param>
/// <param name="onlyTrustedDevice">
/// Whether the factors are all still held and only the trusted device is gone, so that a code can finish the sign-in.
/// </param>
public sealed class SignInProofEndedException(Guid subjectId, bool onlyTrustedDevice)
    : InvalidOperationException($"What subject {subjectId} signed in with was removed during the sign-in.")
{
    public bool OnlyTrustedDevice { get; } = onlyTrustedDevice;
}

/// <summary>
/// The subject, roles and permissions an access token is minted from.
/// </summary>
public record SessionClaims(SubjectInfo Subject, List<string> Roles, List<string> Permissions);

/// <summary>
/// Contextual metadata attached to a session for audit and device tracking.
/// </summary>
/// <param name="LoginCodeId">The login code the session is redeemed from; null for a sign-in.</param>
/// <param name="Proof">What the sign-in proved the subject with; null for a session no sign-in factor started.</param>
public record SessionContext(
    string? OidcSessionId = null,
    string? DeviceDescription = null,
    string? IpAddress = null,
    string? UserAgent = null,
    Guid? LoginCodeId = null,
    SignInProof? Proof = null)
{
    /// <summary>
    /// The <see cref="DeviceDescription"/> of a session redeemed from a login code. Rotation copies
    /// it, so it also names every token of a session handed off before <see cref="LoginCodeId"/> was
    /// recorded; <c>AddLoginCodeIdToRefreshTokens</c> revokes those by it.
    /// </summary>
    public const string LoginHandoffDeviceDescription = "Login handoff";
}

/// <summary>
/// An access/refresh token pair with the access token's lifetime and the subject it was issued to.
/// </summary>
public record SessionTokenPair(
    string AccessToken, string RefreshToken, int ExpiresInSeconds, Guid SubjectId);
