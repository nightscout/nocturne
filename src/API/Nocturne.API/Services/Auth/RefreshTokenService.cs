using Microsoft.Extensions.Options;
using Nocturne.API.Helpers;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Thrown when a revoked refresh token is reused within the grace period,
/// indicating a harmless race condition between concurrent requests rather
/// than token theft. Handlers should skip cookie clearing when catching this.
/// </summary>
public class TokenRotationRaceException : Exception
{
    public TokenRotationRaceException()
        : base("Refresh token reuse within grace period — concurrent request race condition.") { }
}

/// <summary>
/// Service for creating, validating, rotating, and revoking refresh tokens stored in the database.
/// Token values are never stored in plaintext — only the SHA-256 hash is persisted.
/// Rotation on use prevents token replay attacks.
/// </summary>
/// <seealso cref="IRefreshTokenService"/>
/// <seealso cref="IJwtService"/>
/// <seealso cref="OAuthTokenService"/>
public class RefreshTokenService : IRefreshTokenService
{
    private readonly IFirstPartyTokenRepository _repository;
    private readonly IJwtService _jwtService;
    private readonly IRotationSuccessorCache _successorCache;
    private readonly JwtOptions _options;
    private readonly ILogger<RefreshTokenService> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="RefreshTokenService"/>.
    /// </summary>
    /// <param name="repository">Repository for refresh token persistence.</param>
    /// <param name="jwtService">Service for generating crypto-random tokens and computing token hashes.</param>
    /// <param name="successorCache">Grace-period store replaying a rotation's successor to concurrent requests.</param>
    /// <param name="options">JWT configuration options including refresh token lifetime settings.</param>
    /// <param name="logger">The logger instance.</param>
    public RefreshTokenService(
        IFirstPartyTokenRepository repository,
        IJwtService jwtService,
        IRotationSuccessorCache successorCache,
        IOptions<JwtOptions> options,
        ILogger<RefreshTokenService> logger)
    {
        _repository = repository;
        _jwtService = jwtService;
        _successorCache = successorCache;
        _options = options.Value;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<string> CreateRefreshTokenAsync(
        Guid subjectId,
        string? oidcSessionId = null,
        string? deviceDescription = null,
        string? ipAddress = null,
        string? userAgent = null,
        Guid? loginCodeId = null,
        SignInProof? proof = null)
    {
        var refreshToken = _jwtService.GenerateRefreshToken();
        var tokenHash = _jwtService.HashRefreshToken(refreshToken);

        var record = new RefreshTokenRecord(
            Id: Guid.CreateVersion7(),
            TokenHash: tokenHash,
            SubjectId: subjectId,
            OidcSessionId: oidcSessionId,
            DeviceDescription: deviceDescription,
            IpAddress: ipAddress,
            UserAgent: userAgent,
            IssuedAt: DateTime.UtcNow,
            ExpiresAt: DateTime.UtcNow.AddDays(_options.RefreshTokenLifetimeDays),
            RevokedAt: null,
            RevokedReason: null,
            ReplacedByTokenId: null,
            LastUsedAt: null,
            LoginCodeId: loginCodeId);

        await _repository.CreateAsync(record, proof);

        _logger.LogDebug("Created refresh token for subject {SubjectId}", subjectId);

        return refreshToken;
    }

    /// <inheritdoc />
    public async Task<RefreshTokenSession?> ValidateRefreshTokenAsync(string refreshToken)
    {
        var record = await _repository.FindByHashAsync(_jwtService.HashRefreshToken(refreshToken));
        if (record is { RevokedAt: not null })
            _logger.LogWarning(
                "Attempt to use revoked refresh token {TokenId} for subject {SubjectId}",
                record.Id, record.SubjectId);

        return LiveSessionOf(record);
    }

    /// <inheritdoc />
    public async Task<RefreshTokenSession?> FindLiveSessionAsync(string refreshToken) =>
        LiveSessionOf(await _repository.FindByHashAsync(_jwtService.HashRefreshToken(refreshToken)));

    private static RefreshTokenSession? LiveSessionOf(RefreshTokenRecord? record) =>
        record is { RevokedAt: null } && record.ExpiresAt >= DateTime.UtcNow ? SessionOf(record) : null;

    /// <inheritdoc />
    public async Task<string?> RotateRefreshTokenAsync(
        string oldRefreshToken,
        string? ipAddress = null,
        string? userAgent = null)
    {
        var tokenHash = _jwtService.HashRefreshToken(oldRefreshToken);

        var oldRecord = await _repository.FindByHashAsync(tokenHash);

        if (oldRecord == null || oldRecord.ExpiresAt < DateTime.UtcNow)
        {
            // Unknown or expired token — nothing to rotate.
            return null;
        }

        var newRefreshToken = _jwtService.GenerateRefreshToken();
        var newTokenHash = _jwtService.HashRefreshToken(newRefreshToken);

        var newRecord = new RefreshTokenRecord(
            Id: Guid.CreateVersion7(),
            TokenHash: newTokenHash,
            SubjectId: oldRecord.SubjectId,
            // A chain issued before sessions were tagged takes its session key here, so its next
            // access token can name its session (sid) and the owner read before rotation agrees.
            OidcSessionId: SessionKeyOf(oldRecord),
            DeviceDescription: oldRecord.DeviceDescription,
            IpAddress: ipAddress ?? oldRecord.IpAddress,
            UserAgent: userAgent ?? oldRecord.UserAgent,
            IssuedAt: DateTime.UtcNow,
            ExpiresAt: DateTime.UtcNow.AddDays(_options.RefreshTokenLifetimeDays),
            RevokedAt: null,
            RevokedReason: null,
            ReplacedByTokenId: null,
            LastUsedAt: null,
            LoginCodeId: oldRecord.LoginCodeId);

        var standing = await _repository.RedeemSessionTokenAsync(oldRecord.Id, newRecord);
        switch (standing)
        {
            case RefreshTokenStanding.Live:
                break;
            case RefreshTokenStanding.AnswerLost:
                _logger.LogWarning(
                    "Rotated refresh token {TokenId} of subject {SubjectId} redeemed again: its replacement was never used",
                    oldRecord.Id, oldRecord.SubjectId);
                break;
            case RefreshTokenStanding.Concurrent:
                return await ReplaySuccessorAsync(oldRecord);
            case RefreshTokenStanding.SignedOut:
                return null;
            case RefreshTokenStanding.Reused or RefreshTokenStanding.Retired:
                await EndReusedSessionAsync(oldRecord, standing);
                return null;
            default:
                throw new InvalidOperationException($"Unknown standing {standing} of a refresh token.");
        }

        // Publish the successor for the grace window so concurrent requests still carrying
        // the old cookie receive this same token instead of failing authentication.
        await _successorCache.StoreAsync(tokenHash, newRefreshToken, RefreshTokenRotation.GracePeriod);

        _logger.LogDebug(
            "Rotated refresh token for subject {SubjectId}. Old: {OldTokenId}, New: {NewTokenId}",
            oldRecord.SubjectId, oldRecord.Id, newRecord.Id);

        return newRefreshToken;
    }

    /// <summary>
    /// The successor another request of the same client was given a moment ago, so this one
    /// authenticates with the pair the client is converging on.
    /// </summary>
    /// <exception cref="TokenRotationRaceException">That request has not published it, or its cache entry is gone.</exception>
    private async Task<string?> ReplaySuccessorAsync(RefreshTokenRecord oldRecord)
    {
        if (await _successorCache.GetAsync(oldRecord.TokenHash) is not { } successor)
        {
            _logger.LogDebug(
                "Refresh token of subject {SubjectId} was just rotated by a concurrent request, and no successor is cached",
                oldRecord.SubjectId);
            throw new TokenRotationRaceException();
        }

        _logger.LogDebug(
            "Refresh token of subject {SubjectId} was just rotated by a concurrent request. Replaying its successor",
            oldRecord.SubjectId);
        return await LiveOrNullAsync(successor);
    }

    /// <summary>
    /// Two parties hold the chain, so it ends for both. Ends the session of the token rather than every session of
    /// the subject, so one compromised (or misbehaving) device doesn't sign the user out everywhere. Tokens issued
    /// before sessions were tagged have no session id; those fall back to a subject-wide revocation.
    /// </summary>
    private async Task EndReusedSessionAsync(RefreshTokenRecord oldRecord, RefreshTokenStanding standing)
    {
        if (!string.IsNullOrEmpty(oldRecord.OidcSessionId))
        {
            _logger.LogWarning(
                "Refresh token reuse ({Standing}) detected for subject {SubjectId}. Revoking session {OidcSessionId}.",
                standing, oldRecord.SubjectId, oldRecord.OidcSessionId);

            await _repository.RevokeSessionForSubjectAsync(
                oldRecord.SubjectId, oldRecord.OidcSessionId, "Token reuse detected");
        }
        else
        {
            _logger.LogWarning(
                "Refresh token reuse ({Standing}) detected for subject {SubjectId}, "
                    + "no session id on token. Revoking all of the subject's tokens.",
                standing, oldRecord.SubjectId);

            await _repository.RevokeAllForSubjectAsync(oldRecord.SubjectId, "Token reuse detected");
        }
    }

    /// <summary>
    /// A cached successor outlives its row's revocation: logout, a device revoke or reuse
    /// detection can revoke it inside the grace period, and replaying it then would sign the
    /// caller back into a revoked session.
    /// </summary>
    private async Task<string?> LiveOrNullAsync(string successor)
    {
        var record = await _repository.FindByHashAsync(_jwtService.HashRefreshToken(successor));
        return record is { RevokedAt: null } && record.ExpiresAt >= DateTime.UtcNow ? successor : null;
    }

    /// <inheritdoc />
    public async Task<bool> RevokeRefreshTokenAsync(string refreshToken, string reason)
    {
        var tokenHash = _jwtService.HashRefreshToken(refreshToken);

        var record = await _repository.FindByHashAsync(tokenHash);

        if (record == null)
        {
            return false;
        }

        // A rotated token's session goes on in its successor.
        if (record is { RevokedAt: not null, ReplacedByTokenId: null })
        {
            return true;
        }

        await _repository.RevokeSessionForSubjectAsync(record.SubjectId, SessionKeyOf(record), reason);

        _logger.LogInformation(
            "Ended the session of refresh token {TokenId} for subject {SubjectId}. Reason: {Reason}",
            record.Id, record.SubjectId, reason);

        return true;
    }

    /// <inheritdoc />
    public async Task<List<RefreshTokenInfo>> GetActiveSessionsForSubjectAsync(Guid subjectId)
    {
        var tokens = await _repository.GetActiveSessionsAsync(subjectId);

        // The rotation grace window means a session briefly has several live tokens. Group per
        // session (keyed as SessionKeyOf keys it) so each login/device appears once.
        return tokens
            .GroupBy(t => t.OidcSessionId ?? t.Id.ToString())
            .Select(g =>
            {
                var newest = g.OrderByDescending(t => t.IssuedAt).First();
                return new RefreshTokenInfo
                {
                    Id = newest.Id,
                    OidcSessionId = g.Key,
                    DeviceDescription = newest.DeviceDescription,
                    IpAddress = newest.IpAddress,
                    IssuedAt = g.Min(t => t.IssuedAt),
                    LastUsedAt = g.Max(t => t.LastUsedAt ?? t.IssuedAt),
                    ExpiresAt = g.Max(t => t.ExpiresAt),
                    IsCurrent = false,
                };
            })
            .OrderByDescending(s => s.LastUsedAt)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<RefreshTokenSession?> FindOwnerAsync(string refreshToken)
    {
        var tokenHash = _jwtService.HashRefreshToken(refreshToken);

        var record = await _repository.FindByHashAsync(tokenHash);
        if (record == null)
        {
            return null;
        }

        return SessionOf(record);
    }

    private static RefreshTokenSession SessionOf(RefreshTokenRecord record) =>
        new(record.SubjectId, SessionKeyOf(record), HandedOff: record.LoginCodeId.HasValue);

    /// <summary>
    /// The session a token's chain belongs to: its OIDC session id, or for a legacy token issued
    /// before sessions were tagged, the token's own id. The key
    /// <see cref="IFirstPartyTokenRepository.RevokeSessionForSubjectAsync"/> matches.
    /// </summary>
    private static string SessionKeyOf(RefreshTokenRecord record) =>
        record.OidcSessionId ?? record.Id.ToString();

    /// <inheritdoc />
    public async Task<int> RevokeSessionForSubjectAsync(Guid subjectId, string sessionId, string reason)
    {
        var count = await _repository.RevokeSessionForSubjectAsync(subjectId, sessionId, reason);

        _logger.LogInformation(
            "Revoked {Count} refresh tokens for session {SessionId} of subject {SubjectId}. Reason: {Reason}",
            count, LogText.Sanitize(sessionId), subjectId, reason);

        return count;
    }

    /// <inheritdoc />
    public async Task<EndedElsewhere> EndOthersForSubjectAsync(
        Guid subjectId, string currentSessionId, string? trustedDeviceToken, string reason)
    {
        var ended = await _repository.EndOthersForSubjectAsync(
            subjectId,
            currentSessionId,
            string.IsNullOrEmpty(trustedDeviceToken) ? null : TrustedDeviceService.HashToken(trustedDeviceToken),
            reason);

        _logger.LogInformation(
            "Revoked {Count} refresh tokens across other sessions of subject {SubjectId} and {Devices} other trusted devices. Reason: {Reason}",
            ended.Tokens, subjectId, ended.TrustedDevices, reason);

        return ended;
    }

    /// <inheritdoc />
    public async Task<int> RevokeAllSessionsForSubjectAsync(Guid subjectId, string reason, CancellationToken ct = default)
    {
        var count = await _repository.RevokeAllForSubjectAsync(subjectId, reason, ct);

        _logger.LogInformation(
            "Revoked {Count} refresh tokens across every session of subject {SubjectId}. Reason: {Reason}",
            count, subjectId, reason);

        return count;
    }

    /// <inheritdoc />
    public async Task UpdateLastUsedAsync(string refreshToken)
    {
        var tokenHash = _jwtService.HashRefreshToken(refreshToken);

        await _repository.UpdateLastUsedAsync(tokenHash);
    }
}
