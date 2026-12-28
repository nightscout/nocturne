using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Nocturne.API.Controllers.V4.Base;
using OpenApi.Remote.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Services;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Connectors;

/// <summary>
/// Connects a CareLink account by pasting a sign-in code. Start a connection to get an authorize URL.
/// Open that URL, sign in, then complete the sign-in with the code it returns, and confirm the account
/// it names. A desktop token can also be issued.
/// </summary>
/// <remarks>
/// The user opens the returned authorize URL, signs in and solves the CAPTCHA in their own browser,
/// then pastes the resulting code back. The server exchanges it (PKCE) for a refresh token, and stores
/// it as the connector secret once the person confirms the account it belongs to: someone who sets up
/// the sites of several people can be signed in to the wrong one. This is the only viable interactive
/// flow: headless login is CAPTCHA-blocked, and Medtronic's Auth0 client only allows the
/// <c>com.medtronic.carepartner:/sso</c> custom-scheme redirect, so no web callback can receive the code.
/// </remarks>
[ApiController]
[System.ComponentModel.DisplayName("CareLink Connect")]
[Tags("Connectors")]
[Route("api/v4/connectors/carelink/connect")]
[Authorize]
// Confirming the account writes the signed-in CareLink username and country into the tenant's
// connector configuration, which GET returns in the clear. Every demo visitor is the same member,
// so a visitor who signed in with their real Medtronic account would hand that identifier to every
// later visitor and pull their CGM data into the shared tenant.
//
// ConnectorConfigurationService refuses that write too, and that is what makes the property hold.
// This attribute is about where the refusal lands: it answers 403 at authorization time, before the
// Medtronic authorization-code exchange, so a visitor is not walked through a CAPTCHA and a sign-in
// only to be refused at the confirmation, with the account name already on the shared screen.
[DenyDemoSubject]
public partial class CareLinkConnectController : ControllerBase
{
    private static readonly string ConnectorName =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(CareLinkConnectorConfiguration)).ConnectorId;

    private static readonly TimeSpan FlowTtl = TimeSpan.FromMinutes(10);
    private const int MaxUsernameLength = 256;

    /// <summary>How long the exchanged token waits for the profile before the person types the name.</summary>
    private static readonly TimeSpan ProfileTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Scope carried by a desktop link token. Deliberately outside the OAuth scope vocabulary:
    /// MemberScopeMiddleware intersects member permissions with token scopes, so the resulting
    /// PermissionTrie and granted-scope set are both empty and every permission- or scope-gated
    /// endpoint denies the token. It reaches only the start, complete and confirm actions, which
    /// recognise it from the credential's own scope list.
    /// </summary>
    private const string DesktopTokenScope = "connectors:carelink:connect";
    private static readonly TimeSpan DesktopTokenLifetime = TimeSpan.FromMinutes(10);

    private readonly IConnectorConfigurationService _configService;
    private readonly IMemoryCache _cache;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly IJwtService _jwtService;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<CareLinkConnectController> _logger;

    public CareLinkConnectController(
        IConnectorConfigurationService configService,
        IMemoryCache cache,
        ITenantAccessor tenantAccessor,
        IJwtService jwtService,
        ILoggerFactory loggerFactory,
        ILogger<CareLinkConnectController> logger)
    {
        _configService = configService;
        _cache = cache;
        _tenantAccessor = tenantAccessor;
        _jwtService = jwtService;
        _loggerFactory = loggerFactory;
        _logger = logger;
    }

    /// <summary>Server-side flow state stashed between start and complete, keyed by tenant + state.</summary>
    private sealed record FlowState(
        string CodeVerifier, string ClientId, string TokenUrl, string RedirectUri, string? Audience, string Server);

    /// <summary>
    /// A finished sign-in held between complete and confirm, keyed as <see cref="FlowState"/> is.
    /// <paramref name="Username"/> is null when CareLink did not give the account name.
    /// </summary>
    private sealed record SignedInAccount(
        CareLinkAuthFlowService.AuthResult Tokens, string Server, string? Username, string? Country)
    {
        /// <summary>Lets one request at a time answer, so the account is stored once.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>
        /// What the first answer led to. A person whose response was lost asks again and must read what
        /// happened, not that the sign-in expired.
        /// </summary>
        public CareLinkConnectConfirmResponse? Outcome { get; set; }
    }

    private const string ExpiredDetail = "Sign-in session expired or not found. Start the connect flow again.";

    private string CacheKey(string state) => $"carelink-oauth:{_tenantAccessor.Context?.TenantId}:{state}";

    private string ConfirmationKey(string state) =>
        $"carelink-oauth-confirm:{_tenantAccessor.Context?.TenantId}:{state}";

    /// <summary>
    /// Begins the connect flow: builds the Auth0 authorize URL and stashes the PKCE verifier server-side.
    /// The client opens <c>AuthorizeUrl</c> in a new tab.
    /// </summary>
    [HttpPost("start")]
    [ScopeDecidedBy(typeof(CareLinkConnectController), nameof(MaySignIn))]
    [RemoteCommand]
    [ProducesResponseType(typeof(CareLinkConnectStartResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CareLinkConnectStartResponse>> Start(
        [FromBody] CareLinkConnectStartRequest request, CancellationToken ct)
    {
        if (!MaySignIn())
            return SignInForbidden();

        var server = string.IsNullOrWhiteSpace(request.Server) ? "EU" : request.Server.Trim().ToUpperInvariant();
        if (server != "EU" && server != "US")
            return this.BadRequestProblem("Server must be 'EU' or 'US'.");

        using var flow = CreateAuthFlow();
        var authorize = await flow.BuildAuthorizeUrlAsync(server, ct);
        if (authorize == null)
            return this.BadRequestProblem("Could not start CareLink sign-in. Please try again.");

        _cache.Set(
            CacheKey(authorize.State),
            new FlowState(authorize.CodeVerifier, authorize.ClientId, authorize.TokenUrl, authorize.RedirectUri, authorize.Audience, server),
            FlowTtl);

        return Ok(new CareLinkConnectStartResponse
        {
            AuthorizeUrl = authorize.AuthorizeUrl,
            State = authorize.State,
        });
    }

    /// <summary>
    /// Finishes the sign-in: exchanges the pasted code for a refresh token and reads the name of the
    /// account it belongs to. Stores nothing in the site; <see cref="Confirm"/> does.
    /// </summary>
    [HttpPost("complete")]
    [ScopeDecidedBy(typeof(CareLinkConnectController), nameof(MaySignIn))]
    [RemoteCommand]
    [ProducesResponseType(typeof(CareLinkConnectCompleteResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CareLinkConnectCompleteResponse>> Complete(
        [FromBody] CareLinkConnectCompleteRequest request, CancellationToken ct)
    {
        if (!MaySignIn())
            return SignInForbidden();

        if (string.IsNullOrWhiteSpace(request.Code) || string.IsNullOrWhiteSpace(request.State))
            return this.BadRequestProblem("Both code and state are required.");

        // Accept either the bare code or the full redirect URL the user copied.
        var code = ExtractCode(request.Code.Trim());

        if (!_cache.TryGetValue(CacheKey(request.State), out FlowState? flowState) || flowState == null)
            return this.BadRequestProblem(ExpiredDetail);

        // CareLink takes the code once, so a client that goes away now must not lose the token it gives.
        ct = CancellationToken.None;

        using var flow = CreateAuthFlow();
        var result = await flow.ExchangeCodeAsync(
            code, flowState.CodeVerifier, flowState.ClientId, flowState.TokenUrl, flowState.RedirectUri, flowState.Audience, ct);
        if (result == null)
            return this.BadRequestProblem("Could not complete sign-in. The code may have expired. Start the flow again.");

        _cache.Remove(CacheKey(request.State));

        string? username = null, country = null;
        try
        {
            using var profileTimeout = new CancellationTokenSource(ProfileTimeout);
            var me = await flow.FetchUserInfoAsync(result.AccessToken, flowState.Server, profileTimeout.Token);
            username = string.IsNullOrWhiteSpace(me?.Username) ? null : me.Username.Trim();
            country = me?.Country;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "CareLink connect: the account name could not be read, so the person types it");
        }

        _cache.Set(
            ConfirmationKey(request.State),
            new SignedInAccount(result, flowState.Server, username, country),
            FlowTtl);

        return Ok(new CareLinkConnectCompleteResponse
        {
            Success = false,
            ConfirmationRequired = true,
            Username = username,
            Country = country,
        });
    }

    /// <summary>
    /// Answers whether the site uses the account that <see cref="Complete"/> named. Yes stores its refresh
    /// token, region, name and country, and the connector uses it from then on. No drops the sign-in, and a
    /// connector that already works keeps its account.
    /// </summary>
    [HttpPost("confirm")]
    [ScopeDecidedBy(typeof(CareLinkConnectController), nameof(MaySignIn))]
    [RemoteCommand(Invalidates = ["Configuration_GetConfiguration", "Configuration_GetAllConnectorStatus"])]
    [ProducesResponseType(typeof(CareLinkConnectConfirmResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CareLinkConnectConfirmResponse>> Confirm(
        [FromBody] CareLinkConnectConfirmRequest request, CancellationToken ct)
    {
        if (!MaySignIn())
            return SignInForbidden();

        if (string.IsNullOrWhiteSpace(request.State))
            return this.BadRequestProblem("The state is required.");

        var key = ConfirmationKey(request.State);
        if (!_cache.TryGetValue(key, out SignedInAccount? signedIn) || signedIn is null)
        {
            return request.UseAccount
                ? this.BadRequestProblem(ExpiredDetail)
                : Ok(new CareLinkConnectConfirmResponse { Connected = false });
        }

        await signedIn.Gate.WaitAsync(ct);
        try
        {
            if (signedIn.Outcome is { } outcome)
                return outcome.Connected || !request.UseAccount ? Ok(outcome) : this.BadRequestProblem(ExpiredDetail);

            if (!request.UseAccount)
            {
                _cache.Remove(key);
                return Ok(signedIn.Outcome = new CareLinkConnectConfirmResponse { Connected = false });
            }

            var username = signedIn.Username ?? request.Username?.Trim();
            if (string.IsNullOrEmpty(username))
                return this.BadRequestProblem("CareLink did not give the account name. Enter it.");
            if (username.Length > MaxUsernameLength)
                return this.BadRequestProblem($"The account name can have at most {MaxUsernameLength} characters.");

            await StoreAccountAsync(signedIn, username);
            _logger.LogInformation("CareLink connect completed for tenant {Tenant}", _tenantAccessor.Context?.TenantId);

            return Ok(signedIn.Outcome = new CareLinkConnectConfirmResponse
            {
                Connected = true,
                Username = username,
                Country = signedIn.Country,
            });
        }
        finally
        {
            signedIn.Gate.Release();
        }
    }

    /// <summary>
    /// Mints a short-lived link code for the desktop companion app. The code carries the server URL
    /// plus a tenant-pinned bearer token scoped to this controller, so the app can drive
    /// <c>start</c>, <c>complete</c> and <c>confirm</c> for the user's tenant without a second login. The app intercepts
    /// the <c>com.medtronic.carepartner:/sso</c> redirect in its own webview, removing the
    /// manual code-paste step of the browser flow.
    /// </summary>
    [HttpPost("desktop-token")]
    [ScopeDecidedBy(typeof(CareLinkConnectController), nameof(PersonMaySignIn))]
    [RemoteCommand]
    [ProducesResponseType(typeof(CareLinkDesktopTokenResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CareLinkDesktopTokenResponse>> DesktopToken(CancellationToken ct)
    {
        var auth = HttpContext.GetAuthContext();
        var tenantId = _tenantAccessor.Context?.TenantId;
        if (auth is not { IsAuthenticated: true, SubjectId: not null } || tenantId is null)
            return Unauthorized();

        if (!PersonMaySignIn())
            return SignInForbidden();

        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        var subjectId = auth.SubjectId ?? throw new InvalidOperationException("Authenticated subject id is required.");

        var token = _jwtService.GenerateAccessToken(
            new SubjectInfo
            {
                Id = subjectId,
                Name = auth.SubjectName ?? string.Empty,
                Email = auth.Email,
            },
            permissions: [],
            roles: [],
            scopes: [DesktopTokenScope],
            tenantId: tenantId,
            lifetime: DesktopTokenLifetime);

        var serverUrl = HttpContext.PublicSiteOrigin();

        _logger.LogInformation(
            "CareLink desktop link code minted for tenant {Tenant} by subject {Subject}",
            tenantId, subjectId);

        return Ok(new CareLinkDesktopTokenResponse
        {
            LinkCode = $"nocturne-connect://link?server={Uri.EscapeDataString(serverUrl)}&token={Uri.EscapeDataString(token)}",
            ExpiresInSeconds = (int)DesktopTokenLifetime.TotalSeconds,
        });
    }

    /// <summary>
    /// Whether the caller may sign a CareLink account into this tenant: somebody who
    /// <see cref="PersonMaySignIn"/>, or a desktop link token. The token's scope resolves to nothing (see
    /// <see cref="DesktopTokenScope"/>) so no scope gate can admit it, and <see cref="DesktopToken"/> mints
    /// it only for an active caller whose session is live and who passed the same check.
    /// </summary>
    private bool MaySignIn() =>
        PersonMaySignIn() || HttpContext.GetAuthContext()?.Scopes.Contains(DesktopTokenScope) == true;

    /// <summary>
    /// Whether the caller's own credential may sign an account in, and make a desktop link code. The
    /// sign-in is a browser ceremony for a person who sets up the site's data sources, so
    /// <see cref="Scope.ConnectorsReadWrite"/> is enough only for a session: an app or an API key can be
    /// given that scope too. <see cref="Scope.TenantSettings"/> is enough for any credential.
    /// </summary>
    private bool PersonMaySignIn()
    {
        var granted = HttpContext.GetGrantedScopes();
        return Scope.Satisfies(granted, Scope.TenantSettings)
            || (HttpContext.GetAuthContext() is { IsAuthenticated: true } auth
                && SessionCredentials.IsSession(auth.AuthType)
                && Scope.Satisfies(granted, Scope.ConnectorsReadWrite));
    }

    /// <summary>Names the scope that would let this credential in, which for an app is not the one it may hold.</summary>
    private ScopeForbiddenResult SignInForbidden() =>
        this.ForbiddenForScope(
            HttpContext.GetAuthContext() is { } auth && !SessionCredentials.IsSession(auth.AuthType)
                ? Scope.TenantSettings
                : Scope.ConnectorsReadWrite);

    /// <summary>Creates the client of CareLink's sign-in. Overridden in tests to supply a fake HTTP handler.</summary>
    protected virtual CareLinkAuthFlowService CreateAuthFlow() =>
        new(_loggerFactory.CreateLogger<CareLinkAuthFlowService>());

    /// <summary>
    /// Stores the confirmed account in one write: the tokens as the connector secrets, and the region they
    /// belong to with the account's name and country in the configuration. Without the name the connector
    /// never syncs, and with another account's region or name CareLink refuses its data requests, so no
    /// failure can leave one half. The desktop companion has no settings form, so only the server can write
    /// them. A closed tab does not cancel the write.
    /// </summary>
    private async Task StoreAccountAsync(SignedInAccount account, string username)
    {
        var tokens = account.Tokens;
        var secrets = CareLinkSignInSecrets
            .Updates(tokens.RefreshToken, username, tokens.ClientId, tokens.TokenUrl, tokens.Audience)
            .Where(s => !string.IsNullOrEmpty(s.Value))
            .ToDictionary(s => s.Key, s => s.Value!);

        var existing = await _configService.GetConfigurationAsync(ConnectorName, CancellationToken.None);
        using var merged = MergeSignedInAccount(existing?.Configuration, account.Server, username, account.Country);
        await _configService.SaveConfigurationWithSecretsAsync(
            ConnectorName, merged, secrets, User.Identity?.Name ?? "carelink-connect", CancellationToken.None);
    }

    /// <summary>
    /// Applies the confirmed account to the stored configuration. The region is the cloud the stored tokens
    /// belong to, and the name is the account's. A country the profile did not report leaves the
    /// configured one alone. Merges into <paramref name="existing"/> because
    /// <see cref="IConnectorConfigurationService.SaveConfigurationAsync"/> replaces every key but the
    /// enabled flag, and dropping the tenant's sync toggles and intervals here would be silent.
    /// </summary>
    public static JsonDocument MergeSignedInAccount(
        JsonDocument? existing, string server, string username, string? country)
    {
        var config = existing is not null
            ? JsonNode.Parse(existing.RootElement.GetRawText())?.AsObject() ?? new JsonObject()
            : new JsonObject();

        config["server"] = server;
        config["username"] = username;
        if (!string.IsNullOrWhiteSpace(country))
            config["countryCode"] = country.ToLowerInvariant();

        return JsonDocument.Parse(config.ToJsonString());
    }

    private static string ExtractCode(string input)
    {
        var match = CodeRegex().Match(input);
        return match.Success ? Uri.UnescapeDataString(match.Groups[1].Value) : input;
    }

    [GeneratedRegex(@"[?&]code=([^&\s]+)")]
    private static partial Regex CodeRegex();
}

/// <summary>Request to begin the CareLink connect flow.</summary>
public class CareLinkConnectStartRequest
{
    /// <summary>Region: "EU" (Outside-US, incl. Australia) or "US".</summary>
    public string Server { get; set; } = "EU";
}

/// <summary>The authorize URL to open and the opaque state to echo back on completion.</summary>
public class CareLinkConnectStartResponse
{
    public string AuthorizeUrl { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
}

/// <summary>Request to complete the flow with the code captured from the redirect.</summary>
public class CareLinkConnectCompleteRequest
{
    /// <summary>The authorization code, or the full <c>com.medtronic.carepartner:/sso?code=...</c> URL.</summary>
    public string Code { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
}

/// <summary>The account that signed in, which <c>confirm</c> has to answer for.</summary>
public class CareLinkConnectCompleteResponse
{
    /// <summary>
    /// Whether the account is stored, which it never is before <c>confirm</c>. A desktop app or a browser
    /// tab older than the confirmation reads only this, and must not report a connection.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>Whether <c>confirm</c> must answer before the account is stored.</summary>
    public bool ConfirmationRequired { get; set; }

    /// <summary>The account name, or null when CareLink did not give it and the person must type it.</summary>
    public string? Username { get; set; }
    public string? Country { get; set; }
}

/// <summary>The answer to "You signed in as this account. Use it?"</summary>
public class CareLinkConnectConfirmRequest
{
    public string State { get; set; } = string.Empty;

    /// <summary>True stores the account. False drops the sign-in.</summary>
    public bool UseAccount { get; set; }

    /// <summary>The account name the person typed. Read only when <c>complete</c> could not name the account.</summary>
    public string? Username { get; set; }
}

/// <summary>Whether the site now uses the account, and the account it uses.</summary>
public class CareLinkConnectConfirmResponse
{
    public bool Connected { get; set; }
    public string? Username { get; set; }
    public string? Country { get; set; }
}

/// <summary>A link code for the desktop companion app.</summary>
public class CareLinkDesktopTokenResponse
{
    /// <summary>
    /// <c>nocturne-connect://link?server=…&amp;token=…</c> — pasted into the desktop app (or later
    /// opened as a deep link). Carries the server base URL and a short-lived bearer token.
    /// </summary>
    public string LinkCode { get; set; } = string.Empty;

    /// <summary>Seconds until the embedded token expires.</summary>
    public int ExpiresInSeconds { get; set; }
}
