using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// Stores the OAuth tokens a client holds between requests: authorization codes, the refresh
/// tokens issued under grants, and device codes. Each is redeemed by a claim that the database
/// grants to exactly one caller, so two requests presenting the same token cannot both mint a
/// token pair. First-party session tokens are on <see cref="IFirstPartyTokenRepository"/>.
/// </summary>
/// <remarks>
/// Every method runs as the scope's reader on its tenant, except <see cref="DeleteExpiredCodesAsync"/>
/// and <see cref="DeleteExpiredRefreshTokensAsync"/>, which pin the tenant they are given, and
/// <see cref="RevokeRefreshTokensOfGrantsAsync"/>, which runs only on a caller's unit of work. A
/// <c>Try</c> method is one conditional statement and returns whether this caller's statement changed
/// the row; a lookup returns null for a row the reader cannot see; any other write returning
/// <c>bool</c> says whether it found a row to change.
/// </remarks>
public interface IOAuthTokenRepository
{
    /// <summary>
    /// Stores an authorization code. The client's codes for the subject that are still unused at
    /// <paramref name="now"/> expire then: the newest approval is the one an exchange gives.
    /// </summary>
    Task StoreAuthorizationCodeAsync(NewAuthorizationCode code, DateTime now, CancellationToken ct);

    /// <summary>
    /// Ends the code with <paramref name="codeHash"/> at <paramref name="now"/>, when an exchange of it failed.
    /// A redeemed code stays as it is. The row is kept, for a revoke that is ending the same code.
    /// </summary>
    Task ExpireAuthorizationCodeAsync(string codeHash, DateTime now, CancellationToken ct);

    /// <summary>
    /// Redeems the code with <paramref name="codeHash"/> if it is live at <paramref name="now"/>:
    /// exactly one caller can move its redemption stamp away from null, so a second exchange of
    /// the same code, simultaneous or later, gets <c>false</c>. Unknown, expired and redeemed codes
    /// are not told apart.
    /// </summary>
    /// <remarks>
    /// Redemption state is not a concurrency token and the unique index is on the hash, so a
    /// read-then-write check would let two simultaneous exchanges both see the code unredeemed and
    /// both mint a token pair.
    /// </remarks>
    Task<bool> TryClaimAuthorizationCodeAsync(string codeHash, DateTime now, CancellationToken ct);

    /// <summary>The code with <paramref name="codeHash"/>, redeemed or not.</summary>
    Task<AuthorizationCodeRecord?> FindAuthorizationCodeAsync(string codeHash, CancellationToken ct);

    /// <summary>Stores a refresh token and returns its id.</summary>
    Task<Guid> StoreRefreshTokenAsync(NewOAuthRefreshToken token, CancellationToken ct);

    /// <summary>The refresh token with <paramref name="tokenHash"/> and its grant.</summary>
    Task<OAuthRefreshTokenRecord?> FindRefreshTokenAsync(string tokenHash, CancellationToken ct);

    /// <summary>
    /// What presenting the refresh token <paramref name="tokenId"/> at <paramref name="now"/> means.
    /// A read: a refresh may change it before <see cref="RedeemRefreshTokenAsync"/>, which judges again.
    /// </summary>
    Task<RefreshTokenStanding> JudgeRefreshTokenAsync(
        Guid tokenId, RefreshReuseGrace grace, DateTime now, CancellationToken ct);

    /// <summary>
    /// Judges the refresh token <paramref name="tokenId"/> and, when its standing is redeemable,
    /// stores <paramref name="successor"/> as its replacement, in one transaction that holds the token
    /// and its replacements. Any other standing writes nothing.
    /// </summary>
    /// <remarks>
    /// <see cref="RefreshTokenStanding.Live"/> revokes the token and links the successor.
    /// <see cref="RefreshTokenStanding.Concurrent"/> spends a redemption and leaves the replacements
    /// live beside the successor. <see cref="RefreshTokenStanding.AnswerLost"/> rotates the token
    /// again: its unused replacements are retired in favor of the successor and its grace starts over,
    /// so at most one replacement and its <see cref="RefreshReuseGrace.Redemptions"/> are ever live.
    /// </remarks>
    Task<RefreshTokenStanding> RedeemRefreshTokenAsync(
        Guid tokenId, NewOAuthRefreshToken successor, RefreshReuseGrace grace, DateTime now, CancellationToken ct);

    /// <summary>
    /// Signs out <paramref name="tokenId"/> at <paramref name="now"/>. A token already rotated signs
    /// out its replacements while none of them has been used, since a client that lost the answer to
    /// its refresh has only the old token to sign out with. Returns <c>false</c> when nothing was live.
    /// </summary>
    /// <remarks>
    /// A sign-out also deletes every push token of the grant, with the token. A person has one grant for an app on all
    /// their phones, and no push token is linked to a sign-in, so the ones of this phone cannot be told from the others.
    /// The app on another phone registers its own again when it next starts, and until then only misses refreshes;
    /// a signed-out phone that kept its token would go on getting them.
    /// </remarks>
    Task<bool> RevokeRefreshTokenAsync(Guid tokenId, DateTime now, CancellationToken ct);

    /// <summary>
    /// Deletes the push tokens of <paramref name="grantId"/>, for a client that signs out with its access token
    /// (<see cref="RevokeRefreshTokenAsync"/>).
    /// </summary>
    Task RemovePushTokensAsync(Guid tenantId, Guid grantId, CancellationToken ct);

    /// <summary>
    /// Stages, at <paramref name="now"/>, the revocation of the live, unexpired refresh tokens of
    /// <paramref name="grantIds"/> on the caller's unit of work, and returns how many. The caller has
    /// staged the grants' own revocation on the same unit, so the two land in one save and no token
    /// outlives its grant or dies before it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The repository is not over a unit of work.</exception>
    Task<int> RevokeRefreshTokensOfGrantsAsync(
        IReadOnlyCollection<Guid> grantIds, DateTime now, CancellationToken ct);

    /// <summary>
    /// Stages the end, at <paramref name="now"/>, of every authorization code not used yet that the app and person of one of
    /// <paramref name="grantIds"/> hold, for a grant that is revoked or narrowed. A used code stays, to answer its replay.
    /// </summary>
    Task ExpireUnusedCodesOfGrantsAsync(IReadOnlyCollection<Guid> grantIds, DateTime now, CancellationToken ct);

    /// <summary>Whether a device code with the normalized <paramref name="userCode"/> is stored.</summary>
    Task<bool> UserCodeExistsAsync(string userCode, CancellationToken ct);

    /// <summary>Stores a device code and returns its id.</summary>
    Task<Guid> StoreDeviceCodeAsync(NewDeviceCode code, CancellationToken ct);

    /// <summary>The device code with the normalized <paramref name="userCode"/>.</summary>
    Task<DeviceCodeRecord?> FindDeviceCodeByUserCodeAsync(string userCode, CancellationToken ct);

    /// <summary>The device code with <paramref name="deviceCodeHash"/>.</summary>
    Task<DeviceCodeRecord?> FindDeviceCodeAsync(string deviceCodeHash, CancellationToken ct);

    /// <summary>
    /// Marks the device code approved by <paramref name="subjectId"/> into <paramref name="grantId"/>.
    /// Returns <c>false</c> when the code is gone or already approved or denied.
    /// </summary>
    Task<bool> ApproveDeviceCodeAsync(Guid id, Guid subjectId, Guid grantId, DateTime now, CancellationToken ct);

    /// <summary>Marks the device code denied. Returns <c>false</c> when the code is gone or already approved or denied.</summary>
    Task<bool> DenyDeviceCodeAsync(Guid id, DateTime now, CancellationToken ct);

    /// <summary>Records when the device code was last polled, and nothing else.</summary>
    Task<bool> RecordDevicePollAsync(Guid id, DateTime polledAt, CancellationToken ct);

    /// <summary>
    /// Lengthens the device code's polling interval by <paramref name="by"/> seconds in one
    /// statement, so two polls that both arrive too soon each add their share rather than one
    /// writing a stale interval over the other's.
    /// </summary>
    Task<bool> BumpDeviceCodeIntervalAsync(Guid id, int by, CancellationToken ct);

    /// <summary>
    /// Redeems the device code <paramref name="id"/> if it is not yet redeemed, in one statement, so
    /// two polls racing past the approval check cannot both mint a token pair. Returns <c>false</c>
    /// when another poll redeemed it first.
    /// </summary>
    Task<bool> TryRedeemDeviceCodeAsync(Guid id, DateTime now, CancellationToken ct);

    /// <summary>Deletes the device code <paramref name="id"/>.</summary>
    Task DeleteDeviceCodeAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Deletes the device codes and authorization codes of <paramref name="tenantId"/> that
    /// expired before <paramref name="cutoff"/>.
    /// </summary>
    Task<ExpiredCodeDeletion> DeleteExpiredCodesAsync(Guid tenantId, DateTime cutoff, CancellationToken ct);

    /// <summary>
    /// Deletes up to <paramref name="batchSize"/> refresh tokens of <paramref name="tenantId"/> that
    /// expired before <paramref name="cutoff"/>, oldest first, in one transaction, and returns how many.
    /// Tokens in use, with their direct successors, are left for a later call.
    /// </summary>
    /// <remarks>
    /// A rotated or revoked refresh token stays until it has expired too: until then, only its row tells
    /// reuse from a lost answer (<see cref="RefreshTokenStanding"/>). Its replacements expire after it, so
    /// none of them goes first.
    /// </remarks>
    Task<int> DeleteExpiredRefreshTokensAsync(Guid tenantId, DateTime cutoff, int batchSize, CancellationToken ct);
}
