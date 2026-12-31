using Nocturne.API.Authorization;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Orchestrates OAuth token operations: authorization code exchange,
/// refresh token rotation, and revocation.
/// </summary>
/// <seealso cref="IOAuthTokenService"/>
/// <seealso cref="IJwtService"/>
/// <seealso cref="ISubjectService"/>
/// <seealso cref="IOAuthGrantService"/>
/// <seealso cref="RefreshTokenService"/>
public class OAuthTokenService : IOAuthTokenService
{
    private readonly IOAuthTokenRepository _tokens;
    private readonly IOAuthGrantRepository _grants;
    private readonly IJwtService _jwtService;
    private readonly ISubjectService _subjectService;
    private readonly IOAuthGrantService _grantService;
    private readonly IOAuthTokenRevocationCache _revocationCache;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OAuthTokenService> _logger;

    private static readonly TimeSpan AuthorizationCodeLifetime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// A client that sends parallel requests, each refreshing on its 401 with the same token, must not
    /// lose its grant to its own race, so a token rotated this recently may mint a sibling of its
    /// replacement (Okta's grace period, Auth0's reuse interval). Past it, a rotated token is redeemed
    /// only as <see cref="RefreshTokenStanding.AnswerLost"/>.
    /// </summary>
    private static readonly RefreshReuseGrace ReuseGrace = new(TimeSpan.FromSeconds(10), Redemptions: 1);

    /// <param name="tokens">The stored codes and refresh tokens.</param>
    /// <param name="grants">The stored grants, for <see cref="LoadGrantAsync"/>.</param>
    /// <param name="jwtService">Service for generating and validating JWT access tokens and refresh tokens.</param>
    /// <param name="subjectService">Service for resolving subject permissions and roles for token claims.</param>
    /// <param name="grantService">Service for persisting and querying OAuth consent grants.</param>
    /// <param name="revocationCache">Blocklist of revoked access tokens, keyed by <c>jti</c>.</param>
    /// <param name="timeProvider">The clock every lifetime and claim is stamped by.</param>
    /// <param name="logger">The logger.</param>
    public OAuthTokenService(
        IOAuthTokenRepository tokens,
        IOAuthGrantRepository grants,
        IJwtService jwtService,
        ISubjectService subjectService,
        IOAuthGrantService grantService,
        IOAuthTokenRevocationCache revocationCache,
        TimeProvider timeProvider,
        ILogger<OAuthTokenService> logger
    )
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _grants = grants ?? throw new ArgumentNullException(nameof(grants));
        _jwtService = jwtService;
        _subjectService = subjectService;
        _grantService = grantService;
        _revocationCache = revocationCache;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    /// <inheritdoc />
    public async Task<string> GenerateAuthorizationCodeAsync(
        Guid clientEntityId,
        Guid subjectId,
        IEnumerable<string> scopes,
        string redirectUri,
        string codeChallenge,
        bool limitTo24Hours = false,
        CancellationToken ct = default
    )
    {
        var code = _jwtService.GenerateRefreshToken(); // Reuse the crypto-random generator
        var codeHash = _jwtService.HashRefreshToken(code);

        await _tokens.StoreAuthorizationCodeAsync(
            new NewAuthorizationCode(
                clientEntityId,
                subjectId,
                codeHash,
                scopes.ToList(),
                redirectUri,
                codeChallenge,
                UtcNow.Add(AuthorizationCodeLifetime),
                limitTo24Hours),
            UtcNow,
            ct);

        _logger.LogDebug(
            "Generated authorization code for client entity {ClientEntityId}, subject {SubjectId}, limitTo24Hours={LimitTo24Hours}",
            clientEntityId,
            subjectId,
            limitTo24Hours
        );

        return code;
    }

    /// <inheritdoc />
    public async Task<OAuthTokenResult> ExchangeAuthorizationCodeAsync(
        string code,
        string codeVerifier,
        string redirectUri,
        string clientId,
        CancellationToken ct = default
    )
    {
        var codeHash = _jwtService.HashRefreshToken(code);

        var authCode = await _tokens.FindAuthorizationCodeAsync(codeHash, ct);

        if (authCode is not { RedeemedAt: null } || authCode.ExpiresAt <= UtcNow)
        {
            // Unknown, expired and already-redeemed are one error: RFC 6749 Section 5.2 maps all
            // three to invalid_grant, and a single message tells a caller nothing about which code
            // hashes exist. On a genuine replay the tokens already issued from the code are revoked
            // (RFC 6749 Section 4.1.2, OAuth 2.0 Security BCP Section 4.1.2).
            await RevokeGrantOnCodeReplayAsync(codeHash, ct);
            return InvalidAuthorizationCodeFailure();
        }

        // Verify client_id matches
        if (authCode.ClientId != clientId)
        {
            await _tokens.ExpireAuthorizationCodeAsync(codeHash, UtcNow, ct);
            _logger.LogWarning("Authorization code exchange failed: client_id mismatch");
            return OAuthTokenResult.Fail(OAuthErrorCode.InvalidGrant, "Client ID does not match.");
        }

        // Verify redirect_uri matches
        if (authCode.RedirectUri != redirectUri)
        {
            await _tokens.ExpireAuthorizationCodeAsync(codeHash, UtcNow, ct);
            _logger.LogWarning("Authorization code exchange failed: redirect_uri mismatch");
            return OAuthTokenResult.Fail(OAuthErrorCode.InvalidGrant, "Redirect URI does not match.");
        }

        // Validate PKCE
        if (!PkceValidator.ValidateCodeChallenge(codeVerifier, authCode.CodeChallenge))
        {
            await _tokens.ExpireAuthorizationCodeAsync(codeHash, UtcNow, ct);
            _logger.LogWarning("Authorization code exchange failed: PKCE validation failed");
            return OAuthTokenResult.Fail(OAuthErrorCode.InvalidGrant, "PKCE code_verifier validation failed.");
        }

        // Of exchanges that passed the checks at the same time, one claims the code. A code that failed
        // them is not claimed: it gave no tokens, so presenting it again is no replay.
        if (!await _tokens.TryClaimAuthorizationCodeAsync(codeHash, UtcNow, ct))
        {
            await RevokeGrantOnCodeReplayAsync(codeHash, ct);
            return InvalidAuthorizationCodeFailure();
        }

        var subject = await _subjectService.GetSubjectByIdAsync(authCode.SubjectId);
        if (subject == null)
        {
            return SubjectNotFoundFailure();
        }

        if (!subject.IsActive)
        {
            _logger.LogWarning("Authorization code exchange failed: subject is not active");
            return InvalidAuthorizationCodeFailure();
        }

        var grant = await _grantService.CreateOrUpdateGrantAsync(
            authCode.ClientEntityId,
            authCode.SubjectId,
            authCode.Scopes,
            limitTo24Hours: authCode.LimitTo24Hours,
            ct: ct
        );

        if (grant is null)
        {
            _logger.LogWarning("Authorization code exchange failed: subject holds no membership of the tenant");
            return InvalidAuthorizationCodeFailure();
        }

        return await MintTokenPairAsync(grant, subject, ct);
    }

    /// <summary>
    /// Handles an authorization code that cannot be claimed. When the code exists and was already
    /// redeemed, the exchange is a replay: whoever holds the code is racing the legitimate client or
    /// replaying a stolen one, and the tokens issued from the first redemption can no longer be
    /// trusted, so the grant behind them is revoked. An unknown or merely expired code is nothing to
    /// act on.
    /// </summary>
    private async Task RevokeGrantOnCodeReplayAsync(string codeHash, CancellationToken ct)
    {
        var replayed = await _tokens.FindAuthorizationCodeAsync(codeHash, ct);

        if (replayed is not { RedeemedAt: not null })
        {
            _logger.LogWarning("Authorization code exchange failed: code unknown or expired");
            return;
        }

        _logger.LogWarning(
            "Authorization code replay detected for subject {SubjectId}", replayed.SubjectId);

        var grant = await _grantService.GetActiveGrantAsync(
            replayed.ClientEntityId, replayed.SubjectId, ct);

        if (grant != null)
        {
            await _grantService.RevokeGrantAsync(grant.Id, ct);
        }
    }

    /// <inheritdoc />
    public async Task<OAuthTokenResult> RefreshAccessTokenAsync(
        string refreshToken,
        string? clientId,
        CancellationToken ct = default
    )
    {
        var tokenHash = _jwtService.HashRefreshToken(refreshToken);

        var oauthToken = await _tokens.FindRefreshTokenAsync(tokenHash, ct);

        if (oauthToken == null)
        {
            return OAuthTokenResult.Fail(OAuthErrorCode.InvalidGrant, "Refresh token is invalid.");
        }

        if (oauthToken.IsRevoked)
        {
            var standing = await _tokens.JudgeRefreshTokenAsync(oauthToken.Id, ReuseGrace, UtcNow, ct);
            if (!standing.IsRedeemable())
            {
                return await RefuseAsync(standing, oauthToken.GrantId, ct);
            }
        }

        if (UtcNow >= oauthToken.ExpiresAt)
        {
            return OAuthTokenResult.Fail(OAuthErrorCode.InvalidGrant, "Refresh token has expired.");
        }

        // Verify grant is still active
        if (oauthToken.Grant == null || oauthToken.Grant.IsRevoked || oauthToken.Grant.ExpiresAt <= UtcNow)
        {
            return RevokedGrantFailure();
        }

        // Verify client_id if provided
        if (!string.IsNullOrEmpty(clientId) && oauthToken.Grant.ClientId != clientId)
        {
            return OAuthTokenResult.Fail(OAuthErrorCode.InvalidGrant, "Client ID does not match.");
        }

        var grant = oauthToken.Grant;
        var subject = await _subjectService.GetSubjectByIdAsync(grant.SubjectId);
        if (subject == null)
        {
            return SubjectNotFoundFailure();
        }

        // Refused before the rotation, so the token stays as it was and
        // refreshes again once the subject is active.
        if (!subject.IsActive)
        {
            return RevokedGrantFailure();
        }

        var newRefreshToken = _jwtService.GenerateRefreshToken();
        var redeemedAs = await _tokens.RedeemRefreshTokenAsync(
            oauthToken.Id,
            new NewOAuthRefreshToken(
                oauthToken.Grant.TenantId,
                oauthToken.GrantId,
                _jwtService.HashRefreshToken(newRefreshToken),
                UtcNow.AddDays(90)),
            ReuseGrace,
            UtcNow,
            ct);

        if (!redeemedAs.IsRedeemable())
        {
            return await RefuseAsync(redeemedAs, oauthToken.GrantId, ct);
        }

        if (redeemedAs != RefreshTokenStanding.Live)
        {
            _logger.LogWarning(
                "Rotated refresh token {TokenId} redeemed again as {Standing} for grant {GrantId}",
                oauthToken.Id, redeemedAs, oauthToken.GrantId);
        }

        // Update grant last used
        await _grantService.UpdateLastUsedAsync(oauthToken.GrantId, null, null, ct);

        var lifetime = GrantTokenLifetime.Of(_jwtService.GetAccessTokenLifetime(), grant.ExpiresAt, _timeProvider.GetUtcNow());
        var accessToken = await GenerateAccessTokenAsync(
            grant.Id, grant.TenantId, grant.Scopes, grant.ClientId, grant.LimitTo24Hours, subject, lifetime);

        var expiresIn = (int)lifetime.TotalSeconds;
        var scopeStr = string.Join(" ", grant.Scopes);

        return OAuthTokenResult.Ok(accessToken, newRefreshToken, expiresIn, scopeStr);
    }

    private async Task<string> GenerateAccessTokenAsync(
        Guid grantId, Guid tenantId, IReadOnlyList<string> scopes, string? clientId, bool limitTo24Hours, Subject subject,
        TimeSpan lifetime)
    {
        var subjectInfo = new SubjectInfo
        {
            Id = subject.Id,
            Name = subject.Name,
            Email = OwnIdentityReads.Allowed(scopes) ? subject.Email : null,
        };

        var roles = await _subjectService.GetSubjectRolesAsync(subject.Id);
        var permissions = ScopeTranslator.ToPermissions(scopes).ToList();

        return _jwtService.GenerateAccessToken(
            subjectInfo,
            permissions,
            roles,
            scopes,
            clientId,
            limitTo24Hours: limitTo24Hours,
            tenantId: tenantId,
            lifetime: lifetime,
            grantId: grantId
        );
    }

    private static OAuthTokenResult RevokedTokenFailure() =>
        OAuthTokenResult.Fail(OAuthErrorCode.InvalidGrant, "Refresh token has been revoked.");

    /// <summary>
    /// The answer to a refresh whose grant is revoked, and to one whose subject is not active, so
    /// the response does not say that the account exists.
    /// </summary>
    private static OAuthTokenResult RevokedGrantFailure() =>
        OAuthTokenResult.Fail(OAuthErrorCode.InvalidGrant, "Authorization grant has been revoked.");

    /// <summary>
    /// The answer to an unknown, expired or spent authorization code, and to one whose subject is
    /// not active, for the reason <see cref="RevokedGrantFailure"/> gives.
    /// </summary>
    private static OAuthTokenResult InvalidAuthorizationCodeFailure() =>
        OAuthTokenResult.Fail(OAuthErrorCode.InvalidGrant, "Authorization code is invalid.");

    /// <summary>
    /// The answer to an unknown or spent device code, and to one whose subject is not active, for
    /// the reason <see cref="RevokedGrantFailure"/> gives.
    /// </summary>
    private static OAuthTokenResult InvalidDeviceCodeFailure() =>
        OAuthTokenResult.Fail(OAuthErrorCode.InvalidGrant, "Device code is invalid.");

    private static OAuthTokenResult SubjectNotFoundFailure() =>
        OAuthTokenResult.Fail(OAuthErrorCode.ServerError, "Subject not found.");

    /// <summary>
    /// Refuses a token that is not redeemable. A reused or retired one also revokes the grant; one
    /// signed out is simply refused.
    /// </summary>
    private async Task<OAuthTokenResult> RefuseAsync(RefreshTokenStanding standing, Guid grantId, CancellationToken ct)
    {
        if (standing is RefreshTokenStanding.Reused or RefreshTokenStanding.Retired)
        {
            await RevokeGrantOnRefreshReuseAsync(grantId, ct);
        }

        return RevokedTokenFailure();
    }

    /// <summary>
    /// Revokes the grant behind a reused refresh token. Revoking the grant also revokes every
    /// refresh token it issued.
    /// </summary>
    private async Task RevokeGrantOnRefreshReuseAsync(Guid grantId, CancellationToken ct)
    {
        _logger.LogWarning(
            "Refresh token reuse detected for grant {GrantId}. Revoking entire grant.", grantId);
        await _grantService.RevokeGrantAsync(grantId, ct);
    }

    /// <inheritdoc />
    public async Task RevokeTokenAsync(
        string token,
        string? tokenTypeHint,
        CancellationToken ct = default
    )
    {
        // Per RFC 7009 Section 2.1 the hint is advisory: if it doesn't resolve the token, the
        // server extends the search to the other types. Both types are therefore always tried.
        if (await RevokeAsRefreshTokenAsync(token, ct))
        {
            return;
        }

        if (await RevokeAsAccessTokenAsync(token, ct))
        {
            return;
        }

        // Per RFC 7009: always return success even if token not found
        _logger.LogDebug("Token revocation: token not found (this is normal per RFC 7009)");
    }

    /// <summary>
    /// Signs out <paramref name="token"/> if it is a stored refresh token with something live to end
    /// (<see cref="IOAuthTokenRepository.RevokeRefreshTokenAsync"/>). Returns whether it was.
    /// </summary>
    private async Task<bool> RevokeAsRefreshTokenAsync(string token, CancellationToken ct)
    {
        var tokenHash = _jwtService.HashRefreshToken(token);

        var refreshToken = await _tokens.FindRefreshTokenAsync(tokenHash, ct);

        if (refreshToken is null)
        {
            return false;
        }

        if (!await _tokens.RevokeRefreshTokenAsync(refreshToken.Id, UtcNow, ct))
        {
            var standing = await _tokens.JudgeRefreshTokenAsync(refreshToken.Id, ReuseGrace, UtcNow, ct);

            // The client signing out holds a retired token, so another party holds the live one.
            if (standing != RefreshTokenStanding.Retired)
            {
                // Its replacement was used and stays signed in, but the phone that signs out must get no more pushes.
                if (standing != RefreshTokenStanding.SignedOut)
                    await _tokens.RemovePushTokensAsync(refreshToken.TenantId, refreshToken.GrantId, ct);
                return false;
            }

            await RevokeGrantOnRefreshReuseAsync(refreshToken.GrantId, ct);
        }

        _logger.LogInformation(
            "OAuthAudit: {Event} token_id={TokenId} grant_id={GrantId}",
            "refresh_token_revoked", refreshToken.Id, refreshToken.GrantId);
        return true;
    }

    /// <summary>
    /// Blocklists <paramref name="token"/> by its <c>jti</c> if it is a valid access-token JWT, and removes the push
    /// tokens of its grant. Returns whether it was. The blocklist entry lives only as long as the token would have,
    /// which is all a stateless token needs.
    /// </summary>
    private async Task<bool> RevokeAsAccessTokenAsync(string token, CancellationToken ct)
    {
        if (!TokenFormat.IsJwt(token))
        {
            return false;
        }

        var validation = _jwtService.ValidateAccessToken(token);
        if (!validation.IsValid || validation.Claims is null)
        {
            return false;
        }

        var claims = validation.Claims;
        if (string.IsNullOrEmpty(claims.JwtId))
        {
            return false;
        }

        var remainingLifetime = claims.ExpiresAt - _timeProvider.GetUtcNow();
        await _revocationCache.RevokeAsync(claims.JwtId, remainingLifetime, ct);

        // After the blocklist, which a registration reads while it holds the grant: one that did not see it is
        // removed here.
        if (claims is { GrantId: { } grantId, TenantId: { } tenantId })
            await _tokens.RemovePushTokensAsync(tenantId, grantId, ct);

        _logger.LogInformation(
            "OAuthAudit: {Event} jti={Jti} grant_id={GrantId}",
            "access_token_revoked", claims.JwtId, claims.GrantId);
        return true;
    }

    /// <inheritdoc />
    public async Task<OAuthTokenResult> ExchangeDeviceCodeAsync(
        string deviceCode,
        string clientId,
        CancellationToken ct = default
    )
    {
        var codeHash = _jwtService.HashRefreshToken(deviceCode);

        var entity = await _tokens.FindDeviceCodeAsync(codeHash, ct);

        if (entity == null)
        {
            _logger.LogWarning("Device code exchange failed: code not found");
            return InvalidDeviceCodeFailure();
        }

        if (entity.ClientId != clientId)
        {
            _logger.LogWarning("Device code exchange failed: client_id mismatch");
            return OAuthTokenResult.Fail(OAuthErrorCode.InvalidGrant, "Client ID does not match.");
        }

        if (UtcNow >= entity.ExpiresAt)
        {
            _logger.LogWarning("Device code exchange failed: code expired");
            return OAuthTokenResult.Fail(OAuthErrorCode.ExpiredToken, "The device code has expired.");
        }

        if (entity.RedeemedAt != null)
        {
            await RevokeGrantOnDeviceCodeReplayAsync(entity.GrantId, ct);
            return InvalidDeviceCodeFailure();
        }

        if (entity.IsDenied)
        {
            _logger.LogWarning("Device code exchange failed: authorization denied");
            return OAuthTokenResult.Fail(OAuthErrorCode.AccessDenied, "The authorization request was denied.");
        }

        // Slow-down check per RFC 8628 Section 3.5
        if (entity.LastPolledAt != null
            && (UtcNow - entity.LastPolledAt.Value).TotalSeconds < entity.Interval)
        {
            await _tokens.BumpDeviceCodeIntervalAsync(entity.Id, 5, ct);
            await _tokens.RecordDevicePollAsync(entity.Id, UtcNow, ct);

            _logger.LogDebug(
                "Device code polling too fast for client {ClientId}, interval increased to at least {Interval}s",
                clientId,
                entity.Interval + 5
            );
            return OAuthTokenResult.Fail(OAuthErrorCode.SlowDown, "Polling too frequently. Increase interval.");
        }

        await _tokens.RecordDevicePollAsync(entity.Id, UtcNow, ct);

        if (!entity.IsApproved || entity.GrantId == null)
        {
            return OAuthTokenResult.Fail(OAuthErrorCode.AuthorizationPending, "The authorization request is still pending.");
        }

        var grantInfo = await LoadGrantAsync(entity.GrantId.Value, ct);

        if (grantInfo == null)
        {
            _logger.LogWarning(
                "Device code exchange failed: grant {GrantId} not found or revoked",
                entity.GrantId
            );
            return await RefuseApprovedDeviceCodeAsync(
                entity.Id, OAuthTokenResult.Fail(OAuthErrorCode.ServerError, "Grant not found."), ct);
        }

        var subject = await _subjectService.GetSubjectByIdAsync(grantInfo.SubjectId);
        if (subject == null)
        {
            return await RefuseApprovedDeviceCodeAsync(entity.Id, SubjectNotFoundFailure(), ct);
        }

        if (!subject.IsActive)
        {
            _logger.LogWarning("Device code exchange failed: subject is not active");
            return await RefuseApprovedDeviceCodeAsync(entity.Id, InvalidDeviceCodeFailure(), ct);
        }

        if (!await _tokens.TryRedeemDeviceCodeAsync(entity.Id, UtcNow, ct))
        {
            await RevokeGrantOnDeviceCodeReplayAsync(entity.GrantId, ct);
            return InvalidDeviceCodeFailure();
        }

        var result = await MintTokenPairAsync(grantInfo, subject, ct);

        await _grantService.UpdateLastUsedAsync(entity.GrantId.Value, null, null, ct);

        _logger.LogInformation(
            "OAuthAudit: {Event} grant_id={GrantId} client_id={ClientId} subject_id={SubjectId}",
            "device_code_exchanged", entity.GrantId, clientId, grantInfo.SubjectId
        );

        return result;
    }

    /// <summary>
    /// Ends an approved device code that cannot be exchanged, so every later poll with it is
    /// answered as one with an unknown code. Deleted rather than redeemed: a redeemed code presented
    /// again revokes its grant as a replay, and the approval may have reused a grant the subject
    /// already holds for the client.
    /// </summary>
    private async Task<OAuthTokenResult> RefuseApprovedDeviceCodeAsync(
        Guid deviceCodeId, OAuthTokenResult failure, CancellationToken ct)
    {
        await _tokens.DeleteDeviceCodeAsync(deviceCodeId, ct);
        return failure;
    }

    /// <summary>
    /// The grant a device code was approved into, with its client; null when it is gone or
    /// revoked.
    /// </summary>
    private async Task<OAuthGrantInfo?> LoadGrantAsync(Guid grantId, CancellationToken ct)
    {
        var grant = await _grants.GetAsync(grantId, ct);
        return grant is null || grant.IsRevoked ? null : OAuthGrantMapper.ToInfo(grant);
    }

    /// <summary>
    /// Revokes the grant issued from a device code that was presented again after it was
    /// exchanged, for the reason <see cref="RevokeGrantOnCodeReplayAsync"/> gives.
    /// </summary>
    private async Task RevokeGrantOnDeviceCodeReplayAsync(Guid? grantId, CancellationToken ct)
    {
        _logger.LogWarning("Device code replay detected for grant {GrantId}", grantId);
        if (grantId != null)
        {
            await _grantService.RevokeGrantAsync(grantId.Value, ct);
        }
    }

    /// <summary>
    /// Mint an access + refresh token pair for a grant whose subject the caller has checked is
    /// active.
    /// </summary>
    private async Task<OAuthTokenResult> MintTokenPairAsync(
        OAuthGrantInfo grant, Subject subject, CancellationToken ct)
    {
        var lifetime = GrantTokenLifetime.Of(_jwtService.GetAccessTokenLifetime(), grant.ExpiresAt, _timeProvider.GetUtcNow());
        var accessToken = await GenerateAccessTokenAsync(
            grant.Id, grant.TenantId, grant.Scopes, grant.ClientId, grant.LimitTo24Hours, subject, lifetime);

        // Generate and store refresh token
        var refreshToken = _jwtService.GenerateRefreshToken();
        var tokenHash = _jwtService.HashRefreshToken(refreshToken);

        await _tokens.StoreRefreshTokenAsync(
            new NewOAuthRefreshToken(grant.TenantId, grant.Id, tokenHash, UtcNow.AddDays(90)), ct);

        // Update grant last used timestamp
        await _grantService.UpdateLastUsedAsync(grant.Id, null, null, ct);

        _logger.LogInformation(
            "OAuthAudit: {Event} grant_id={GrantId} client_id={ClientId} subject_id={SubjectId} scopes={Scopes}",
            "token_issued", grant.Id, grant.ClientId, grant.SubjectId, string.Join(" ", grant.Scopes));

        var expiresIn = (int)lifetime.TotalSeconds;
        var scope = string.Join(" ", grant.Scopes);

        return OAuthTokenResult.Ok(accessToken, refreshToken, expiresIn, scope);
    }
}
