using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// Persistence boundary for first-party refresh tokens.
/// Implementations may be EF Core or in-memory (for tests).
/// </summary>
public interface IFirstPartyTokenRepository
{
    /// <summary>
    /// Stores the token of a new session. With a <paramref name="proof"/>, only while the subject still holds all
    /// of it: a removal of a factor, or of every trusted device, either commits first and is seen here, or waits
    /// and then finds this session.
    /// </summary>
    /// <exception cref="SignInProofEndedException">Part of <paramref name="proof"/> is gone. Nothing is stored.</exception>
    Task CreateAsync(RefreshTokenRecord record, SignInProof? proof = null, CancellationToken ct = default);
    Task<RefreshTokenRecord?> FindByHashAsync(string tokenHash, CancellationToken ct = default);

    /// <summary>
    /// Atomically marks an active token as rotated (revokes it and links it to its
    /// replacement) and stores <paramref name="successor"/>, but only if the token is still
    /// active (not yet revoked). Returns true if this caller performed the rotation, false if a
    /// concurrent request already rotated it or its session ended first.
    /// The single conditional UPDATE lets exactly one of several parallel refresh requests
    /// win, which prevents the token family from forking under the concurrent requests an
    /// SSR app issues per navigation (page load, preload, proxied API and remote-function
    /// calls all carry the same refresh-token cookie). The claim and the insert commit together,
    /// so a failure cannot revoke the token without leaving its successor behind.
    /// </summary>
    Task<bool> TryRotateAsync(Guid tokenId, RefreshTokenRecord successor, CancellationToken ct = default);

    /// <summary>
    /// Revokes all of the subject's active tokens. A rotation at the same time either commits first and
    /// has its successor revoked, or stores none; a sign-in that starts after the commit is not touched.
    /// The same holds for <see cref="RevokeSessionForSubjectAsync"/> and
    /// <see cref="EndOthersForSubjectAsync"/>.
    /// </summary>
    Task<int> RevokeAllForSubjectAsync(Guid subjectId, string reason, CancellationToken ct = default);

    /// <summary>
    /// Revokes all active tokens of one session belonging to the subject. The session key is
    /// an OIDC session ID, or a token ID for legacy tokens issued before sessions were tagged.
    /// Subject-scoped so a client-supplied key cannot touch another subject's tokens.
    /// </summary>
    Task<int> RevokeSessionForSubjectAsync(Guid subjectId, string sessionId, string reason, CancellationToken ct = default);

    /// <summary>
    /// Revokes all of the subject's active tokens except those in the given session, and removes every trusted
    /// device except the one whose token hashes to <paramref name="keepDeviceTokenHash"/>, in one commit.
    /// </summary>
    Task<EndedElsewhere> EndOthersForSubjectAsync(
        Guid subjectId, string currentSessionId, string? keepDeviceTokenHash, string reason, CancellationToken ct = default);

    Task UpdateLastUsedAsync(string tokenHash, CancellationToken ct = default);

    /// <summary>
    /// Deletes up to <paramref name="batchSize"/> tokens that expired before <paramref name="cutoff"/>,
    /// oldest first, in one transaction, and returns how many.
    /// </summary>
    /// <remarks>
    /// A revoked token stays until it has expired too: until then, presenting it after its rotation is
    /// reuse, which ends its session, and only its row can tell. The token that expires last of a
    /// subject with no recorded last login (one that came in by a login handoff only) also stays, as the
    /// one record that the subject was ever signed in
    /// (<see cref="ISubjectRepository.TakeUnclaimedOidcIdentityAsync"/>).
    /// </remarks>
    Task<int> PruneExpiredAsync(DateTime cutoff, int batchSize, CancellationToken ct = default);

    /// <summary>
    /// Clears the address, user agent and device description of every token that expired before
    /// <paramref name="cutoff"/> and is still stored, and returns how many had one: run after
    /// <see cref="PruneExpiredAsync"/>, those it keeps.
    /// </summary>
    Task<int> ClearExpiredClientDetailsAsync(DateTime cutoff, CancellationToken ct = default);

    Task<List<RefreshTokenInfo>> GetActiveSessionsAsync(Guid subjectId, CancellationToken ct = default);

    /// <summary>
    /// Whether the subject has a token live at <paramref name="now"/> in session
    /// <paramref name="sessionId"/>, keyed as <see cref="RevokeSessionForSubjectAsync"/> says.
    /// </summary>
    /// <remarks>
    /// Read pinned to the subject rather than as the scope's reader: the hub revalidation sweep
    /// runs in a scope of its own, and the pin is what admits the subject's rows there.
    /// </remarks>
    Task<bool> HasLiveSessionAsync(Guid subjectId, string sessionId, DateTime now, CancellationToken ct = default);

    /// <summary>
    /// Deletes every token of the subject, live or not, and returns how many. For retiring an
    /// account whose rows must not stay in the table, where <see cref="RevokeAllForSubjectAsync"/>
    /// would leave them.
    /// </summary>
    Task<int> DeleteAllForSubjectAsync(Guid subjectId, CancellationToken ct = default);
}

/// <summary>What signing out everywhere else ended.</summary>
/// <param name="Tokens">How many refresh tokens were revoked.</param>
/// <param name="TrustedDevices">How many devices stopped being trusted.</param>
public sealed record EndedElsewhere(int Tokens, int TrustedDevices);

public record RefreshTokenRecord(
    Guid Id,
    string TokenHash,
    Guid SubjectId,
    string? OidcSessionId,
    string? DeviceDescription,
    string? IpAddress,
    string? UserAgent,
    DateTime IssuedAt,
    DateTime ExpiresAt,
    DateTime? RevokedAt,
    string? RevokedReason,
    Guid? ReplacedByTokenId,
    DateTime? LastUsedAt,
    Guid? LoginCodeId = null);
