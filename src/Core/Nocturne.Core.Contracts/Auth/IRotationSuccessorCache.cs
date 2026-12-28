namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// Short-lived store mapping a just-rotated refresh token (by hash) to its successor token.
/// An SSR web app fans out several parallel requests per navigation that all carry the same
/// refresh-token cookie; whichever request rotates first wins, and the others present a
/// token that is already revoked. Replaying the winner's successor to those losers keeps
/// them authenticated instead of rendering the user signed out. Entries expire after the
/// rotation grace period, preserving reuse detection for genuinely stale tokens.
/// </summary>
public interface IRotationSuccessorCache
{
    /// <summary>
    /// Record the successor of a rotated token, in plain text, under the SHA-256 hash of the rotated (now
    /// revoked) token. It can be replayed for <paramref name="ttl"/>, the rotation grace period.
    /// </summary>
    Task StoreAsync(string oldTokenHash, string successorToken, TimeSpan ttl, CancellationToken ct = default);

    /// <summary>
    /// Look up the successor of a rotated token by that token's SHA-256 hash. Returns null when absent or
    /// expired.
    /// </summary>
    Task<string?> GetAsync(string oldTokenHash, CancellationToken ct = default);
}
