using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Validates a bearer JWT down to the point where a transport has to decide for itself, so every
/// transport runs the one chain in the one order. Token introspection still carries its own copy;
/// it answers a different question (describing a token rather than admitting one).
///
/// The tenant pin is deliberately NOT decided here. The transports disagree on purpose: an HTTP
/// request accepts an unpinned token because <c>MemberScopeMiddleware</c> re-resolves membership
/// per request, and a tenant hub requires the pin to match its connection because nothing
/// re-checks after the handshake. Callers read <see cref="JwtClaims.TenantId"/> off the result and
/// apply their own.
/// </summary>
public interface IJwtCredentialValidator
{
    /// <summary>
    /// Validates <paramref name="token"/>'s signature and lifetime, then checks that the token has
    /// not been revoked and the grant behind it is live: neither revoked nor past its expiry. The claims
    /// returned are what the token and its grant both give now (<see cref="GrantNarrowing"/>).
    /// </summary>
    Task<JwtCredentialResult> ValidateAsync(string token, CancellationToken cancellationToken = default);
}

/// <summary>Why a JWT credential was refused.</summary>
public enum JwtCredentialRejection
{
    /// <summary>Signature, lifetime, issuer or audience did not hold up.</summary>
    Invalid,

    /// <summary>The token has been revoked, or the grant it was minted against is revoked or expired.</summary>
    Revoked,
}

/// <summary>
/// The outcome of <see cref="IJwtCredentialValidator.ValidateAsync"/>. A valid result carries the
/// claims; the caller still owes the tenant-pin decision.
/// </summary>
public sealed record JwtCredentialResult
{
    private JwtCredentialResult() { }

    /// <summary>The validated claims, or <see langword="null"/> when the credential was refused.</summary>
    public JwtClaims? Claims { get; private init; }

    /// <summary>Why it was refused, or <see langword="null"/> when it was not.</summary>
    public JwtCredentialRejection? Rejection { get; private init; }

    /// <summary>
    /// The grant the token was minted against, when that grant being revoked or expired is why the
    /// token was refused. Null for a token refused for itself, and for one a live grant gives nothing of now,
    /// which the app can renew.
    /// </summary>
    public Guid? RefusedGrantId { get; private init; }

    /// <summary>
    /// The grant of a token that ran out. The grant can have ended too: a token lives no longer than its
    /// grant (<see cref="GrantTokenLifetime"/>). Nothing here has read it.
    /// </summary>
    public Guid? ExpiredTokenGrantId { get; internal init; }

    /// <summary>Diagnostic detail for logging. Never surfaced to the caller of the API.</summary>
    public string? Error { get; private init; }

    /// <summary>Whether the credential survived validation.</summary>
    public bool IsValid => Claims is not null;

    internal static JwtCredentialResult Valid(JwtClaims claims) => new() { Claims = claims };

    internal static JwtCredentialResult Refused(JwtCredentialRejection rejection, string error, Guid? refusedGrantId = null) =>
        new() { Rejection = rejection, Error = error, RefusedGrantId = refusedGrantId };
}

/// <summary>
/// Holds an access token to its grant as the grant is now. A token's scopes are fixed when it is minted.
/// </summary>
public static class GrantNarrowing
{
    /// <summary>
    /// Cuts <paramref name="claims"/> to what <paramref name="grant"/> also gives; a grant widened since adds
    /// nothing. False when scopes the token carried are all gone, so it authorizes nothing.
    /// </summary>
    public static bool TryNarrowTo(this JwtClaims claims, OAuthGrantState grant)
    {
        claims.LimitTo24Hours |= grant.LimitTo24Hours;
        if (claims.Scopes.Count == 0)
            return true;

        var carried = Scope.Normalize(claims.Scopes);
        var given = Scope.Normalize(grant.Scopes);
        if (carried.All(scope => Scope.Satisfies(given, scope)))
            return true;

        claims.Scopes = [.. Scope.Common(carried, given).Order(StringComparer.Ordinal)];
        claims.Permissions = [.. ScopeTranslator.ToPermissions(claims.Scopes)];
        return claims.Scopes.Count > 0;
    }
}

/// <inheritdoc cref="IJwtCredentialValidator"/>
public sealed class JwtCredentialValidator : IJwtCredentialValidator
{
    private readonly IJwtService _jwtService;
    private readonly IOAuthGrantService _grantService;
    private readonly IOAuthTokenRevocationCache _revocationCache;
    private readonly ILogger<JwtCredentialValidator> _logger;

    public JwtCredentialValidator(
        IJwtService jwtService,
        IOAuthGrantService grantService,
        IOAuthTokenRevocationCache revocationCache,
        ILogger<JwtCredentialValidator> logger)
    {
        _jwtService = jwtService;
        _grantService = grantService;
        _revocationCache = revocationCache;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<JwtCredentialResult> ValidateAsync(
        string token, CancellationToken cancellationToken = default)
    {
        var validation = _jwtService.ValidateAccessToken(token);
        if (!validation.IsValid || validation.Claims is null)
        {
            _logger.LogDebug("JWT validation failed: {Error}", validation.Error);
            return JwtCredentialResult.Refused(
                JwtCredentialRejection.Invalid, validation.Error ?? "Invalid token")
                with
            {
                ExpiredTokenGrantId = validation.ErrorCode == JwtValidationError.Expired
                        ? _jwtService.GetGrantOfExpiredToken(token)
                        : null,
            };
        }

        var claims = validation.Claims;

        if (claims.GrantId.HasValue)
        {
            // A grant-bound token is always minted with its grant's tenant pin. One arriving
            // without a pin cannot have its grant looked up, so it cannot be shown to be live.
            if (!claims.TenantId.HasValue)
            {
                _logger.LogWarning(
                    "Access token carries grant {GrantId} without a tenant pin", claims.GrantId);
                return JwtCredentialResult.Refused(
                    JwtCredentialRejection.Revoked, "Token has been revoked");
            }

            if (await _grantService.FindLiveGrantAsync(claims.GrantId.Value, claims.TenantId.Value, cancellationToken)
                is not { } grant)
            {
                _logger.LogDebug(
                    "Access token's grant is revoked or expired (grant: {GrantId})", claims.GrantId);
                return JwtCredentialResult.Refused(
                    JwtCredentialRejection.Revoked, "Token has been revoked", claims.GrantId);
            }

            if (!claims.TryNarrowTo(grant))
            {
                // A token with no scope left would read as one that carries no delegation at all.
                _logger.LogDebug(
                    "Access token holds nothing its grant still gives (grant: {GrantId})", claims.GrantId);
                return JwtCredentialResult.Refused(
                    JwtCredentialRejection.Revoked, "Token has been revoked");
            }
        }

        if (!string.IsNullOrEmpty(claims.JwtId)
            && await _revocationCache.IsRevokedAsync(claims.JwtId, cancellationToken))
        {
            _logger.LogDebug("Access token has been revoked (jti: {Jti})", claims.JwtId);
            return JwtCredentialResult.Refused(
                JwtCredentialRejection.Revoked, "Token has been revoked");
        }

        return JwtCredentialResult.Valid(claims);
    }
}
