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
/// Open that URL, sign in, then complete the connection with the code it returns. A desktop token can
/// also be issued.
/// </summary>
/// <remarks>
/// The user opens the returned authorize URL, signs in and solves the CAPTCHA in their own browser,
/// then pastes the resulting code back. The server exchanges it (PKCE) for a refresh token and stores
/// it as the connector secret. This is the only viable interactive flow: headless login is
/// CAPTCHA-blocked, and Medtronic's Auth0 client only allows the <c>com.medtronic.carepartner:/sso</c>
/// custom-scheme redirect, so no web callback can receive the code.
/// </remarks>
[ApiController]
[System.ComponentModel.DisplayName("CareLink Connect")]
[Tags("Connectors")]
[Route("api/v4/connectors/carelink/connect")]
[Authorize]
// Completing this flow writes the signed-in CareLink username and country into the tenant's
// connector configuration, which GET returns in the clear. Every demo visitor is the same member,
// so a visitor who signed in with their real Medtronic account would hand that identifier to every
// later visitor and pull their CGM data into the shared tenant.
//
// ConnectorConfigurationService refuses the write too, and that is what makes the property hold —
// Complete calls SaveSecretsAsync outside any try/catch and before the configuration write, so the
// service guard aborts the flow there and nothing is stored. This attribute is about where the
// refusal lands: it answers 403 at authorization time, before the Medtronic authorization-code
// exchange, so a visitor is not walked through a CAPTCHA and a sign-in only to have their
// single-use code burned by a failure at the end.
[DenyDemoSubject]
public partial class CareLinkConnectController : ControllerBase
{
    private static readonly string ConnectorName =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(CareLinkConnectorConfiguration)).ConnectorId;

    private static readonly TimeSpan FlowTtl = TimeSpan.FromMinutes(10);

    /// <summary>How long the exchanged token waits for the profile before it is stored without a username.</summary>
    private static readonly TimeSpan ProfileTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Scope carried by a desktop link token. Deliberately outside the OAuth scope vocabulary:
    /// MemberScopeMiddleware intersects member permissions with token scopes, so the resulting
    /// PermissionTrie and granted-scope set are both empty and every permission- or scope-gated
    /// endpoint denies the token — it reaches nothing beyond the two flow actions below, which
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

    /// <summary>Overridden in tests to supply a fake HTTP handler.</summary>
    protected virtual CareLinkAuthFlowService CreateAuthFlow() =>
        new(_loggerFactory.CreateLogger<CareLinkAuthFlowService>());

    private string CacheKey(string state) => $"carelink-oauth:{_tenantAccessor.Context?.TenantId}:{state}";

    /// <summary>
    /// Begins the connect flow: builds the Auth0 authorize URL and stashes the PKCE verifier server-side.
    /// The client opens <c>AuthorizeUrl</c> in a new tab.
    /// </summary>
    [HttpPost("start")]
    [ScopeDecidedBy(typeof(CareLinkConnectController), nameof(CanConfigureConnectors))]
    [RemoteCommand]
    [ProducesResponseType(typeof(CareLinkConnectStartResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CareLinkConnectStartResponse>> Start(
        [FromBody] CareLinkConnectStartRequest request, CancellationToken ct)
    {
        if (!CanConfigureConnectors())
            return this.ForbiddenForScope(Scope.TenantSettings);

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
    /// Completes the connect flow: exchanges the pasted code for a refresh token and stores it as the
    /// connector secret, beside the username that CareLink reports, which also becomes the username in the
    /// settings. Returns the username and country for the config form.
    /// </summary>
    [HttpPost("complete")]
    [ScopeDecidedBy(typeof(CareLinkConnectController), nameof(CanConfigureConnectors))]
    [RemoteCommand(Invalidates = ["Configuration_GetConfiguration", "Configuration_GetAllConnectorStatus"])]
    [ProducesResponseType(typeof(CareLinkConnectCompleteResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CareLinkConnectCompleteResponse>> Complete(
        [FromBody] CareLinkConnectCompleteRequest request, CancellationToken ct)
    {
        if (!CanConfigureConnectors())
            return this.ForbiddenForScope(Scope.TenantSettings);

        if (string.IsNullOrWhiteSpace(request.Code) || string.IsNullOrWhiteSpace(request.State))
            return this.BadRequestProblem("Both code and state are required.");

        // Accept either the bare code or the full redirect URL the user copied.
        var code = ExtractCode(request.Code.Trim());

        if (!_cache.TryGetValue(CacheKey(request.State), out FlowState? flowState) || flowState == null)
            return this.BadRequestProblem("Sign-in session expired or not found. Start the connect flow again.");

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
            _logger.LogDebug(ex, "CareLink connect: profile fetch failed (non-fatal)");
        }

        // The secrets first: when they cannot be stored, the settings still name the account whose token stays.
        await StoreSignInAsync(username);
        // A token of a name the settings do not hold is never used; one with no name is used for whatever they hold.
        if (!await PersistSignedInAccountAsync(flowState.Server, username, country, ct) && username is not null)
            await StoreSignInAsync(null);

        _logger.LogInformation("CareLink connect completed for tenant {Tenant}", _tenantAccessor.Context?.TenantId);

        return Ok(new CareLinkConnectCompleteResponse
        {
            Success = true,
            Username = username,
            Country = country,
        });

        Task StoreSignInAsync(string? belongsTo) => _configService.SaveSecretsAsync(
            ConnectorName,
            CareLinkSignInSecrets
                .Updates(result.RefreshToken, belongsTo, result.ClientId, result.TokenUrl, result.Audience)
                .Where(s => !string.IsNullOrEmpty(s.Value))
                .ToDictionary(s => s.Key, s => s.Value!),
            User.Identity?.Name ?? "carelink-connect", saver: null, ct);
    }

    /// <summary>
    /// Mints a short-lived link code for the desktop companion app. The code carries the server URL
    /// plus a tenant-pinned bearer token scoped to this controller, so the app can drive
    /// <c>start</c>/<c>complete</c> for the user's tenant without a second login. The app intercepts
    /// the <c>com.medtronic.carepartner:/sso</c> redirect in its own webview, removing the
    /// manual code-paste step of the browser flow.
    /// </summary>
    [HttpPost("desktop-token")]
    [RemoteCommand]
    [RequireScope(Scope.TenantSettings)]
    [ProducesResponseType(typeof(CareLinkDesktopTokenResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<CareLinkDesktopTokenResponse>> DesktopToken(CancellationToken ct)
    {
        var auth = HttpContext.GetAuthContext();
        var tenantId = _tenantAccessor.Context?.TenantId;
        if (auth is not { IsAuthenticated: true, SubjectId: not null } || tenantId is null)
            return Unauthorized();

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
    /// Whether the caller may sign a CareLink account into this tenant. The flow stores a refresh
    /// token as the connector secret and writes the signed-in account into the connector
    /// configuration. It is a browser ceremony for the person who administers the tenant, so it takes
    /// <see cref="Scope.TenantSettings"/> and not a connector scope an app can be given; or a desktop
    /// link token, whose scope resolves
    /// to nothing (see <see cref="DesktopTokenScope"/>) so no scope gate can admit it, and which
    /// <see cref="DesktopToken"/> mints only for an active caller whose session is live and that
    /// already held the permission.
    /// </summary>
    private bool CanConfigureConnectors() =>
        Scope.Satisfies(
            HttpContext.GetGrantedScopes(), Scope.TenantSettings)
        || HttpContext.GetAuthContext()?.Scopes.Contains(DesktopTokenScope) == true;

    /// <summary>
    /// Writes what the sign-in established into the connector configuration: the region its tokens
    /// belong to, and the account that authenticated. Without this the connector has
    /// credentials but no username, which is a required setting — so it never syncs — and its region
    /// can point at the other CareLink cloud, sending every data request to a host that rejects the
    /// token. The desktop companion has no settings form at all, so only the server can do this.
    /// Never fails the connect: the credentials are stored all the same and the user can fill the form in.
    /// </summary>
    /// <returns>Whether the configuration was written.</returns>
    private async Task<bool> PersistSignedInAccountAsync(
        string server, string? username, string? country, CancellationToken ct)
    {
        try
        {
            var existing = await _configService.GetConfigurationAsync(ConnectorName, ct);
            using var merged = MergeSignedInAccount(existing?.Configuration, server, username, country);
            await _configService.SaveConfigurationAsync(
                ConnectorName, merged, User.Identity?.Name ?? "carelink-connect", ct: ct);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "CareLink connect: could not persist the signed-in account to the configuration");
            return false;
        }
    }

    /// <summary>
    /// Applies the signed-in account to the stored configuration. The region is authoritative — it is
    /// the cloud the stored tokens belong to — while a username or country the profile did not report
    /// leaves whatever is configured alone. Merges into <paramref name="existing"/> because
    /// <see cref="IConnectorConfigurationService.SaveConfigurationAsync"/> replaces every key but the
    /// enabled flag, and dropping the tenant's sync toggles and intervals here would be silent.
    /// </summary>
    public static JsonDocument MergeSignedInAccount(
        JsonDocument? existing, string server, string? username, string? country)
    {
        var config = existing is not null
            ? JsonNode.Parse(existing.RootElement.GetRawText())?.AsObject() ?? new JsonObject()
            : new JsonObject();

        config["server"] = server;
        if (!string.IsNullOrWhiteSpace(username))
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

/// <summary>Result of completing the flow, with optional profile details for auto-fill.</summary>
public class CareLinkConnectCompleteResponse
{
    public bool Success { get; set; }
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
