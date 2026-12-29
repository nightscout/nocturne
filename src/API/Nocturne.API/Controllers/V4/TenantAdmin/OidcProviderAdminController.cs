using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenApi.Remote.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.TenantAdmin;

/// <summary>
/// OIDC sign-in providers for the instance. Create, read, update, delete, enable, disable and test providers.
/// </summary>
/// <remarks>
/// Allows platform administrators to register, update, and remove OIDC providers (Google,
/// Microsoft, custom IdPs) that are presented on the login page. Only users with the
/// <c>platform_admin</c> role may access these endpoints. Endpoints are allowed during
/// initial setup (<see cref="AllowDuringSetupAttribute"/>) so that an admin can configure
/// a provider before any passkeys exist.
/// </remarks>
[ApiController]
[System.ComponentModel.DisplayName("OIDC Providers")]
[Tags("TenantAdmin")]
[Route("api/v4/admin/oidc-providers")]
[Produces("application/json")]
[Authorize(Roles = "platform_admin")]
[AllowDuringSetup]
public class OidcProviderAdminController : ControllerBase
{
    private readonly IOidcProviderService _providerService;
    private readonly ISubjectRepository _subjects;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<OidcProviderAdminController> _logger;

    public OidcProviderAdminController(
        IOidcProviderService providerService,
        ISubjectRepository subjects,
        IHttpClientFactory httpClientFactory,
        ILogger<OidcProviderAdminController> logger)
    {
        _logger = logger;
        _providerService = providerService;
        _subjects = subjects ?? throw new ArgumentNullException(nameof(subjects));
        _httpClientFactory = httpClientFactory;
    }

    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<OidcProviderResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll()
    {
        var providers = await _providerService.GetAllProvidersAsync();
        return Ok(providers.Select(OidcProviderResponse.FromDomain).ToList());
    }

    [HttpPost]
    [RemoteCommand(Invalidates = ["GetAll"])]
    [ProducesResponseType(typeof(OidcProviderResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create([FromBody] CreateOidcProviderRequest request)
    {
        if (await HttpContext.IsCallerInactiveAsync(HttpContext.RequestAborted))
            return Challenge();

        if (RefuseWhileConfigManaged() is { } refusal) return refusal;

        var provider = new OidcProvider
        {
            Id = Guid.CreateVersion7(),
            Name = request.Name,
            ProviderType = request.ProviderType,
            OAuth2 = request.OAuth2,
            Apple = request.Apple,
            IssuerUrl = request.IssuerUrl,
            ClientId = request.ClientId,
            ClientSecret = request.ClientSecret,
            // Null scopes are filled with the protocol's defaults by the provider service.
            Scopes = request.Scopes ?? [],
            ClaimMappings = request.ClaimMappings ?? new(),
            DefaultRoles = request.DefaultRoles ?? ["readable"],
            IsEnabled = request.IsEnabled,
            DisplayOrder = request.DisplayOrder,
            Icon = request.Icon,
            ButtonColor = request.ButtonColor,
            TrustEmailForAccountMatching =
                request.TrustEmailForAccountMatching ?? OidcEmailTrust.IsTrustedByDefault(request.IssuerUrl),
        };

        var created = await _providerService.CreateProviderAsync(provider);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, OidcProviderResponse.FromDomain(created));
    }

    /// <inheritdoc cref="IOidcProviderService.IsConfigManaged"/>
    [HttpGet("config-managed")]
    [RemoteQuery]
    [ProducesResponseType(typeof(ConfigManagedResponse), StatusCodes.Status200OK)]
    public IActionResult GetConfigManaged()
        => Ok(new ConfigManagedResponse(_providerService.IsConfigManaged));

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(OidcProviderResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id)
    {
        var provider = await _providerService.GetProviderByIdAsync(id);
        return provider is null or { IsNocturneRelay: true } ? NotFound() : Ok(OidcProviderResponse.FromDomain(provider));
    }

    [HttpPut("{id:guid}")]
    [RemoteCommand(Invalidates = ["GetAll"])]
    [ProducesResponseType(typeof(OidcProviderResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Update(
        Guid id, [FromBody] UpdateOidcProviderRequest request, [FromQuery] bool force = false)
    {
        if (await HttpContext.IsCallerInactiveAsync(HttpContext.RequestAborted))
            return Challenge();

        if (RefuseWhileConfigManaged() is { } refusal) return refusal;

        var existing = await _providerService.GetProviderByIdAsync(id);
        if (existing is null or { IsNocturneRelay: true }) return NotFound();

        if (request.RemoveClientSecret)
        {
            if (!string.IsNullOrEmpty(request.ClientSecret))
                return this.BadRequestProblem("A request cannot both set and remove the client secret.");
            if (request.ProviderType == OidcProviderType.Apple)
                return this.BadRequestProblem("Sign in with Apple needs its private key, so it cannot be removed.");
        }

        if (existing.IsEnabled && !request.IsEnabled && !force)
        {
            var conflict = await CheckWouldLockOutUsersAsync(id, disable: true);
            if (conflict is not null) return conflict;
        }

        var sameIssuer = string.Equals(
            OidcIssuer.Stored(existing.IssuerUrl), OidcIssuer.Stored(request.IssuerUrl), StringComparison.OrdinalIgnoreCase);
        if ((existing.ClientSecretUnreadable || !string.IsNullOrEmpty(existing.ClientSecret))
            && string.IsNullOrEmpty(request.ClientSecret)
            && !request.RemoveClientSecret
            && !(sameIssuer && TokenEndpoint(existing.ProviderType, existing.OAuth2) == TokenEndpoint(request.ProviderType, request.OAuth2)))
        {
            return this.ProblemWithCode(
                "client_secret_required",
                "The issuer or the token endpoint changed, so the client secret must be given again.",
                StatusCodes.Status400BadRequest,
                "Bad Request");
        }

        existing.Name = request.Name;
        existing.ProviderType = request.ProviderType;
        existing.OAuth2 = request.OAuth2;
        existing.Apple = request.Apple;
        existing.IssuerUrl = request.IssuerUrl;
        existing.ClientId = request.ClientId;
        // Null leaves the stored secret as it is, which another save may have replaced since the read.
        existing.ClientSecret = request.ClientSecret;
        existing.Scopes = request.Scopes ?? existing.Scopes;
        existing.ClaimMappings = request.ClaimMappings ?? existing.ClaimMappings;
        existing.DefaultRoles = request.DefaultRoles ?? existing.DefaultRoles;
        existing.IsEnabled = request.IsEnabled;
        existing.DisplayOrder = request.DisplayOrder;
        existing.Icon = request.Icon;
        existing.ButtonColor = request.ButtonColor;
        existing.TrustEmailForAccountMatching =
            request.TrustEmailForAccountMatching
            ?? (sameIssuer ? existing.TrustEmailForAccountMatching : OidcEmailTrust.IsTrustedByDefault(request.IssuerUrl));

        var updated = await _providerService.UpdateProviderAsync(existing, request.RemoveClientSecret);
        return updated is null ? NotFound() : Ok(OidcProviderResponse.FromDomain(updated));
    }

    /// <summary>The token endpoint a provider is given by its settings; empty when its issuer publishes it.</summary>
    private static string TokenEndpoint(OidcProviderType type, OAuth2ProviderSettings? settings) =>
        type == OidcProviderType.OAuth2 ? settings?.TokenEndpoint?.Trim().ToLowerInvariant() ?? "" : "";

    [HttpDelete("{id:guid}")]
    [RemoteCommand(Invalidates = ["GetAll"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(Guid id, [FromQuery] bool force = false)
    {
        if (RefuseWhileConfigManaged() is { } refusal) return refusal;

        if (!force)
        {
            var conflict = await CheckWouldLockOutUsersAsync(id, disable: false);
            if (conflict is not null) return conflict;
        }

        var deleted = await _providerService.DeleteProviderAsync(id);
        return deleted ? NoContent() : NotFound();
    }

    /// <inheritdoc cref="IOidcProviderService.EnableProviderAsync"/>
    [HttpPost("{id:guid}/enable")]
    [RemoteCommand(Invalidates = ["GetAll"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Enable(Guid id)
    {
        if (await HttpContext.IsCallerInactiveAsync(HttpContext.RequestAborted))
            return Challenge();

        if (RefuseWhileConfigManaged() is { } refusal) return refusal;

        var enabled = await _providerService.EnableProviderAsync(id);
        return enabled ? NoContent() : NotFound();
    }

    /// <inheritdoc cref="IOidcProviderService.DisableProviderAsync"/>
    [HttpPost("{id:guid}/disable")]
    [RemoteCommand(Invalidates = ["GetAll"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Disable(Guid id, [FromQuery] bool force = false)
    {
        if (RefuseWhileConfigManaged() is { } refusal) return refusal;

        if (!force)
        {
            var conflict = await CheckWouldLockOutUsersAsync(id, disable: true);
            if (conflict is not null) return conflict;
        }

        var disabled = await _providerService.DisableProviderAsync(id);
        return disabled ? NoContent() : NotFound();
    }

    /// <inheritdoc cref="IOidcProviderService.TestProviderAsync"/>
    [HttpPost("{id:guid}/test")]
    [RemoteCommand]
    [ProducesResponseType(typeof(OidcProviderTestResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestExisting(Guid id)
    {
        var provider = await _providerService.GetProviderByIdAsync(id);
        if (provider is null or { IsNocturneRelay: true }) return NotFound();

        var result = await _providerService.TestProviderAsync(id);
        return Ok(result);
    }

    [HttpPost("test")]
    [RemoteCommand]
    [ProducesResponseType(typeof(OidcProviderTestResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> TestUnsaved([FromBody] TestProviderRequest request)
    {
        var sw = Stopwatch.StartNew();
        var result = new OidcProviderTestResult();

        try
        {
            var discoveryUrl = OidcIssuer.Stored(request.IssuerUrl) + "/.well-known/openid-configuration";

            // Named, not the unnamed default, which carries no address policy.
            var httpClient = _httpClientFactory.CreateClient("OidcProvider");
            httpClient.Timeout = TimeSpan.FromSeconds(10);

            var response = await httpClient.GetAsync(discoveryUrl);
            sw.Stop();
            result.ResponseTime = sw.Elapsed;

            if (!response.IsSuccessStatusCode)
            {
                result.Success = false;
                result.Error = $"Discovery document returned HTTP {(int)response.StatusCode}";
                return Ok(result);
            }

            var json = await response.Content.ReadAsStringAsync();
            var doc = JsonSerializer.Deserialize<JsonElement>(json);

            result.Success = true;
            result.DiscoveryDocument = new OidcDiscoveryDocument
            {
                Issuer = doc.TryGetProperty("issuer", out var issuer) ? issuer.GetString() ?? "" : "",
                AuthorizationEndpoint = doc.TryGetProperty("authorization_endpoint", out var authEp) ? authEp.GetString() ?? "" : "",
                TokenEndpoint = doc.TryGetProperty("token_endpoint", out var tokenEp) ? tokenEp.GetString() ?? "" : "",
                UserInfoEndpoint = doc.TryGetProperty("userinfo_endpoint", out var userInfoEp) ? userInfoEp.GetString() : null,
                EndSessionEndpoint = doc.TryGetProperty("end_session_endpoint", out var endSessionEp) ? endSessionEp.GetString() : null,
                JwksUri = doc.TryGetProperty("jwks_uri", out var jwks) ? jwks.GetString() ?? "" : ""
            };

            if (string.IsNullOrEmpty(result.DiscoveryDocument.AuthorizationEndpoint))
                result.Warnings.Add("Discovery document is missing authorization_endpoint");
            if (string.IsNullOrEmpty(result.DiscoveryDocument.TokenEndpoint))
                result.Warnings.Add("Discovery document is missing token_endpoint");
            if (string.IsNullOrEmpty(result.DiscoveryDocument.JwksUri))
                result.Warnings.Add("Discovery document is missing jwks_uri");
        }
        catch (TaskCanceledException)
        {
            sw.Stop();
            result.ResponseTime = sw.Elapsed;
            result.Success = false;
            result.Error = "Connection timed out after 10 seconds";
        }
        catch (HttpRequestException ex)
        {
            sw.Stop();
            result.ResponseTime = sw.Elapsed;
            result.Success = false;
            result.Error = "The provider could not be reached.";
            _logger.LogWarning(ex, "Could not reach the discovery document of OIDC provider {Issuer}", request.IssuerUrl);
        }

        return Ok(result);
    }

    /// <summary>The problem code of the refusal of a write while the providers come from configuration.</summary>
    public const string ConfigManagedCode = "oidc_provider_config_managed";

    /// <summary>
    /// Refuses with 409 while <see cref="IOidcProviderService.IsConfigManaged"/>: the next start's sync
    /// owns those rows, and a write would be overwritten or, for an update, store the configured secret.
    /// Returns <see langword="null"/> otherwise.
    /// </summary>
    private ObjectResult? RefuseWhileConfigManaged() =>
        _providerService.IsConfigManaged
            ? this.ProblemWithCode(
                ConfigManagedCode,
                "Identity providers come from configuration, so they are changed there.",
                StatusCodes.Status409Conflict,
                "Conflict")
            : null;

    /// <summary>The code of the refusal that leaves accounts able to sign in only through Nocturne Relay.</summary>
    public const string WouldLeaveRelayOnlyCode = "would_leave_relay_only";

    /// <summary>
    /// Refuses with 409 when deleting or disabling the provider would leave any account unable to
    /// sign in (<see cref="ISubjectRepository.CountStrandedByProviderAsync"/>), or, with
    /// <c>would_leave_relay_only</c>, able to sign in only through Nocturne Relay
    /// (<see cref="ISubjectRepository.CountLeftOnRelayByProviderAsync"/>), which stops when its plan
    /// ends. Returns <see langword="null"/> when the operation does neither.
    /// </summary>
    /// <remarks>
    /// The caller can pass <c>force</c> to go ahead anyway, e.g. to switch off a compromised
    /// provider. The stranded members then recover through a recovery code from an administrator
    /// (<see cref="Identity.MemberRecoveryController.IssueRecoveryCode"/>), or, when no administrator
    /// can sign in and the site is in recovery mode, from the operator
    /// (<see cref="PlatformAdmin.TenantController.IssueRecoveryCode"/>).
    /// </remarks>
    private async Task<IActionResult?> CheckWouldLockOutUsersAsync(Guid providerId, bool disable)
    {
        var strandedCount = await _subjects.CountStrandedByProviderAsync(providerId, HttpContext.RequestAborted);
        var action = disable ? "Disabling" : "Deleting";

        if (strandedCount == 0)
        {
            var relayOnlyCount = await _subjects.CountLeftOnRelayByProviderAsync(providerId, HttpContext.RequestAborted);
            if (relayOnlyCount == 0)
                return null;

            var relayRefusal = this.ProblemWithCode(
                WouldLeaveRelayOnlyCode,
                $"{action} this provider would leave {relayOnlyCount} user(s) able to sign in only through Nocturne Relay. "
                    + "When the relay stops, they cannot sign in.",
                StatusCodes.Status409Conflict,
                "Conflict");
            ((ProblemDetails)relayRefusal.Value!).Extensions["affectedUserCount"] = relayOnlyCount;
            return relayRefusal;
        }

        var refusal = this.ProblemWithCode(
            "would_lock_out_users",
            $"{action} this provider would leave accounts with no way to sign in. "
                + $"{strandedCount} user(s) sign in only through this provider and would be locked out.",
            StatusCodes.Status409Conflict,
            "Conflict");
        ((ProblemDetails)refusal.Value!).Extensions["affectedUserCount"] = strandedCount;
        return refusal;
    }
}

// --- DTOs ---

public record CreateOidcProviderRequest(
    string Name,
    string IssuerUrl,
    string ClientId,
    string? ClientSecret = null,
    List<string>? Scopes = null,
    Dictionary<string, string>? ClaimMappings = null,
    List<string>? DefaultRoles = null,
    bool IsEnabled = true,
    int DisplayOrder = 0,
    string? Icon = null,
    string? ButtonColor = null,
    OidcProviderType ProviderType = OidcProviderType.Oidc,
    OAuth2ProviderSettings? OAuth2 = null,
    AppleProviderSettings? Apple = null,
    bool? TrustEmailForAccountMatching = null);

/// <param name="Name">The name people see for the provider.</param>
/// <param name="IssuerUrl">
/// For OpenID Connect, the base URL of the discovery document. For plain OAuth2, the URL that names the provider in the
/// identities it signs in, such as <c>https://github.com</c>.
/// </param>
/// <param name="ClientId">The ID the provider gave this app. For Apple, the Services ID.</param>
/// <param name="ClientSecret">The secret the provider gave this app; for Apple, the <c>.p8</c> private key. Null keeps the stored one.</param>
/// <param name="Scopes">The OAuth2 scopes a sign-in asks the provider for. Null keeps the stored ones.</param>
/// <param name="ClaimMappings">Kept with the provider and returned with it; a sign-in does not read them. Null keeps the stored ones.</param>
/// <param name="DefaultRoles">The roles a new user from this provider gets. Null keeps the stored ones.</param>
/// <param name="IsEnabled">Whether people can sign in through the provider; true when left out.</param>
/// <param name="DisplayOrder">The provider's place on the sign-in page, lowest first; 0 when left out.</param>
/// <param name="Icon">An icon URL or CSS class for the sign-in button. Null removes the stored one.</param>
/// <param name="ButtonColor">The color of the sign-in button. Null removes the stored one.</param>
/// <param name="ProviderType">
/// The protocol the provider speaks, which decides whether <paramref name="OAuth2"/> or <paramref name="Apple"/> is
/// needed. OpenID Connect when left out.
/// </param>
/// <param name="OAuth2">The endpoints and claims of a plain OAuth2 provider, which needs them. Null removes the stored ones.</param>
/// <param name="Apple">
/// The Apple Developer account values a Sign in with Apple provider signs its secret with, which needs them. Null
/// removes the stored ones.
/// </param>
/// <param name="TrustEmailForAccountMatching">
/// Null keeps the stored setting, or takes the default of a new <paramref name="IssuerUrl"/>: the
/// stored one was chosen for the old issuer.
/// </param>
/// <param name="RemoveClientSecret">
/// Deletes the stored client secret, for a provider that is now a public client. An empty or absent
/// <paramref name="ClientSecret"/> alone keeps it. Refused for Apple and beside a new secret.
/// </param>
public record UpdateOidcProviderRequest(
    string Name,
    string IssuerUrl,
    string ClientId,
    string? ClientSecret = null,
    List<string>? Scopes = null,
    Dictionary<string, string>? ClaimMappings = null,
    List<string>? DefaultRoles = null,
    bool IsEnabled = true,
    int DisplayOrder = 0,
    string? Icon = null,
    string? ButtonColor = null,
    OidcProviderType ProviderType = OidcProviderType.Oidc,
    OAuth2ProviderSettings? OAuth2 = null,
    AppleProviderSettings? Apple = null,
    bool? TrustEmailForAccountMatching = null,
    bool RemoveClientSecret = false);

/// <param name="Id">The provider's ID.</param>
/// <param name="Name">The name people see for the provider.</param>
/// <param name="IssuerUrl">
/// For OpenID Connect, the base URL of the discovery document. For plain OAuth2, the URL that names the provider in the
/// identities it signs in.
/// </param>
/// <param name="ClientId">The ID the provider gave this app. For Apple, the Services ID.</param>
/// <param name="HasSecret">Whether a client secret is stored. The secret itself is never returned.</param>
/// <param name="Scopes">The OAuth2 scopes a sign-in asks the provider for.</param>
/// <param name="ClaimMappings">Kept with the provider; a sign-in does not read them.</param>
/// <param name="DefaultRoles">The roles a new user from this provider gets.</param>
/// <param name="IsEnabled">Whether people can sign in through the provider.</param>
/// <param name="DisplayOrder">The provider's place on the sign-in page, lowest first.</param>
/// <param name="Icon">An icon URL or CSS class for the sign-in button.</param>
/// <param name="ButtonColor">The color of the sign-in button.</param>
/// <param name="ProviderType">The protocol the provider speaks.</param>
/// <param name="OAuth2">The endpoints and claims of a plain OAuth2 provider.</param>
/// <param name="Apple">The Apple Developer account values a Sign in with Apple provider signs its secret with.</param>
/// <param name="TrustEmailForAccountMatching">
/// Whether a verified email address the provider sends may find an existing account, which is then offered to add the
/// sign-in.
/// </param>
/// <param name="ClientSecretUnreadable">
/// The stored client secret cannot be decrypted, so nobody can sign in with this provider until it is
/// entered again. <paramref name="HasSecret"/> stays true: a secret is stored.
/// </param>
public record OidcProviderResponse(
    Guid Id,
    string Name,
    string IssuerUrl,
    string ClientId,
    bool HasSecret,
    List<string> Scopes,
    Dictionary<string, string> ClaimMappings,
    List<string> DefaultRoles,
    bool IsEnabled,
    int DisplayOrder,
    string? Icon,
    string? ButtonColor,
    OidcProviderType ProviderType,
    OAuth2ProviderSettings? OAuth2,
    AppleProviderSettings? Apple,
    bool TrustEmailForAccountMatching,
    bool ClientSecretUnreadable)
{
    public static OidcProviderResponse FromDomain(OidcProvider p) => new(
        p.Id,
        p.Name,
        p.IssuerUrl,
        p.ClientId,
        HasSecret: !string.IsNullOrEmpty(p.ClientSecret) || p.ClientSecretUnreadable,
        p.Scopes,
        p.ClaimMappings,
        p.DefaultRoles,
        p.IsEnabled,
        p.DisplayOrder,
        p.Icon,
        p.ButtonColor,
        p.ProviderType,
        p.OAuth2,
        p.Apple,
        p.TrustEmailForAccountMatching,
        p.ClientSecretUnreadable);
}

public record ConfigManagedResponse(bool IsConfigManaged);

public record TestProviderRequest(
    string IssuerUrl,
    string? ClientId = null,
    string? ClientSecret = null);
