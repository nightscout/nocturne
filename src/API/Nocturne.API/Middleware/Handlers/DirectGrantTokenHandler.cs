using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Auth.RefusedKeys;

namespace Nocturne.API.Middleware.Handlers;

/// <summary>
/// Authentication handler for opaque direct grant tokens.
/// Validates tokens by SHA-256 hashing and looking up the grant in the database, falling back to
/// the digest-prefix rule for a token of Nightscout's form.
/// Accepts the token via the <c>Authorization: Bearer</c> header or the Nightscout-style
/// <c>?token=</c> query parameter (how xDrip4iOS and other Nightscout uploaders send it).
/// Skips JWT-formatted tokens (starting with "eyJ") to let other handlers process them.
/// </summary>
public class DirectGrantTokenHandler : IAuthHandler
{
    /// <summary>
    /// Prefix identifying opaque direct grant tokens (see <see cref="Controllers.Authentication.DirectGrantController"/>).
    /// </summary>
    internal const string TokenPrefix = "noc_";

    /// <summary>
    /// Handler priority (150 - after session cookies, before OIDC and the session bearer handler)
    /// </summary>
    public int Priority => 150;

    /// <summary>
    /// Handler name for logging
    /// </summary>
    public string Name => "DirectGrantTokenHandler";

    private readonly IOAuthGrantRepository _grants;
    private readonly TimeProvider _timeProvider;
    private readonly LastUsedClaims _lastUsedClaims;
    private readonly ILogger<DirectGrantTokenHandler> _logger;

    /// <summary>
    /// Creates a new instance of DirectGrantTokenHandler
    /// </summary>
    /// <param name="grants">The stored grants, pinned per read to the request's tenant.</param>
    /// <param name="timeProvider">Gives the instant a grant must be active at.</param>
    /// <param name="lastUsedClaims">Decides which concurrent request stamps the grant.</param>
    /// <param name="logger">Logs each lookup's outcome and a failed last-used stamp.</param>
    public DirectGrantTokenHandler(
        IOAuthGrantRepository grants,
        TimeProvider timeProvider,
        LastUsedClaims lastUsedClaims,
        ILogger<DirectGrantTokenHandler> logger)
    {
        _grants = grants;
        _timeProvider = timeProvider;
        _lastUsedClaims = lastUsedClaims;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<AuthResult> AuthenticateAsync(HttpContext context)
    {
        var (token, rawToken) = ExtractToken(context);
        if (string.IsNullOrEmpty(token))
        {
            return AuthResult.Skip();
        }

        // Deliberately looser than TokenFormat.IsJwt: a malformed JWT still belongs to the JWT
        // handlers, and no noc_ token can open with a Base64-URL JSON header.
        if (token.StartsWith("eyJ", StringComparison.Ordinal))
        {
            return AuthResult.Skip();
        }

        // Direct grants are tenant-scoped — only match grants for the resolved tenant
        var tenantCtx = context.GetTenantContext();
        if (tenantCtx is null)
        {
            return AuthResult.Skip();
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (await FindActiveGrantAsync(
                _grants, token, tenantCtx.TenantId, now, context.RequestAborted, rawToken)
            is not var (grant, membership))
        {
            context.PresentKey(PresentedKey.Unmatched(DirectGrantLookups.OfToken(token, rawToken)));
            _logger.LogDebug("No matching direct grant found for token");
            return AuthResult.Skip();
        }

        context.PresentKey(PresentedKey.Of(grant.Id));
        new RequestMembership(grant.SubjectId, tenantCtx.TenantId, MembershipFacts.From(membership)).StoreOn(context);

        // Update last used metadata (fire and forget via separate context)
        if (_lastUsedClaims.TryClaim(grant.Id, grant.LastUsedAt))
        {
            _ = RecordLastUsedAsync(
                _grants, _logger, grant.Id, tenantCtx.TenantId,
                context.GetClientAddress(),
                context.Request.Headers.UserAgent.FirstOrDefault());
        }

        _logger.LogDebug("Direct grant authentication successful for grant {GrantId}, subject {SubjectId}",
            grant.Id, grant.SubjectId);

        return AuthResult.Success(new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.DirectGrant,
            SubjectId = grant.SubjectId,
            Scopes = [.. grant.Scopes],
            TokenId = grant.Id,
            // MemberScopeMiddleware applies the membership's limit on top of this one.
            LimitTo24Hours = grant.LimitTo24Hours,
        });
    }

    /// <summary>
    /// Finds the active direct grant <paramref name="token"/> identifies on
    /// <paramref name="tenantId"/>, with its subject's membership of that tenant read in the same
    /// statement, or null when there is none.
    /// </summary>
    /// <remarks>
    /// Reads pinned to <paramref name="tenantId"/>, for the reason on
    /// <see cref="IOAuthGrantRepository.FindLiveDirectGrantAsync(Guid, DirectGrantLookup, DateTime, CancellationToken)"/>.
    /// </remarks>
    /// <param name="grants">The stored grants.</param>
    /// <param name="token">The presented token, <c>noc_</c>-prefixed.</param>
    /// <param name="tenantId">The tenant the grant must belong to.</param>
    /// <param name="now">The instant the grant must be active at.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="legacyToken">
    /// The credential exactly as presented (<see cref="DirectGrantLookups.OfToken"/>).
    /// </param>
    internal static async Task<AuthenticatedDirectGrant?> FindActiveGrantAsync(
        IOAuthGrantRepository grants,
        string token,
        Guid tenantId,
        DateTime now,
        CancellationToken ct = default,
        string? legacyToken = null)
    {
        foreach (var lookup in DirectGrantLookups.OfToken(token, legacyToken))
        {
            if (await grants.FindLiveDirectGrantAsync(tenantId, lookup, now, ct) is { } found)
                return found;
        }

        return null;
    }

    /// <summary>
    /// Extracts a direct grant token from the request. Accepts the <c>Authorization: Bearer</c>
    /// header (any opaque value) or the Nightscout-style <c>?token=</c> query parameter — how
    /// xDrip4iOS and other Nightscout uploaders send their credential.
    /// </summary>
    /// <remarks>
    /// On the query-parameter path the <c>noc_</c> prefix is normalized in: uploaders routinely
    /// drop the human-facing marker and send only the secret suffix, so both <c>noc_&lt;secret&gt;</c>
    /// and a bare <c>&lt;secret&gt;</c> resolve to the same grant. The raw value is returned alongside
    /// it because a classic Nightscout <c>name-hash</c> token is matched by digest prefix rather
    /// than by hash, and a bare digest stops parsing as one once a prefix is prepended.
    /// A value that isn't one of our credentials matches no grant and falls through (Skip).
    /// </remarks>
    /// <returns>
    /// The value to hash, and the value as presented. Both are null when no credential was sent.
    /// </returns>
    private static (string? Normalized, string? Raw) ExtractToken(HttpContext context)
    {
        var bearer = context.Request.GetAuthorizationCredential();
        if (!string.IsNullOrEmpty(bearer))
        {
            return (bearer, bearer);
        }

        var queryToken = context.Request.GetQueryToken();
        if (!string.IsNullOrEmpty(queryToken))
        {
            return (WithPrefix(queryToken), queryToken);
        }

        return (null, null);
    }

    /// <summary>A token as <c>?token=</c> gives it, with <see cref="TokenPrefix"/> added when it is missing.</summary>
    internal static string WithPrefix(string token) =>
        token.StartsWith(TokenPrefix, StringComparison.Ordinal) ? token : TokenPrefix + token;

    /// <summary>
    /// Stamps when, from where and by what a grant was last presented.
    /// </summary>
    /// <remarks>
    /// Pinned to <paramref name="tenantId"/>, for the reason given on
    /// <see cref="FindActiveGrantAsync"/>. Every caller starts it fire-and-forget from a request that
    /// has already authenticated, so a failure is logged and swallowed rather than surfaced.
    /// </remarks>
    /// <param name="grants">The stored grants.</param>
    /// <param name="logger">Where a failure is reported.</param>
    /// <param name="grantId">The grant that was presented.</param>
    /// <param name="tenantId">The tenant the grant belongs to.</param>
    /// <param name="ipAddress">The caller's address, when the connection has one.</param>
    /// <param name="userAgent">The caller's user-agent, when it sent one.</param>
    internal static async Task RecordLastUsedAsync(
        IOAuthGrantRepository grants,
        ILogger logger,
        Guid grantId,
        Guid tenantId,
        string? ipAddress,
        string? userAgent)
    {
        try
        {
            await grants.RecordUseAsync(
                tenantId, grantId, DateTime.UtcNow, new GrantPresentation(ipAddress, userAgent), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to update last used metadata for grant {GrantId}", grantId);
        }
    }
}
