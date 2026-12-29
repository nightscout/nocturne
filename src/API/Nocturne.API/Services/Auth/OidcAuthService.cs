using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Nocturne.API.Helpers;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.API.Multitenancy;
using Nocturne.API.Models.OAuth;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Handles OpenID Connect authentication flows including login, session refresh,
/// logout, and account linking.
/// </summary>
/// <seealso cref="IOidcAuthService"/>
/// <seealso cref="IOidcProviderService"/>
/// <seealso cref="ISessionService"/>
/// <seealso cref="ISubjectService"/>
public class OidcAuthService : IOidcAuthService
{
    private readonly IOidcProviderService _providerService;
    private readonly ISubjectService _subjectService;
    private readonly ISessionService _sessionService;
    private readonly IJwtService _jwtService;
    private readonly IRefreshTokenService _refreshTokenService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ITenantMemberService _tenantMemberService;
    private readonly IMemberInviteService _memberInviteService;
    private readonly ITenantCreationInviteService _tenantCreationInvites;
    private readonly ITenantRepository _tenants;
    private readonly IRelaySignIn _relaySignIn;
    private readonly SignInCompletion _signIn;
    private readonly IOidcProviderGrantService _providerGrants;
    private readonly PendingIdentityLinkService _pendingLinks;
    private readonly IDataProtector _stateProtector;
    private readonly ITimeLimitedDataProtector _providerUserProtector;
    private readonly OidcOptions _options;
    private readonly BaseDomainOptions _baseDomain;
    private readonly ILogger<OidcAuthService> _logger;

    /// <summary>
    /// Initialises a new <see cref="OidcAuthService"/>.
    /// </summary>
    /// <param name="providerService">Service for resolving and caching OIDC provider configurations.</param>
    /// <param name="subjectService">Service for finding or creating subjects from OIDC identities.</param>
    /// <param name="sessionService">Service for issuing and rotating first-party sessions.</param>
    /// <param name="jwtService">Service for generating Nocturne access tokens (non-rotation refresh path only).</param>
    /// <param name="refreshTokenService">Service for validating refresh tokens (non-rotation refresh path only).</param>
    /// <param name="httpClientFactory">Factory for the <c>OidcProvider</c> named HTTP client.</param>
    /// <param name="tenantMemberService">Service for verifying tenant membership before issuing a login session.</param>
    /// <param name="memberInviteService">Service for accepting an invite named by the login's return URL.</param>
    /// <param name="tenantCreationInvites">Reads the tenant-creation link a tenantless login returns to.</param>
    /// <param name="tenants">Finds the sole tenant a tenantless host serves, for a join link handed out there.</param>
    /// <param name="signIn">Finishes a login once the identity is proved and admitted.</param>
    /// <param name="providerGrants">Keeps the refresh token of a provider whose grant is revoked when the identity goes.</param>
    /// <param name="relaySignIn">Authenticates this instance to Nocturne Relay's sign-in broker and checks its ID tokens.</param>
    /// <param name="pendingLinks">Offers a refused identity to the account its verified address names.</param>
    /// <param name="dataProtectionProvider">Provider for the protector that authenticates the state parameter.</param>
    /// <param name="options">OIDC session and state configuration options.</param>
    /// <param name="baseDomainOptions">Base domain configuration for building the public redirect URIs.</param>
    /// <param name="logger">Logger instance.</param>
    public OidcAuthService(
        IOidcProviderService providerService,
        ISubjectService subjectService,
        ISessionService sessionService,
        IJwtService jwtService,
        IRefreshTokenService refreshTokenService,
        IHttpClientFactory httpClientFactory,
        ITenantMemberService tenantMemberService,
        IMemberInviteService memberInviteService,
        ITenantCreationInviteService tenantCreationInvites,
        ITenantRepository tenants,
        SignInCompletion signIn,
        IOidcProviderGrantService providerGrants,
        IRelaySignIn relaySignIn,
        PendingIdentityLinkService pendingLinks,
        IDataProtectionProvider dataProtectionProvider,
        IOptions<OidcOptions> options,
        IOptions<BaseDomainOptions> baseDomainOptions,
        ILogger<OidcAuthService> logger
    )
    {
        _providerService = providerService;
        _subjectService = subjectService;
        _sessionService = sessionService;
        _jwtService = jwtService;
        _refreshTokenService = refreshTokenService;
        _httpClientFactory = httpClientFactory;
        _tenantMemberService = tenantMemberService;
        _memberInviteService = memberInviteService;
        _tenantCreationInvites = tenantCreationInvites;
        _tenants = tenants;
        _signIn = signIn;
        _providerGrants = providerGrants;
        _relaySignIn = relaySignIn;
        _pendingLinks = pendingLinks;
        _stateProtector = dataProtectionProvider.CreateProtector("Nocturne.Oidc.State");
        _providerUserProtector = dataProtectionProvider
            .CreateProtector("Nocturne.Oidc.ProviderUser")
            .ToTimeLimitedDataProtector();
        _options = options.Value;
        _baseDomain = baseDomainOptions.Value;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool IsRelayIssuer(string? issuer) => issuer is not null && issuer == _relaySignIn.Issuer;

    /// <inheritdoc />
    public async Task<OidcAuthorizationRequest> GenerateAuthorizationUrlAsync(
        Guid? providerId,
        string? returnUrl = null,
        string? tenantSlug = null,
        string? upstream = null
    )
    {
        OidcProvider provider;

        if (providerId.HasValue)
        {
            provider =
                await _providerService.GetProviderByIdAsync(providerId.Value)
                ?? throw new InvalidOperationException($"OIDC provider {providerId} not found");
        }
        else
        {
            var providers = await _providerService.GetEnabledProvidersAsync();
            provider =
                providers.FirstOrDefault(p => !p.ClientSecretUnreadable)
                ?? throw new InvalidOperationException("No OIDC providers configured");
        }

        if (!provider.IsEnabled)
        {
            throw new InvalidOperationException($"OIDC provider {provider.Name} is not enabled");
        }

        // Get discovery document for authorization endpoint
        var discoveryDoc =
            await _providerService.GetDiscoveryDocumentAsync(provider.Id)
            ?? throw new InvalidOperationException(
                $"Could not fetch OIDC discovery document for {provider.Name}"
            );

        // Generate state parameter (includes return URL, provider ID, and nonce)
        var stateData = new OidcStateData
        {
            ProviderId = provider.Id,
            ReturnUrl = returnUrl ?? "/",
            Nonce = GenerateRandomString(32),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.Add(_options.State.Lifetime),
            Intent = "login",
            TenantSlug = tenantSlug,
        };

        return await BuildAuthorizationUrlAsync(provider, stateData, returnUrl, upstream: upstream);
    }

    /// <remarks>
    /// <c>upstream</c> is, for Nocturne Relay, the upstream provider (<see cref="RelayUpstreams"/>) to
    /// send the person straight to, past the relay's chooser. It is refused for any other provider, and
    /// for one the relay's discovery document does not list.
    /// </remarks>
    private async Task<OidcAuthorizationRequest> BuildAuthorizationUrlAsync(
        OidcProvider provider,
        OidcStateData stateData,
        string? returnUrl,
        string callbackPath = LoginCallbackPath,
        string? upstream = null
    )
    {
        if (provider.ClientSecretUnreadable)
            throw new InvalidOperationException($"The stored client secret of {provider.Name} cannot be decrypted");

        var discoveryDoc =
            await _providerService.GetDiscoveryDocumentAsync(provider.Id)
            ?? throw new InvalidOperationException(
                $"Could not fetch OIDC discovery document for {provider.Name}"
            );

        var idp = upstream is null
            ? null
            : (provider.IsNocturneRelay ? RelayUpstreams.Listed(discoveryDoc, upstream) : null)
                ?? throw new InvalidOperationException($"{provider.Name} does not offer sign-in with that provider");

        if (provider.IsNocturneRelay || SupportsPkce(discoveryDoc))
            stateData.CodeVerifier = PkceValidator.GenerateCodeVerifier();
        var state = EncodeState(stateData);

        var authUrl = BuildAuthorizationUrl(
            discoveryDoc.AuthorizationEndpoint,
            provider.ClientId,
            RedirectUriFor(provider, callbackPath),
            provider.Scopes,
            state,
            stateData.Nonce,
            stateData.CodeVerifier is { } verifier ? PkceValidator.ComputeCodeChallenge(verifier) : null,
            // Apple sends the code back as a form POST whenever a scope is asked for.
            responseMode: provider.ProviderType == OidcProviderType.Apple ? "form_post" : null,
            idp: idp
        );

        return new OidcAuthorizationRequest
        {
            AuthorizationUrl = authUrl,
            State = state,
            Nonce = stateData.Nonce,
            ProviderId = provider.Id,
            ReturnUrl = stateData.ReturnUrl,
            ExpiresAt = stateData.ExpiresAt,
        };
    }

    private record CallbackParseResult(
        bool Success,
        string? Error,
        string? ErrorDescription,
        OidcStateData? StateData,
        OidcProvider? Provider,
        OidcIdTokenClaims? Claims,
        string? ProviderRefreshToken
    )
    {
        public static CallbackParseResult Fail(string error, string? desc = null) =>
            new(false, error, desc, null, null, null, null);
        public static CallbackParseResult Ok(
            OidcStateData s, OidcProvider p, OidcIdTokenClaims c, string? providerRefreshToken) =>
            new(true, null, null, s, p, c, providerRefreshToken);
    }

    /// <summary>
    /// Checks what the callback carried and exchanges its code for who signed in at the provider.
    /// <paramref name="callbackIssuer"/> is the <c>iss</c> the callback carried (RFC 9207). Nocturne Relay always
    /// sends it, and a relay sign-in whose callback names another issuer, or none, is refused: a mix-up between
    /// providers.
    /// </summary>
    private async Task<CallbackParseResult> ValidateCallbackAndParseIdTokenAsync(
        string code, string state, string expectedState, string callbackPath, string? callbackIssuer,
        string? providerUser = null)
    {
        if (string.IsNullOrEmpty(state) || state != expectedState)
        {
            return CallbackParseResult.Fail(
                "invalid_state",
                "State parameter mismatch - possible CSRF attack");
        }

        OidcStateData stateData;
        try
        {
            stateData = DecodeState(state);
        }
        catch (Exception ex)
        {
            // Also the forgery path: an unprotectable state was not issued by this instance.
            _logger.LogWarning(ex, "Rejected an OIDC state that failed to decode");
            return CallbackParseResult.Fail("invalid_state", "Invalid state format");
        }

        if (stateData.ExpiresAt < DateTimeOffset.UtcNow)
        {
            return CallbackParseResult.Fail("expired_state", "Authentication request has expired");
        }

        var provider = await _providerService.GetProviderByIdAsync(stateData.ProviderId);
        if (provider == null || !provider.IsEnabled)
        {
            return CallbackParseResult.Fail("invalid_provider", "OIDC provider not found or disabled");
        }

        if (provider.ClientSecretUnreadable)
        {
            return CallbackParseResult.Fail("provider_error", "The stored client secret of this provider cannot be read");
        }

        if (provider.IsNocturneRelay && callbackIssuer != provider.IssuerUrl)
        {
            return CallbackParseResult.Fail("invalid_issuer", "The callback names another issuer");
        }

        var discoveryDoc = await _providerService.GetDiscoveryDocumentAsync(provider.Id);
        if (discoveryDoc == null)
        {
            return CallbackParseResult.Fail("provider_error", "Could not fetch provider configuration");
        }

        RelayClientAuthentication? relayClient = null;
        if (provider.IsNocturneRelay)
        {
            if (stateData.CodeVerifier is null
                || await _relaySignIn.CreateClientAssertionAsync(provider.ClientId, CancellationToken.None) is not { } assertion)
            {
                return CallbackParseResult.Fail(EnumWireNames<AuthErrorCode>.Of(AuthErrorCode.RelayUnavailable), "This server cannot authenticate to Nocturne Relay now");
            }
            relayClient = new RelayClientAuthentication(assertion);
        }

        OidcProviderTokenResponse providerTokens;
        try
        {
            providerTokens = await ExchangeCodeForTokensAsync(
                discoveryDoc.TokenEndpoint,
                code,
                provider,
                RedirectUriFor(provider, callbackPath),
                stateData.CodeVerifier,
                relayClient
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Token exchange failed");
            // The relay refuses a code once the plan has ended since the sign-in started, among other
            // reasons it does not name at the token endpoint.
            return provider.IsNocturneRelay
                ? CallbackParseResult.Fail(
                    EnumWireNames<AuthErrorCode>.Of(AuthErrorCode.RelayUnavailable),
                    RelaySignInErrors.Describe(AuthErrorCode.RelayUnavailable))
                : CallbackParseResult.Fail("token_exchange_failed", ex.Message);
        }

        OidcIdTokenClaims idTokenClaims;
        try
        {
            if (provider.ProviderType == OidcProviderType.OAuth2)
            {
                // OAuth2 providers issue no ID token (and no nonce); identity comes from the userinfo endpoint.
                idTokenClaims = await FetchOAuth2UserClaimsAsync(provider, discoveryDoc, providerTokens.AccessToken);
            }
            else
            {
                idTokenClaims = ParseIdToken(
                    providerTokens.IdToken, provider, discoveryDoc.Issuer, DateTimeOffset.UtcNow);

                // The token comes from the relay's token endpoint over TLS like any other, but the
                // relay brokers other providers' identities, so its own signature and its exact
                // issuer are checked as well.
                if (provider.IsNocturneRelay
                    && (idTokenClaims.Iss != provider.IssuerUrl
                        || !await _relaySignIn.IsSignedByRelayAsync(providerTokens.IdToken, CancellationToken.None)))
                {
                    return CallbackParseResult.Fail("invalid_id_token", "The ID token was not signed by Nocturne Relay");
                }

                // Required, not conditional: every state this service issues carries a nonce, so
                // an absent one means the ID token cannot be bound to this authorization request.
                if (string.IsNullOrEmpty(stateData.Nonce) || idTokenClaims.Nonce != stateData.Nonce)
                {
                    return CallbackParseResult.Fail("invalid_nonce", "ID token nonce mismatch");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve identity from provider response");
            return CallbackParseResult.Fail("invalid_id_token", ex.Message);
        }

        if (provider.ProviderType == OidcProviderType.Apple
            && string.IsNullOrEmpty(idTokenClaims.Name)
            && ReadProviderUserName(providerUser, state) is { } name)
        {
            idTokenClaims.Name = name;
        }

        return CallbackParseResult.Ok(stateData, provider, idTokenClaims, providerTokens.RefreshToken);
    }

    /// <inheritdoc />
    public async Task<OidcCallbackResult> HandleCallbackAsync(
        string code,
        string state,
        string expectedState,
        string? ipAddress = null,
        string? userAgent = null,
        Guid? currentTenantId = null,
        string? trustedDeviceToken = null,
        string? providerUser = null,
        string? callbackIssuer = null
    )
    {
        var parsed = await ValidateCallbackAndParseIdTokenAsync(
            code, state, expectedState, LoginCallbackPath, callbackIssuer, providerUser);
        if (!parsed.Success)
        {
            return OidcCallbackResult.Failed(parsed.Error ?? "callback_failed", parsed.ErrorDescription);
        }

        // A provider that registers one redirect URI for every flow (Apple) accepts a link or setup
        // code here, so the state's intent is what keeps the flows apart.
        if (parsed.StateData!.Intent != "login")
        {
            return OidcCallbackResult.Failed("invalid_intent", "State was not issued for a login flow");
        }

        var result = await CompleteLoginAsync(
            parsed.StateData!, parsed.Provider!, parsed.Claims!, currentTenantId, ipAddress, userAgent,
            trustedDeviceToken);

        // Kept whether or not a session was issued: an identity the login found or created has to
        // have its grant revocable when it goes.
        await _providerGrants.KeepAsync(parsed.Provider!, parsed.Claims!.Sub, parsed.ProviderRefreshToken);

        return result;
    }

    /// <summary>
    /// Identifies an external identity that has no subject in audit rows and logs. A digest, not
    /// the sub claim, because a mapped OAuth2 provider can make the sub a login name or an email,
    /// and a row with no subject is never scrubbed when a person is deleted.
    /// </summary>
    internal static string ExternalIdentityDigest(string issuer, string sub) =>
        HashUtils.Sha256Hex(issuer + "\n" + sub);

    /// <summary>
    /// Completes a login after the OIDC callback has been validated and the ID token parsed:
    /// looks up the subject the external identity is linked to, refuses it when deactivated,
    /// enforces tenant membership, and only then records the sign-in on the subject (creating it
    /// for an identity not seen before) and hands it to <see cref="SignInCompletion"/>. Because an
    /// OIDC identity resolves to a <em>global</em> subject, a valid external identity must still be
    /// a member of <paramref name="currentTenantId"/> before a session is issued; otherwise any
    /// external identity could mint a session on any tenant's subdomain. With no tenant resolved,
    /// only an existing subject, or a first-time identity holding a link that authorises an
    /// account, is admitted. A sign-in refused here writes no subject, identity link or profile
    /// change; the completion checks a member's membership again after them. A refused identity no
    /// account holds may instead be offered to the account its verified address names
    /// (<see cref="PendingIdentityLinkService.OfferAsync"/>), whose owner is asked to add it after
    /// a sign-in of their own.
    /// Extracted from <see cref="HandleCallbackAsync"/> so the membership gate can be unit-tested
    /// without exercising the OIDC code exchange.
    /// </summary>
    internal async Task<OidcCallbackResult> CompleteLoginAsync(
        OidcStateData stateData,
        OidcProvider provider,
        OidcIdTokenClaims idTokenClaims,
        Guid? currentTenantId,
        string? ipAddress,
        string? userAgent,
        string? trustedDeviceToken = null)
    {
        var existing = await _subjectService.FindFromOidcAsync(idTokenClaims.Sub, provider.IssuerUrl);

        // A failed callback rather than NotAMember, which would offer a deactivated account the
        // membership request.
        if (existing is { IsActive: false })
        {
            _logger.LogWarning("OIDC login denied: subject {SubjectId} is deactivated", existing.Id);
            return OidcCallbackResult.Failed("callback_failed", "Authentication failed");
        }

        // Cross-tenant guard: deny, without issuing a session, when the authenticated
        // identity is not a member of the tenant being logged into, and holds no invite to it.
        // The per-request membership gate in AuthenticationMiddleware would block this subject's
        // data access anyway, but only after a session (and a "logged in" UI) already existed.
        //
        // Two conditions, because either one alone leaves a gap.
        //
        // A resolved tenant always requires membership. A callback delivered to a tenant
        // subdomain resolves that tenant wherever the login started, so an apex-minted state
        // (no slug) replayed at {tenant}.{basedomain} arrives here with a tenant resolved;
        // keying only off the slug would skip the check for exactly that case.
        //
        // A state that names a tenant also requires one to have resolved. Such a state was
        // minted by a tenant login and must have been bounced to that subdomain, so an
        // unresolved tenant means something upstream failed, and treating that as "nothing to
        // check" is how the gate silently disappeared when the state encoding changed.
        //
        // With no tenant at all, a subject is global, so an existing one is admitted. There is no
        // open sign-up: a first-time identity is admitted only by a link that authorises an account.
        var admitted = false;
        var admittedByInvite = false;
        if (currentTenantId is { } tenantId)
        {
            admitted = existing is not null && await _tenantMemberService.IsMemberAsync(existing.Id, tenantId);
            if (!admitted && await IsInvitedByReturnUrlAsync(stateData.ReturnUrl, tenantId))
                admitted = admittedByInvite = true;
        }
        else if (!string.IsNullOrEmpty(stateData.TenantSlug))
        {
            _logger.LogError(
                "OIDC login denied: state was minted for tenant '{TenantSlug}' but no tenant "
                    + "resolved on the callback, so membership could not be verified",
                stateData.TenantSlug);
            return OidcCallbackResult.Failed(
                "invalid_state",
                "The login could not be completed against the tenant it was started from.");
        }
        else
        {
            admitted = existing is not null
                || await AuthorisesAccountOnTenantlessHostAsync(stateData.ReturnUrl, createsSite: !provider.IsNocturneRelay);
        }

        if (!admitted)
        {
            var digest = existing is null
                ? ExternalIdentityDigest(provider.IssuerUrl, idTokenClaims.Sub)
                : null;

            // Only an identity no account holds: one an account already holds signs in to that account.
            if (digest is not null
                && await _pendingLinks.OfferAsync(
                    provider,
                    new ProvedIdentity(
                        idTokenClaims.Sub, idTokenClaims.Email, idTokenClaims.EmailVerified == true,
                        idTokenClaims.HostedDomain, idTokenClaims.AccountName),
                    currentTenantId)
                    is { } offer)
            {
                return OidcCallbackResult.AccountMatch(
                    offer.SubjectId, provider.Id, digest, stateData.ReturnUrl, offer.Token, offer.ExpiresAt);
            }

            if (currentTenantId is { } deniedTenant)
                _logger.LogWarning(
                    "OIDC login denied: provider {ProviderId} identity (subject {SubjectId}, "
                        + "identity digest {IdentityDigest}) is not admitted to tenant {TenantId}",
                    provider.Id, existing?.Id, digest, deniedTenant);
            else
                _logger.LogWarning(
                    "OIDC login denied: provider {ProviderId} identity (subject {SubjectId}, "
                        + "identity digest {IdentityDigest}) is not admitted (no tenant resolved)",
                    provider.Id, existing?.Id, digest);
            return OidcCallbackResult.NotAMember(
                existing?.Id, provider.Id, digest, stateData.ReturnUrl);
        }

        var subject = await _subjectService.FindOrCreateFromOidcAsync(
            provider.Id,
            idTokenClaims.Sub,
            provider.IssuerUrl,
            idTokenClaims.Email,
            idTokenClaims.EmailVerified == true,
            idTokenClaims.Name ?? idTokenClaims.PreferredUsername,
            provider.DefaultRoles,
            idTokenClaims.AccountName,
            provider.IsNocturneRelay ? idTokenClaims.Idp : null
        );

        if (await _subjectService.FindOidcIdentityIdAsync(subject.Id, idTokenClaims.Sub, provider.IssuerUrl)
            is not { } identityId)
        {
            _logger.LogWarning("OIDC login denied: the identity of subject {SubjectId} was removed", subject.Id);
            return OidcCallbackResult.Failed("callback_failed", "Authentication failed");
        }

        SignInAdmission admission = currentTenantId is { } admittedTo
            ? admittedByInvite ? new SignInAdmission.Invite(admittedTo) : new SignInAdmission.Member(admittedTo)
            : new SignInAdmission.Account();
        var outcome = await _signIn.CompleteAsync(new SignInAttempt(
            subject.Id,
            SignInMethod.Oidc,
            new SignInFactor.OidcIdentity(identityId),
            admission,
            new SecondFactorProof.Primary(trustedDeviceToken),
            new SessionContext(
                OidcSessionId: idTokenClaims.SessionId,
                DeviceDescription: DeviceLabel.FromUserAgent(userAgent),
                IpAddress: ipAddress,
                UserAgent: userAgent),
            provider.Id,
            new RefusalAudit.ModuleRow(ReasonAsErrorMessage: true, [new("providerId", provider.Id)])));

        SessionTokenPair session;
        bool usedTrustedDevice;
        switch (outcome)
        {
            case SignInOutcome.SecondFactorRequired required:
                return OidcCallbackResult.SecondFactorRequired(
                    subject.Id, required.StepUpToken, stateData.ReturnUrl, provider.Id);
            case SignInOutcome.SignedIn signedIn:
                session = signedIn.Session;
                usedTrustedDevice = signedIn.TrustedDevice;
                await _subjectService.AdoptSignInEmailAsync(
                    subject.Id, idTokenClaims.Email, idTokenClaims.EmailVerified == true);
                break;
            case SignInOutcome.Refused { Reason: SignInRefusal.FactorRemoved }:
                // Not NotAMember, which would offer the membership request.
                var ended = OidcCallbackResult.Failed("callback_failed", "Authentication failed");
                ended.RefusalAudited = true;
                return ended;
            case SignInOutcome.Refused:
                _logger.LogWarning(
                    "OIDC login refused at completion: subject {SubjectId} via provider {ProviderId} "
                        + "is not admitted to tenant {TenantId}",
                    subject.Id, provider.Id, currentTenantId);
                var refused = OidcCallbackResult.NotAMember(
                    subject.Id, provider.Id, externalIdentityDigest: null, stateData.ReturnUrl);
                refused.RefusalAudited = true;
                return refused;
            default:
                throw new UnreachableException($"Unknown sign-in outcome {outcome.GetType().Name}");
        }

        var tokens = new OidcTokenResponse
        {
            AccessToken = session.AccessToken,
            RefreshToken = session.RefreshToken,
            TokenType = "Bearer",
            ExpiresIn = session.ExpiresInSeconds,
            RefreshExpiresIn = (int)_options.Session.RefreshTokenLifetime.TotalSeconds,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(session.ExpiresInSeconds),
            SubjectId = subject.Id,
        };

        var permissions = await _subjectService.GetSubjectPermissionsAsync(subject.Id);
        var roles = await _subjectService.GetSubjectRolesAsync(subject.Id);

        var userInfo = new OidcUserInfo
        {
            SubjectId = subject.Id,
            Name = subject.Name,
            Email = subject.Email,
            EmailVerified = idTokenClaims.EmailVerified,
            Picture = idTokenClaims.Picture,
            Roles = roles,
            Permissions = permissions,
            ProviderName = provider.Name,
            LastLoginAt = DateTimeOffset.UtcNow,
        };

        _logger.LogInformation(
            "OIDC authentication successful for subject {SubjectId} via provider {ProviderId}",
            subject.Id,
            provider.Id
        );

        return OidcCallbackResult.Succeeded(
            tokens, userInfo, stateData.ReturnUrl, provider.Id, usedTrustedDevice);
    }

    /// <summary>
    /// Whether the login was started from a join link whose invite is still valid for
    /// <paramref name="tenantId"/>, and so should be allowed to complete for a non-member.
    /// </summary>
    /// <param name="returnUrl">The return URL carried in the (data-protected) state.</param>
    /// <param name="tenantId">The tenant the callback resolved to.</param>
    /// <remarks>
    /// A first-time OIDC identity is a member of nothing, so the membership guard alone sends the
    /// invitee back to a login page that cannot help them. This only issues the session; the join
    /// itself stays behind the Accept button on the join page, which the invite-token exemption
    /// makes reachable for a signed-in non-member.
    /// <para>
    /// Joining here instead would be a forced join: the login endpoint is anonymous and takes the
    /// return URL from the query string, so anyone could navigate a victim to a join link of their
    /// choosing and have the silent IdP round-trip write the membership without a gesture.
    /// </para>
    /// </remarks>
    private async Task<bool> IsInvitedByReturnUrlAsync(string? returnUrl, Guid tenantId)
    {
        var token = TokenFromReturnUrl(
            returnUrl, IMemberInviteService.JoinPath, IMemberInviteService.TokenQueryParameter);
        if (token == null)
            return false;

        var invite = await _memberInviteService.GetInviteByTokenAsync(token, tenantId);
        return invite is { IsValid: true };
    }

    /// <summary>
    /// Whether a login on a host that resolves no tenant returns to a link that authorises an
    /// account for a first-time identity: a tenant-creation link that can still be redeemed, or a
    /// join link of the sole tenant that host serves.
    /// </summary>
    /// <param name="returnUrl">The return URL carried in the (data-protected) state.</param>
    /// <param name="createsSite">
    /// Whether a tenant-creation link admits the identity. Not for Nocturne Relay: whoever creates a
    /// site owns it, and an owner signs in with a passkey first (protocol 1.5 section 7).
    /// </param>
    /// <remarks>
    /// Neither link is used here. The tenant is created, or the membership written, by the page the
    /// login returns to, for the reason <see cref="IsInvitedByReturnUrlAsync"/> gives.
    /// </remarks>
    private async Task<bool> AuthorisesAccountOnTenantlessHostAsync(string? returnUrl, bool createsSite)
    {
        var creationToken = TokenFromReturnUrl(
            returnUrl, ITenantCreationInviteService.StartPath, ITenantCreationInviteService.TokenQueryParameter);
        if (creationToken != null)
            return createsSite
                && (await _tenantCreationInvites.GetInfoAsync(creationToken, CancellationToken.None)).Refusal is null;

        if (TokenFromReturnUrl(returnUrl, IMemberInviteService.JoinPath, IMemberInviteService.TokenQueryParameter) == null)
            return false;

        return await _tenants.FindSoleTenantAsync(CancellationToken.None) is { } sole
            && await IsInvitedByReturnUrlAsync(returnUrl, sole.Id);
    }

    /// <summary>
    /// Reads the token out of a link to <paramref name="path"/> (<c>/join?token=...</c>,
    /// <c>/start?token=...</c>). Returns null for any other return URL.
    /// </summary>
    /// <param name="returnUrl">The return URL carried in the state.</param>
    /// <param name="path">The page the link opens.</param>
    /// <param name="parameter">The query parameter carrying the token.</param>
    /// <returns>The token, or null.</returns>
    internal static string? TokenFromReturnUrl(string? returnUrl, string path, string parameter)
    {
        if (string.IsNullOrEmpty(returnUrl))
            return null;

        var queryStart = returnUrl.IndexOf('?');
        if (queryStart < 0)
            return null;

        if (!returnUrl.AsSpan(0, queryStart).Equals(path, StringComparison.OrdinalIgnoreCase))
            return null;

        var token = Microsoft.AspNetCore.WebUtilities.QueryHelpers
            .ParseQuery(returnUrl[queryStart..])
            .TryGetValue(parameter, out var values)
                ? values.ToString()
                : null;

        return string.IsNullOrEmpty(token) ? null : token;
    }

    /// <inheritdoc />
    public async Task<OidcTokenResponse?> RefreshSessionAsync(
        string refreshToken,
        string? ipAddress = null,
        string? userAgent = null
    )
    {
        // Rotation path: delegate entirely to SessionService
        if (_options.Session.RotateRefreshTokens)
        {
            var session = await _sessionService.RotateSessionAsync(
                refreshToken,
                new SessionContext(IpAddress: ipAddress, UserAgent: userAgent));

            if (session is null)
                return null;

            return new OidcTokenResponse
            {
                AccessToken = session.AccessToken,
                RefreshToken = session.RefreshToken,
                TokenType = "Bearer",
                ExpiresIn = session.ExpiresInSeconds,
                RefreshExpiresIn = (int)_options.Session.RefreshTokenLifetime.TotalSeconds,
                ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(session.ExpiresInSeconds),
                SubjectId = session.SubjectId,
            };
        }

        // Non-rotation path: validate and re-mint access token without creating a new refresh token
        if (await _refreshTokenService.ValidateRefreshTokenAsync(refreshToken) is not { } owner)
            return null;

        await _refreshTokenService.UpdateLastUsedAsync(refreshToken);

        var subjectId = owner.SubjectId;
        if (await _sessionService.ReadRefreshClaimsAsync(refreshToken, subjectId) is not { } claims)
            return null;

        var accessTokenLifetime = _options.Session.AccessTokenLifetime;
        var accessToken = _jwtService.GenerateAccessToken(
            claims.Subject,
            claims.Permissions,
            claims.Roles,
            owner.SessionId,
            accessTokenLifetime,
            owner.HandedOff
        );

        return new OidcTokenResponse
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            TokenType = "Bearer",
            ExpiresIn = (int)accessTokenLifetime.TotalSeconds,
            RefreshExpiresIn = (int)_options.Session.RefreshTokenLifetime.TotalSeconds,
            ExpiresAt = DateTimeOffset.UtcNow.Add(accessTokenLifetime),
            SubjectId = subjectId,
        };
    }

    /// <inheritdoc />
    public async Task<OidcLogoutResult> LogoutAsync(
        string? refreshToken, RefreshTokenSession? signedIn, Guid? providerId = null)
    {
        var presented = string.IsNullOrEmpty(refreshToken) ? null : await _refreshTokenService.FindOwnerAsync(refreshToken);
        var ended = 0;
        foreach (var session in new[] { presented, signedIn }.OfType<RefreshTokenSession>()
                     .DistinctBy(session => (session.SubjectId, session.SessionId)))
            ended += await _refreshTokenService.RevokeSessionForSubjectAsync(session.SubjectId, session.SessionId, "User logout");

        // Get provider logout URL if requested
        string? providerLogoutUrl = null;
        if (providerId.HasValue)
        {
            var provider = await _providerService.GetProviderByIdAsync(providerId.Value);
            if (provider != null)
            {
                var discoveryDoc = await _providerService.GetDiscoveryDocumentAsync(
                    providerId.Value
                );
                if (!string.IsNullOrEmpty(discoveryDoc?.EndSessionEndpoint))
                {
                    // Build RP-initiated logout URL
                    var logoutUrl = new UriBuilder(discoveryDoc.EndSessionEndpoint);
                    var query = System.Web.HttpUtility.ParseQueryString(string.Empty);
                    query["client_id"] = provider.ClientId;
                    query["post_logout_redirect_uri"] = _baseDomain.PublicOrigin ?? "";
                    logoutUrl.Query = query.ToString();
                    providerLogoutUrl = logoutUrl.ToString();
                }
            }
        }

        return OidcLogoutResult.Succeeded(providerLogoutUrl, endedSession: ended > 0);
    }

    /// <inheritdoc />
    public async Task<OidcUserInfo?> GetUserInfoAsync(Guid subjectId)
    {
        var subject = await _subjectService.GetSubjectByIdAsync(subjectId);
        if (subject == null)
        {
            return null;
        }

        var permissions = await _subjectService.GetSubjectPermissionsAsync(subjectId);
        var roles = await _subjectService.GetSubjectRolesAsync(subjectId);

        // Get provider name from the most recently used linked OIDC identity.
        // We don't currently persist the "current session provider" on the refresh-token row,
        // so "most recently used" is the best available proxy for "the provider the user just
        // signed in with". Falls back to most recently linked if LastUsedAt is null.
        var mostRecent = await _subjectService.GetMostRecentlyUsedIdentityAsync(subjectId);
        string? providerName = mostRecent?.ProviderName;

        return new OidcUserInfo
        {
            SubjectId = subject.Id,
            Name = subject.Name,
            Email = subject.Email,
            Roles = roles,
            Permissions = permissions,
            ProviderName = providerName,
            LastLoginAt = subject.LastLoginAt,
            PreferredLanguage = subject.PreferredLanguage,
            Preferences = UserDisplayPreferences.Deserialize(subject.Preferences),
            AvatarUrl = subject.AvatarUrl,
        };
    }

    /// <inheritdoc />
    public async Task<Guid?> ValidateSessionAsync(string refreshToken)
    {
        return (await _refreshTokenService.ValidateRefreshTokenAsync(refreshToken))?.SubjectId;
    }

    /// <inheritdoc />
    public Task<OidcAuthorizationRequest> GenerateLinkAuthorizationUrlAsync(
        Guid providerId, Guid subjectId, string? returnUrl = null, string? tenantSlug = null, string? upstream = null) =>
        GenerateLinkAuthorizationUrlAsync(providerId, subjectId, returnUrl, tenantSlug, LinkIntent, upstream);

    /// <inheritdoc />
    public Task<OidcAuthorizationRequest> GenerateRecoveryLinkAuthorizationUrlAsync(
        Guid providerId, Guid subjectId, string? returnUrl = null, string? tenantSlug = null) =>
        GenerateLinkAuthorizationUrlAsync(providerId, subjectId, returnUrl, tenantSlug, RecoveryIntent, upstream: null);

    private async Task<OidcAuthorizationRequest> GenerateLinkAuthorizationUrlAsync(
        Guid providerId, Guid subjectId, string? returnUrl, string? tenantSlug, string intent, string? upstream)
    {
        var provider =
            await _providerService.GetProviderByIdAsync(providerId)
            ?? throw new InvalidOperationException($"OIDC provider {providerId} not found");

        if (!provider.IsEnabled)
        {
            throw new InvalidOperationException($"OIDC provider {provider.Name} is not enabled");
        }

        if (provider.IsNocturneRelay && (await _subjectService.GetRelayPasskeyStandingAsync(subjectId)).LinkNeedsPasskey)
        {
            throw new InvalidOperationException("An owner adds a passkey before linking Nocturne Relay sign-in");
        }

        var stateData = new OidcStateData
        {
            ProviderId = provider.Id,
            ReturnUrl = returnUrl ?? "/",
            Nonce = GenerateRandomString(32),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.Add(_options.State.Lifetime),
            Intent = intent,
            SubjectId = subjectId,
            TenantSlug = tenantSlug,
        };

        return await BuildAuthorizationUrlAsync(provider, stateData, returnUrl, callbackPath: LinkCallbackPath, upstream: upstream);
    }

    /// <inheritdoc />
    public async Task<OidcLinkResult> HandleLinkCallbackAsync(
        string code, string state, string expectedState,
        Guid authenticatedSubjectId,
        string? ipAddress = null, string? userAgent = null, string? providerUser = null,
        string? callbackIssuer = null)
    {
        var parsed = await ValidateCallbackAndParseIdTokenAsync(
            code, state, expectedState, LinkCallbackPath, callbackIssuer, providerUser);
        if (!parsed.Success)
        {
            return OidcLinkResult.Failed(parsed.Error ?? "callback_failed", parsed.ErrorDescription);
        }

        return await KeepGrantOnLinkAsync(parsed, await AttachVerifiedIdentityAsync(
            parsed.StateData!, parsed.Provider!, parsed.Claims!, authenticatedSubjectId, LinkIntent));
    }

    /// <inheritdoc />
    public async Task<OidcLinkResult> HandleRecoveryLinkCallbackAsync(
        string code, string state, string expectedState, Guid recoverySubjectId, string? providerUser = null,
        string? callbackIssuer = null)
    {
        var parsed = await ValidateCallbackAndParseIdTokenAsync(
            code, state, expectedState, LinkCallbackPath, callbackIssuer, providerUser);
        if (!parsed.Success)
        {
            return OidcLinkResult.Failed(parsed.Error ?? "callback_failed", parsed.ErrorDescription);
        }

        return await KeepGrantOnLinkAsync(parsed, await AttachVerifiedIdentityAsync(
            parsed.StateData!, parsed.Provider!, parsed.Claims!, recoverySubjectId, RecoveryIntent));
    }

    private async Task<OidcLinkResult> KeepGrantOnLinkAsync(CallbackParseResult parsed, OidcLinkResult result)
    {
        if (result.Success)
            await _providerGrants.KeepAsync(parsed.Provider!, parsed.Claims!.Sub, parsed.ProviderRefreshToken);

        return result;
    }

    /// <inheritdoc />
    public async Task<OidcAuthorizationRequest> GenerateSetupAuthorizationUrlAsync(
        Guid providerId, Guid subjectId, string? tenantSlug = null)
    {
        var provider =
            await _providerService.GetProviderByIdAsync(providerId)
            ?? throw new InvalidOperationException($"OIDC provider {providerId} not found");

        if (!provider.IsEnabled)
            throw new InvalidOperationException($"OIDC provider {provider.Name} is not enabled");

        // The first owner sets up a passkey; relay sign-in comes after it (protocol 1.5 section 7).
        if (provider.IsNocturneRelay)
            throw new InvalidOperationException("Nocturne Relay sign-in cannot set up the first owner");

        var stateData = new OidcStateData
        {
            ProviderId = provider.Id,
            ReturnUrl = "/setup",
            Nonce = GenerateRandomString(32),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.Add(_options.State.Lifetime),
            Intent = "setup",
            SubjectId = subjectId,
            TenantSlug = tenantSlug,
        };

        return await BuildAuthorizationUrlAsync(provider, stateData, "/setup", callbackPath: SetupCallbackPath);
    }

    /// <inheritdoc />
    public async Task<OidcSetupCallbackResult> HandleSetupCallbackAsync(
        string code, string state, string expectedState, Guid tenantId, string? providerUser = null)
    {
        var parsed = await ValidateCallbackAndParseIdTokenAsync(
            code, state, expectedState, SetupCallbackPath, callbackIssuer: null, providerUser);
        if (!parsed.Success)
            return OidcSetupCallbackResult.Failed(parsed.Error ?? "callback_failed", parsed.ErrorDescription);

        var result = await CompleteSetupAsync(parsed.StateData!, parsed.Provider!, parsed.Claims!, tenantId);
        if (result.Success)
            await _providerGrants.KeepAsync(parsed.Provider!, parsed.Claims!.Sub, parsed.ProviderRefreshToken);

        return result;
    }

    /// <summary>
    /// Links the identity for the setup owner step after the callback has been validated and the
    /// ID token parsed. Extracted from <see cref="HandleSetupCallbackAsync"/> so it can be tested
    /// without the code exchange.
    /// </summary>
    internal async Task<OidcSetupCallbackResult> CompleteSetupAsync(
        OidcStateData stateData,
        OidcProvider provider,
        OidcIdTokenClaims claims,
        Guid tenantId)
    {
        if (stateData.Intent != "setup")
            return OidcSetupCallbackResult.Failed("invalid_intent", "State was not issued for a setup flow");

        if (provider.IsNocturneRelay)
            return OidcSetupCallbackResult.Failed("invalid_provider", "Nocturne Relay sign-in cannot set up the first owner");

        if (!stateData.SubjectId.HasValue)
            return OidcSetupCallbackResult.Failed("invalid_state", "No subject ID in setup state");

        var subjectId = stateData.SubjectId.Value;

        var outcome = await _subjectService.AttachSetupOwnerOidcIdentityAsync(
            tenantId,
            subjectId,
            provider.Id,
            claims.Sub,
            provider.IssuerUrl,
            claims.Email,
            claims.EmailVerified == true,
            claims.AccountName);

        if (outcome is null)
            return OidcSetupCallbackResult.Failed(
                SetupSignInFailure.SetupAlreadyComplete.ToWireString(), "Another completion has claimed the setup");

        if (outcome == OidcLinkOutcome.AlreadyLinkedToOther)
        {
            // The caller has just proved the identity, so a subject that holds it and nothing that
            // could make someone else the owner is theirs.
            if (stateData.TenantSlug is not { } tenantSlug
                || await _subjectService.AdoptForSetupAsync(subjectId, claims.Sub, provider.IssuerUrl, tenantSlug)
                    is not { } adoptedId)
                return OidcSetupCallbackResult.Failed(
                    "identity_already_linked",
                    "This provider account is already linked to another Nocturne user");

            subjectId = adoptedId;
        }

        var subject = await _subjectService.GetSubjectByIdAsync(subjectId);
        if (subject == null)
            return OidcSetupCallbackResult.Failed("subject_not_found", "Pre-created setup subject not found");

        if (await _subjectService.FindOidcIdentityIdAsync(subjectId, claims.Sub, provider.IssuerUrl) is not { } identityId)
            return OidcSetupCallbackResult.Failed("callback_failed", "The linked identity was removed");

        _logger.LogInformation(
            "Setup OIDC: linked identity for subject {SubjectId} via provider {Provider}",
            subjectId, provider.Name);

        return OidcSetupCallbackResult.Succeeded(subjectId, provider.Id, identityId, claims.SessionId, stateData.ReturnUrl);
    }

    /// <summary>
    /// Attaches a verified OIDC identity to the subject the caller proved it is, by a signed-in
    /// session for <see cref="LinkIntent"/> or a recovery session for <see cref="RecoveryIntent"/>.
    /// The state must have been issued for that same proof, so neither flow's state completes the
    /// other, and for that same subject.
    /// Extracted from <see cref="HandleLinkCallbackAsync"/> to enable unit testing
    /// without mocking token exchange and JWKS verification.
    /// </summary>
    /// <param name="stateData">Decoded state data from the link callback.</param>
    /// <param name="provider">The OIDC provider from which the identity originated.</param>
    /// <param name="claims">Parsed claims from the provider's ID token.</param>
    /// <param name="authenticatedSubjectId">The subject the caller proved it is, to link the identity to.</param>
    /// <param name="intent">The intent the caller's proof completes.</param>
    /// <returns>An <see cref="OidcLinkResult"/> describing the outcome of the link operation.</returns>
    internal async Task<OidcLinkResult> AttachVerifiedIdentityAsync(
        OidcStateData stateData,
        OidcProvider provider,
        OidcIdTokenClaims claims,
        Guid authenticatedSubjectId,
        string intent = LinkIntent)
    {
        if (stateData.Intent != intent)
        {
            return OidcLinkResult.Failed("invalid_intent", "State was not issued for this link flow");
        }
        if (stateData.SubjectId != authenticatedSubjectId)
        {
            return OidcLinkResult.Failed("invalid_state", "State subject mismatch");
        }

        // An owner keeps a passkey beside relay sign-in, so the relay going away never locks a site's
        // owner out (protocol 1.5 section 7).
        if (provider.IsNocturneRelay
            && (await _subjectService.GetRelayPasskeyStandingAsync(authenticatedSubjectId)).LinkNeedsPasskey)
        {
            return OidcLinkResult.Failed(RelayPasskeyRequired, "An owner adds a passkey before linking Nocturne Relay sign-in");
        }

        var audit = intent == RecoveryIntent ? new OidcLinkAudit(Method: OidcIdentityAuditMethod.Recovery) : null;
        var (outcome, identityId) = await _subjectService.AttachOidcIdentityAsync(
            authenticatedSubjectId,
            provider.Id,
            claims.Sub,
            provider.IssuerUrl,
            claims.Email,
            claims.EmailVerified == true,
            claims.AccountName,
            provider.IsNocturneRelay ? claims.Idp : null,
            audit);

        return outcome switch
        {
            OidcLinkOutcome.Created or OidcLinkOutcome.AlreadyLinkedToSelf
                => OidcLinkResult.Succeeded(
                    identityId!.Value, stateData.ReturnUrl, provider.Id, added: outcome == OidcLinkOutcome.Created),
            OidcLinkOutcome.AlreadyLinkedToOther
                => await _subjectService.TakeUnclaimedOidcIdentityAsync(
                        authenticatedSubjectId, claims.Sub, provider.IssuerUrl, claims.Email,
                        claims.EmailVerified == true, audit) is { } takenId
                    ? OidcLinkResult.Succeeded(takenId, stateData.ReturnUrl, provider.Id, added: true)
                    : OidcLinkResult.Failed(
                        "identity_already_linked",
                        "This provider account is already linked to another Nocturne user"),
            _ => OidcLinkResult.Failed("unknown_error", "Unexpected link outcome"),
        };
    }

    #region Private Helper Methods

    /// <summary>The state intent of a link a signed-in member starts.</summary>
    internal const string LinkIntent = "link";

    /// <summary>
    /// The state intent of a link started under a recovery session. It shares the link callback,
    /// which every provider already has registered, and completes only with a recovery session.
    /// </summary>
    internal const string RecoveryIntent = "recovery";

    private const string LoginCallbackPath = "/api/auth/oidc/callback";
    private const string LinkCallbackPath = "/api/auth/oidc/link/callback";
    private const string SetupCallbackPath = "/api/v4/setup/oidc/callback";

    /// <summary>
    /// The one redirect URI an Apple provider registers, for every flow. Apple posts the code
    /// here as a cross-site form, which <see cref="GetFormPostRelayUrlAsync"/> turns into a GET of
    /// the flow's own callback.
    /// </summary>
    internal const string AppleCallbackPath = "/api/auth/oidc/apple/callback";

    /// <summary>
    /// The redirect URI <paramref name="provider"/> is sent to and must present again at the token
    /// endpoint: the flow's callback, or <see cref="AppleCallbackPath"/> for Apple.
    /// </summary>
    private string RedirectUriFor(OidcProvider provider, string callbackPath) =>
        GetRedirectUri(provider.ProviderType == OidcProviderType.Apple ? AppleCallbackPath : callbackPath);

    /// <summary>
    /// Builds the absolute redirect URI by combining the deployment's public origin
    /// (derived from <c>BASE_DOMAIN</c>) with the specified callback path.
    /// </summary>
    /// <param name="callbackPath">The server-relative callback path (default: <see cref="LoginCallbackPath"/>).</param>
    /// <returns>The fully qualified redirect URI.</returns>
    private string GetRedirectUri(string callbackPath = LoginCallbackPath)
    {
        var origin =
            _baseDomain.PublicOrigin
            ?? throw new InvalidOperationException(
                $"Cannot build an OIDC redirect URI: {BaseDomainOptions.ConfigKey} is not configured"
            );
        return $"{origin}{callbackPath}";
    }

    /// <summary>
    /// Constructs the provider's authorization URL with all required OIDC query parameters.
    /// </summary>
    /// <param name="authorizationEndpoint">The provider's authorization endpoint URL.</param>
    /// <param name="clientId">The registered OAuth client identifier.</param>
    /// <param name="redirectUri">The registered redirect URI for the callback.</param>
    /// <param name="scopes">The requested OAuth scopes.</param>
    /// <param name="state">URL-safe state token for CSRF protection.</param>
    /// <param name="nonce">Replay-prevention nonce embedded in the ID token.</param>
    /// <param name="codeChallenge">The S256 PKCE challenge, or null for a provider that does not list it.</param>
    /// <param name="responseMode">The <c>response_mode</c>, or null for the provider's default (query).</param>
    /// <param name="idp">For Nocturne Relay, the upstream provider to go straight to, or null for its chooser.</param>
    /// <returns>The fully assembled authorization URL string.</returns>
    private static string BuildAuthorizationUrl(
        string authorizationEndpoint,
        string clientId,
        string redirectUri,
        IEnumerable<string> scopes,
        string state,
        string? nonce,
        string? codeChallenge,
        string? responseMode = null,
        string? idp = null
    )
    {
        var url = new UriBuilder(authorizationEndpoint);
        var query = System.Web.HttpUtility.ParseQueryString(string.Empty);

        query["response_type"] = "code";
        query["client_id"] = clientId;
        query["redirect_uri"] = redirectUri;
        query["scope"] = string.Join(" ", scopes);
        query["state"] = state;

        if (!string.IsNullOrEmpty(responseMode))
        {
            query["response_mode"] = responseMode;
        }

        if (!string.IsNullOrEmpty(nonce))
        {
            query["nonce"] = nonce;
        }

        if (codeChallenge is not null)
        {
            query["code_challenge"] = codeChallenge;
            query["code_challenge_method"] = "S256";
        }

        if (idp is not null)
        {
            query["idp"] = idp;
        }

        url.Query = query.ToString();
        return url.ToString();
    }

    /// <summary>
    /// Exchanges an authorisation code for provider tokens at the token endpoint. A confidential
    /// client authenticates with HTTP Basic, except Apple, which accepts only a signed client secret
    /// in the form body (<see cref="AppleClientSecret"/>).
    /// </summary>
    /// <param name="tokenEndpoint">The provider's token endpoint URL.</param>
    /// <param name="code">The authorisation code from the callback.</param>
    /// <param name="provider">The provider whose client credentials are presented.</param>
    /// <param name="redirectUri">The redirect URI that was used in the authorisation request.</param>
    /// <param name="codeVerifier">The PKCE verifier of the challenge the authorisation request sent, or null when it sent none.</param>
    /// <param name="relayClient">
    /// For Nocturne Relay: the <c>private_key_jwt</c> client assertion, in place of a client secret.
    /// </param>
    /// <returns>The <see cref="OidcProviderTokenResponse"/> containing ID and access tokens.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the provider returns a non-success status code.</exception>
    private async Task<OidcProviderTokenResponse> ExchangeCodeForTokensAsync(
        string tokenEndpoint,
        string code,
        OidcProvider provider,
        string redirectUri,
        string? codeVerifier,
        RelayClientAuthentication? relayClient
    )
    {
        var httpClient = _httpClientFactory.CreateClient("OidcProvider");
        var clientId = provider.ClientId;
        var clientSecret = provider.ClientSecret;

        // GitHub's token endpoint returns form-encoded by default; request JSON so the same
        // deserializer handles every provider. Standards-compliant OIDC providers already return JSON.
        httpClient.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
        };

        if (codeVerifier is not null)
            form["code_verifier"] = codeVerifier;

        if (relayClient is { } relay)
        {
            form["client_assertion_type"] = ClientAssertionType;
            form["client_assertion"] = relay.ClientAssertion;
        }
        else if (provider.ProviderType == OidcProviderType.Apple)
        {
            form["client_secret"] = AppleClientSecret.Create(provider, DateTimeOffset.UtcNow);
        }
        else if (!string.IsNullOrEmpty(clientSecret))
        {
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}")
            );
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic",
                credentials
            );
        }

        using var content = new FormUrlEncodedContent(form);
        var response = await httpClient.PostAsync(tokenEndpoint, content);
        var responseBody = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError(
                "Token exchange failed: {StatusCode} - {Response}",
                response.StatusCode,
                responseBody
            );
            throw new InvalidOperationException($"Token exchange failed: {response.StatusCode}");
        }

        var tokens = JsonSerializer.Deserialize<OidcProviderTokenResponse>(
            responseBody,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
        );

        return tokens ?? throw new InvalidOperationException("Empty token response");
    }

    /// <summary>How far past its <c>exp</c> an ID token is still accepted, for clock drift.</summary>
    private static readonly TimeSpan IdTokenClockSkew = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Decodes the ID token from a token-endpoint response and checks that <paramref name="provider"/>
    /// issued it, for this client, and that it has not expired.
    /// </summary>
    /// <remarks>
    /// The signature is not checked. The token came over TLS straight from the provider's token
    /// endpoint, which OpenID Connect Core 3.1.3.7 accepts in place of a signature check; the claims
    /// still have to name this provider and this client.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The token is malformed or fails a check.</exception>
    internal static OidcIdTokenClaims ParseIdToken(
        string idToken, OidcProvider provider, string? discoveryIssuer, DateTimeOffset now)
    {
        var parts = idToken.Split('.');
        if (parts.Length != 3)
        {
            throw new InvalidOperationException("Invalid ID token format");
        }

        var json = Encoding.UTF8.GetString(Base64Url.Decode(parts[1]));

        var claims = JsonSerializer.Deserialize<OidcIdTokenClaims>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
        ) ?? throw new InvalidOperationException("Invalid ID token claims");

        if (!OidcIssuer.Matches(claims.Iss, claims.Tid, provider.IssuerUrl, discoveryIssuer))
        {
            throw new InvalidOperationException("ID token was not issued by the provider");
        }

        if (!NamesAudience(claims.Aud, provider.ClientId))
        {
            throw new InvalidOperationException("ID token was not issued for this client");
        }

        if (claims.Exp is not { } exp || DateTimeOffset.FromUnixTimeSeconds(exp) + IdTokenClockSkew <= now)
        {
            throw new InvalidOperationException("ID token has expired");
        }

        return claims;
    }

    /// <summary>
    /// Whether an <c>aud</c> claim, a string or an array of strings, names <paramref name="clientId"/>.
    /// </summary>
    private static bool NamesAudience(JsonElement? aud, string clientId) => aud switch
    {
        { ValueKind: JsonValueKind.String } single => single.GetString() == clientId,
        { ValueKind: JsonValueKind.Array } many => many.EnumerateArray()
            .Any(a => a.ValueKind == JsonValueKind.String && a.GetString() == clientId),
        _ => false,
    };

    private const string SubClaim = "sub";
    private const string EmailClaim = "email";
    private const string NameClaim = "name";
    private const string PreferredUsernameClaim = "preferred_username";
    private const string PictureClaim = "picture";

    /// <summary>
    /// Resolves identity claims for an OAuth2 provider from its configured userinfo endpoint, standing
    /// in for the ID token that plain OAuth2 does not issue. The userinfo response fields are mapped to
    /// standard claims via <see cref="OAuth2ProviderSettings.ClaimMappings"/>. When the response carries
    /// no email and an emails endpoint is configured, the primary verified address is fetched from it.
    /// </summary>
    /// <param name="provider">The OAuth2 provider whose settings drive endpoint and claim resolution.</param>
    /// <param name="discoveryDoc">The synthesized discovery document (carries the userinfo endpoint).</param>
    /// <param name="accessToken">The OAuth2 access token returned by the token endpoint.</param>
    /// <returns>Claims mapped into the same <see cref="OidcIdTokenClaims"/> shape used by the OIDC path.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the userinfo call fails or yields no subject.</exception>
    internal async Task<OidcIdTokenClaims> FetchOAuth2UserClaimsAsync(
        OidcProvider provider, OidcDiscoveryDocument? discoveryDoc, string accessToken)
    {
        var settings = provider.OAuth2
            ?? throw new InvalidOperationException($"OAuth2 provider {provider.Name} has no settings configured");

        var userInfoEndpoint = discoveryDoc?.UserInfoEndpoint ?? settings.UserInfoEndpoint;
        if (string.IsNullOrEmpty(userInfoEndpoint))
            throw new InvalidOperationException($"OAuth2 provider {provider.Name} has no userinfo endpoint");

        var map = settings.ClaimMappings ?? new();

        using var user = await GetJsonAsync(userInfoEndpoint, accessToken);
        var root = user.RootElement;

        var sub = GetMappedClaim(root, map, SubClaim);
        if (string.IsNullOrWhiteSpace(sub))
            throw new InvalidOperationException("Userinfo response did not include a subject identifier");

        // An email taken straight from the userinfo response carries no verification signal; only the
        // dedicated email endpoint reports verification, so EmailVerified is asserted only for that source.
        var email = GetMappedClaim(root, map, EmailClaim);
        bool? emailVerified = null;
        if (string.IsNullOrEmpty(email) && !string.IsNullOrEmpty(settings.UserInfoEmailEndpoint))
        {
            email = await FetchPrimaryVerifiedEmailAsync(settings.UserInfoEmailEndpoint, accessToken);
            emailVerified = email is not null ? true : null;
        }

        return new OidcIdTokenClaims
        {
            Sub = sub,
            Email = email,
            EmailVerified = emailVerified,
            Name = GetMappedClaim(root, map, NameClaim),
            PreferredUsername = GetMappedClaim(root, map, PreferredUsernameClaim),
            Picture = GetMappedClaim(root, map, PictureClaim),
        };
    }

    /// <summary>
    /// Fetches the primary, verified email from a provider's email-list endpoint. Used when the userinfo
    /// response carries no email (some providers expose email separately). The endpoint is expected to
    /// return a JSON array of objects with <c>email</c>, <c>primary</c>, and <c>verified</c> fields.
    /// Returns null when no verified email is available.
    /// </summary>
    private async Task<string?> FetchPrimaryVerifiedEmailAsync(string emailEndpoint, string accessToken)
    {
        using var emails = await GetJsonAsync(emailEndpoint, accessToken);
        if (emails.RootElement.ValueKind != JsonValueKind.Array)
            return null;

        string? firstVerified = null;
        foreach (var entry in emails.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !GetJsonBool(entry, "verified"))
                continue;

            var address = GetStringProperty(entry, "email");
            if (address is null)
                continue;

            firstVerified ??= address;
            if (GetJsonBool(entry, "primary"))
                return address;
        }

        return firstVerified;
    }

    /// <summary>
    /// Reads a flag from a JSON object, tolerating providers that express booleans as a JSON bool,
    /// the string <c>"true"</c>, or the number <c>1</c>. Missing or any other value is treated as false.
    /// </summary>
    private static bool GetJsonBool(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
            return false;

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => string.Equals(prop.GetString(), "true", StringComparison.OrdinalIgnoreCase),
            JsonValueKind.Number => prop.TryGetInt64(out var n) && n != 0,
            _ => false,
        };
    }

    /// <summary>
    /// Issues an authenticated bearer-token GET and returns the parsed JSON. A <c>User-Agent</c> is
    /// always sent because some providers (e.g. GitHub) reject API requests without one.
    /// </summary>
    private async Task<JsonDocument> GetJsonAsync(string url, string accessToken)
    {
        var httpClient = _httpClientFactory.CreateClient("OidcProvider");

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Nocturne", "1.0"));

        var response = await httpClient.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("OAuth2 userinfo call to {Url} failed: {StatusCode}", url, response.StatusCode);
            throw new InvalidOperationException($"OAuth2 userinfo request failed: {response.StatusCode}");
        }

        return JsonDocument.Parse(body);
    }

    /// <summary>
    /// Reads a standard claim from a userinfo response using the provider's field mapping, falling back
    /// to the standard claim name itself. String values pass through; numeric values are stringified so
    /// numeric subject identifiers map cleanly to the string <c>sub</c> claim.
    /// </summary>
    private static string? GetMappedClaim(JsonElement root, Dictionary<string, string> map, string standardClaim)
    {
        var field = map.TryGetValue(standardClaim, out var mapped) && !string.IsNullOrEmpty(mapped)
            ? mapped
            : standardClaim;

        if (!root.TryGetProperty(field, out var prop))
            return null;

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.ToString(),
            _ => null,
        };
    }

    private static string? GetStringProperty(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    /// <summary>
    /// Generates a cryptographically secure URL-safe Base64 random string of the specified byte length.
    /// </summary>
    /// <param name="length">Number of random bytes to generate.</param>
    /// <returns>A URL-safe Base64 string (without padding).</returns>
    private static string GenerateRandomString(int length)
    {
        var bytes = RandomNumberGenerator.GetBytes(length);
        return Base64Url.Encode(bytes);
    }

    /// <summary>
    /// Whether the provider's discovery document lists the S256 PKCE challenge. One that does not list
    /// it gets no challenge (RFC 8414: absent means unsupported), and neither does a plain OAuth2
    /// provider, which publishes no document.
    /// </summary>
    private static bool SupportsPkce(OidcDiscoveryDocument discovery) =>
        discovery.CodeChallengeMethodsSupported.Contains("S256", StringComparer.Ordinal);

    private const string ClientAssertionType = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";

    /// <summary>The refusal of a relay link for an owner who has no passkey.</summary>
    internal static readonly string RelayPasskeyRequired = EnumWireNames<AuthErrorCode>.Of(AuthErrorCode.RelayPasskeyRequired);

    /// <summary>How this instance authenticates at Nocturne Relay's token endpoint.</summary>
    private sealed record RelayClientAuthentication(string ClientAssertion);

    /// <summary>
    /// Serialises an <see cref="OidcStateData"/> object to an authenticated, URL-safe state string.
    /// </summary>
    /// <param name="data">The state data to encode.</param>
    /// <returns>A data-protected state string.</returns>
    /// <remarks>
    /// The payload is protected rather than plain-encoded because the callback trusts what it
    /// carries. <c>Intent</c> selects which flow runs and <c>SubjectId</c> names the account an
    /// identity is bound to, so an unauthenticated blob lets a caller mint state for any subject.
    /// The state cookie is a CSRF defence, not an integrity one — a caller acting as its own HTTP
    /// client supplies both halves of the double-submit.
    /// </remarks>
    private string EncodeState(OidcStateData data) =>
        _stateProtector.Protect(JsonSerializer.Serialize(data));

    /// <summary>
    /// Deserialises an <see cref="OidcStateData"/> object from a protected state string.
    /// </summary>
    /// <param name="encoded">State string produced by <see cref="EncodeState"/>.</param>
    /// <returns>The decoded <see cref="OidcStateData"/>.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the state cannot be deserialised.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">
    /// Thrown when the state was not produced by this instance's key ring, including any attempt
    /// to forge or tamper with it.
    /// </exception>
    private OidcStateData DecodeState(string encoded)
    {
        var json = _stateProtector.Unprotect(encoded);

        return JsonSerializer.Deserialize<OidcStateData>(json)
            ?? throw new InvalidOperationException("Invalid state data");
    }

    /// <inheritdoc />
    public bool IsRecoveryState(string state)
    {
        if (string.IsNullOrEmpty(state))
            return false;

        try
        {
            return DecodeState(state).Intent == RecoveryIntent;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Could not read an intent from the OIDC state");
            return false;
        }
    }

    /// <inheritdoc />
    public string? TryReadTenantSlug(string state)
    {
        if (string.IsNullOrEmpty(state))
            return null;

        try
        {
            return DecodeState(state).TenantSlug;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read a tenant slug from the OIDC state");
            return null;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The GET carries what the POST did, so the flow's callback runs unchanged: the state cookie,
    /// SameSite=Lax, comes with a top-level GET where it does not come with a cross-site POST, and
    /// the apex relay reads the state from the query. Only the name is taken from Apple's
    /// <c>user</c> field, the email being in the ID token; it travels protected and bound to this
    /// state, so it stays out of logs and cannot be replayed onto another sign-in.
    /// </remarks>
    public async Task<string?> GetFormPostRelayUrlAsync(string state, string? code, string? error, string? user)
    {
        OidcStateData stateData;
        try
        {
            stateData = DecodeState(state);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Rejected a form-post callback whose state failed to decode");
            return null;
        }

        var provider = await _providerService.GetProviderByIdAsync(stateData.ProviderId);
        if (provider is not { ProviderType: OidcProviderType.Apple })
            return null;

        var callbackPath = stateData.Intent switch
        {
            LinkIntent or RecoveryIntent => LinkCallbackPath,
            "setup" => SetupCallbackPath,
            _ => LoginCallbackPath,
        };

        var query = new Microsoft.AspNetCore.Http.Extensions.QueryBuilder { { "state", state } };
        if (!string.IsNullOrEmpty(code))
            query.Add("code", code);
        if (!string.IsNullOrEmpty(error))
            query.Add("error", error);
        if (ReadAppleUserName(user) is { } name)
            query.Add("provider_user", _providerUserProtector.Protect(
                JsonSerializer.Serialize(new ProviderUser(state, name)), stateData.ExpiresAt));

        return callbackPath + query.ToQueryString();
    }

    /// <summary>The longest name taken from a provider's <c>user</c> field.</summary>
    private const int MaxProviderUserNameLength = 100;

    /// <summary>
    /// The full name in Apple's <c>user</c> form field, <c>{"name":{"firstName","lastName"}}</c>,
    /// with control characters dropped and whitespace collapsed; null when it names no one. The
    /// field is unsigned, sent by the browser, so it is read as nothing more than a display name.
    /// </summary>
    internal static string? ReadAppleUserName(string? userJson)
    {
        if (string.IsNullOrWhiteSpace(userJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(userJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("name", out var nameElement)
                || nameElement.ValueKind != JsonValueKind.Object)
                return null;

            var parts = new[] { "firstName", "lastName" }
                .Select(p => GetStringProperty(nameElement, p))
                .Where(p => !string.IsNullOrWhiteSpace(p));

            var printable = new string(string.Join(' ', parts).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
            var cleaned = string.Join(' ', printable.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

            if (cleaned.Length == 0)
                return null;

            return cleaned.Length > MaxProviderUserNameLength ? cleaned[..MaxProviderUserNameLength].TrimEnd() : cleaned;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The name a form-post relay carried, when it was bound to <paramref name="state"/> and has not
    /// expired.
    /// </summary>
    private string? ReadProviderUserName(string? providerUser, string state)
    {
        if (string.IsNullOrEmpty(providerUser))
            return null;

        try
        {
            var payload = JsonSerializer.Deserialize<ProviderUser>(_providerUserProtector.Unprotect(providerUser));
            return payload?.State == state ? payload.Name : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            _logger.LogDebug(ex, "Ignored a provider user that failed to decode");
            return null;
        }
    }

    private sealed record ProviderUser(string State, string Name);

    #endregion

    #region Private Classes

    /// <summary>
    /// State data encoded in the state parameter
    /// </summary>
    internal class OidcStateData
    {
        public Guid ProviderId { get; set; }
        public string? ReturnUrl { get; set; }
        public string? Nonce { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public string Intent { get; set; } = "login";
        public Guid? SubjectId { get; set; }
        public string? TenantSlug { get; set; }

        /// <summary>The PKCE verifier, when the request sent a challenge; the state is encrypted, so it stays secret.</summary>
        public string? CodeVerifier { get; set; }
    }

    /// <summary>
    /// Token response from OIDC provider
    /// </summary>
    private class OidcProviderTokenResponse
    {
        [JsonPropertyName("access_token")]
        public string AccessToken { get; set; } = string.Empty;
        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }
        [JsonPropertyName("id_token")]
        public string IdToken { get; set; } = string.Empty;
        [JsonPropertyName("token_type")]
        public string TokenType { get; set; } = "Bearer";
        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }
    }

    /// <summary>
    /// Claims extracted from ID token
    /// </summary>
    internal class OidcIdTokenClaims
    {
        public string Sub { get; set; } = string.Empty;
        public string? Iss { get; set; }
        public JsonElement? Aud { get; set; }
        public string? Tid { get; set; }
        public string? Email { get; set; }

        [JsonPropertyName("email_verified")]
        [JsonConverter(typeof(LenientBooleanConverter))]
        public bool? EmailVerified { get; set; }

        public string? Name { get; set; }

        [JsonPropertyName("preferred_username")]
        public string? PreferredUsername { get; set; }

        /// <summary>The Workspace or Cloud domain a Google account belongs to; absent for any other.</summary>
        [JsonPropertyName("hd")]
        public string? HostedDomain { get; set; }

        [JsonIgnore]
        public OidcAccountName? AccountName => OidcAccountName.From(PreferredUsername, Name);

        [JsonPropertyName("given_name")]
        public string? GivenName { get; set; }

        [JsonPropertyName("family_name")]
        public string? FamilyName { get; set; }
        public string? Picture { get; set; }
        public string? Nonce { get; set; }
        public string? Sid { get; set; } // Session ID
        public string? SessionId => Sid;
        public long? Iat { get; set; }
        public long? Exp { get; set; }

        /// <summary>The account provider Nocturne Relay signed the person in with; no other provider sends it.</summary>
        public string? Idp { get; set; }
    }

    /// <summary>
    /// Reads a boolean claim sent as a JSON boolean or as the string <c>"true"</c>/<c>"false"</c>
    /// (Amazon Cognito and older ADFS send <c>email_verified</c> as a string). Anything else reads
    /// as absent rather than failing the login.
    /// </summary>
    internal sealed class LenientBooleanConverter : JsonConverter<bool?>
    {
        public override bool? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.True:
                    return true;
                case JsonTokenType.False:
                    return false;
                case JsonTokenType.String:
                    return bool.TryParse(reader.GetString(), out var parsed) ? parsed : null;
                default:
                    reader.Skip();
                    return null;
            }
        }

        /// <summary>Claims are only ever read.</summary>
        public override void Write(Utf8JsonWriter writer, bool? value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    #endregion
}
