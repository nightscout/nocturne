using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Manages OIDC provider configurations stored in the database, including config-driven
/// provider syncing, discovery document caching, and client-secret encryption.
/// </summary>
/// <seealso cref="IOidcProviderService"/>
public class OidcProviderService : IOidcProviderService
{
    private readonly IOidcProviderRepository _providers;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<OidcProviderService> _logger;
    private readonly IDataProtector _clientSecretProtector;
    private readonly OidcOptions _oidcOptions;
    private readonly ConfiguredOidcProviderIds _configuredIds;
    private readonly IRelaySignIn _relaySignIn;

    /// <summary>
    /// Initialises a new <see cref="OidcProviderService"/>.
    /// </summary>
    /// <param name="providers">Repository for the stored provider configurations and their cached discovery documents.</param>
    /// <param name="httpClientFactory">Factory for the HTTP client used to fetch discovery documents.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="dataProtectionProvider">
    /// Used to create a scoped <see cref="IDataProtector"/> for encrypting client secrets at rest.
    /// </param>
    /// <param name="oidcOptions">Config-file OIDC provider definitions for config-managed mode.</param>
    /// <param name="configuredIds">The ids the startup sync gave the configured providers' rows.</param>
    /// <param name="relaySignIn">Whether sign-in through Nocturne Relay is offered, which serves its row.</param>
    public OidcProviderService(
        IOidcProviderRepository providers,
        IHttpClientFactory httpClientFactory,
        ILogger<OidcProviderService> logger,
        IDataProtectionProvider dataProtectionProvider,
        IOptions<OidcOptions> oidcOptions,
        ConfiguredOidcProviderIds configuredIds,
        IRelaySignIn relaySignIn
    )
    {
        _providers = providers ?? throw new ArgumentNullException(nameof(providers));
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _clientSecretProtector = dataProtectionProvider.CreateProtector(
            "Nocturne.API.Services.Auth.OidcProviderService.ClientSecret.v1"
        );
        _oidcOptions = oidcOptions.Value;
        _configuredIds = configuredIds;
        _relaySignIn = relaySignIn;
    }

    /// <inheritdoc />
    public bool IsConfigManaged => _oidcOptions.Providers.Count > 0;

    /// <summary>
    /// Syncs config-managed OIDC providers into the <c>oidc_providers</c> table so that
    /// foreign keys from <c>subject_oidc_identities</c> are satisfied.
    /// Called at startup when providers are defined in <c>appsettings.json</c> rather than the database.
    /// </summary>
    /// <param name="services">Root service provider; a new scope is created internally.</param>
    public static async Task SyncConfigProvidersAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<OidcOptions>>().Value;
        if (options.Providers.Count == 0)
            return;

        var providers = scope.ServiceProvider.GetRequiredService<IOidcProviderRepository>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<OidcProviderService>>();

        var configured = options.Providers.Select(config => new NewOidcProvider(
            config.Name,
            TypeToString(config.ProviderType),
            OidcIssuer.Stored(config.IssuerUrl),
            config.ClientId,
            Id: CreateDeterministicGuid(config.IssuerUrl),
            OAuth2SettingsJson: SerializeOAuth2(config.OAuth2),
            AppleSettingsJson: SerializeApple(config.Apple),
            Scopes: NormalizeScopes(config.ProviderType, config.Scopes),
            DefaultRoles: config.DefaultRoles,
            IsEnabled: config.IsEnabled,
            DisplayOrder: config.DisplayOrder,
            Icon: config.Icon,
            ButtonColor: config.ButtonColor,
            TrustEmailForAccountMatching: config.TrustEmailForAccountMatching)).ToList();

        var ids = await providers.SyncConfiguredAsync(configured, DateTime.UtcNow, CancellationToken.None);
        scope.ServiceProvider.GetRequiredService<ConfiguredOidcProviderIds>()
            .Replace(configured.Select(provider => provider.IssuerUrl), ids);
        logger.LogInformation("Synced {Count} config-managed OIDC providers to database", options.Providers.Count);
    }

    /// <inheritdoc />
    /// <remarks>Nocturne Relay comes last while sign-in through it is offered (<see cref="RelayProviderAsync"/>).</remarks>
    public async Task<List<OidcProvider>> GetEnabledProvidersAsync()
    {
        var providers = IsConfigManaged
            ? ServedConfigProviders(enabledOnly: true).ToList()
            : (await _providers.ListAsync(enabledOnly: true, CancellationToken.None))
                .Where(record => !IsRelayRow(record))
                .Select(MapToModel)
                .ToList();

        if (await RelayProviderAsync() is { } relay)
            providers.Add(relay);
        return providers;
    }

    /// <inheritdoc />
    /// <remarks>Never Nocturne Relay, which no administrator configures.</remarks>
    public async Task<List<OidcProvider>> GetAllProvidersAsync()
    {
        if (IsConfigManaged)
            return ServedConfigProviders(enabledOnly: false).ToList();

        var records = await _providers.ListAsync(enabledOnly: false, CancellationToken.None);
        return records.Where(record => !IsRelayRow(record)).Select(MapToModel).ToList();
    }

    /// <inheritdoc />
    /// <remarks>Nocturne Relay only while sign-in through it is offered.</remarks>
    public async Task<OidcProvider?> GetProviderByIdAsync(Guid providerId)
    {
        if (IsConfigManaged)
        {
            if (ServedConfigProviders(enabledOnly: false).FirstOrDefault(p => p.Id == providerId) is { } configured)
                return configured;
        }
        else
        {
            var record = await _providers.GetAsync(providerId, CancellationToken.None);
            if (record is null)
                return null;
            if (!IsRelayRow(record))
                return MapToModel(record);
        }

        return await RelayProviderAsync() is { } relay && relay.Id == providerId ? relay : null;
    }

    /// <summary>
    /// Nocturne Relay as a provider, while this instance offers sign-in through it and its row is
    /// enabled for the client id it signs in as now. Reads only this database, so listing providers
    /// never waits on the relay.
    /// </summary>
    private async Task<OidcProvider?> RelayProviderAsync()
    {
        if (await _relaySignIn.OfferAsync(CancellationToken.None) is not { } offer)
            return null;

        var record = await _providers.FindNocturneRelayAsync(offer.Issuer, CancellationToken.None);
        if (record is not { IsEnabled: true } || record.ClientId != offer.ClientId)
            return null;

        var relay = MapToModel(record);
        relay.AdmitsOnlyKnownAccounts = offer.AdmitsOnlyKnownAccounts;
        return relay;
    }

    private static bool IsRelayRow(OidcProviderRecord record) => record.ProviderType == OidcProvider.NocturneRelayType;

    /// <summary>Whether <paramref name="providerId"/> is the relay row, which only the relay's reconcile writes.</summary>
    private async Task<bool> IsRelayRowAsync(Guid providerId) =>
        await _providers.GetAsync(providerId, CancellationToken.None) is { } record && IsRelayRow(record);

    /// <inheritdoc />
    public async Task<OidcProvider> CreateProviderAsync(OidcProvider provider)
    {
        RefuseWhileConfigManaged();
        provider.Id = await _providers.CreateAsync(
            new NewOidcProvider(
                provider.Name,
                TypeToString(provider.ProviderType),
                OidcIssuer.Stored(provider.IssuerUrl),
                provider.ClientId,
                OAuth2SettingsJson: SerializeOAuth2(provider.OAuth2),
                AppleSettingsJson: SerializeApple(provider.Apple),
                ClientSecretEncrypted: !string.IsNullOrEmpty(provider.ClientSecret) ? EncryptSecret(provider.ClientSecret) : null,
                Scopes: NormalizeScopes(provider.ProviderType, provider.Scopes),
                ClaimMappingsJson: JsonSerializer.Serialize(provider.ClaimMappings),
                DefaultRoles: provider.DefaultRoles,
                IsEnabled: provider.IsEnabled,
                DisplayOrder: provider.DisplayOrder,
                Icon: provider.Icon,
                ButtonColor: provider.ButtonColor,
                TrustEmailForAccountMatching: provider.TrustEmailForAccountMatching),
            CancellationToken.None);
        return provider;
    }

    /// <inheritdoc />
    public async Task<OidcProvider?> UpdateProviderAsync(OidcProvider provider)
    {
        RefuseWhileConfigManaged();
        if (await IsRelayRowAsync(provider.Id))
            return null;
        var updated = await _providers.UpdateAsync(
            provider.Id,
            new OidcProviderEdit(
                provider.Name,
                TypeToString(provider.ProviderType),
                SerializeOAuth2(provider.OAuth2),
                OidcIssuer.Stored(provider.IssuerUrl),
                provider.ClientId,
                !string.IsNullOrEmpty(provider.ClientSecret) ? EncryptSecret(provider.ClientSecret) : null,
                NormalizeScopes(provider.ProviderType, provider.Scopes),
                JsonSerializer.Serialize(provider.ClaimMappings),
                provider.DefaultRoles,
                provider.IsEnabled,
                provider.DisplayOrder,
                provider.Icon,
                provider.ButtonColor,
                SerializeApple(provider.Apple),
                provider.TrustEmailForAccountMatching),
            CancellationToken.None);
        return updated == null ? null : MapToModel(updated);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteProviderAsync(Guid providerId)
    {
        RefuseWhileConfigManaged();
        return !await IsRelayRowAsync(providerId) && await _providers.DeleteAsync(providerId, CancellationToken.None);
    }

    /// <inheritdoc />
    public async Task<bool> EnableProviderAsync(Guid providerId)
    {
        RefuseWhileConfigManaged();
        return !await IsRelayRowAsync(providerId) && await _providers.SetEnabledAsync(providerId, true, CancellationToken.None);
    }

    /// <inheritdoc />
    public async Task<bool> DisableProviderAsync(Guid providerId)
    {
        RefuseWhileConfigManaged();
        return !await IsRelayRowAsync(providerId) && await _providers.SetEnabledAsync(providerId, false, CancellationToken.None);
    }

    /// <exception cref="InvalidOperationException">The providers come from configuration, whose sync owns their rows.</exception>
    private void RefuseWhileConfigManaged()
    {
        if (IsConfigManaged)
            throw new InvalidOperationException("OIDC providers are config-managed; admin writes are refused.");
    }

    /// <inheritdoc />
    public async Task<OidcDiscoveryDocument?> GetDiscoveryDocumentAsync(
        Guid providerId,
        bool forceRefresh = false
    )
    {
        if (IsConfigManaged
            && ServedConfigProviders(enabledOnly: false).FirstOrDefault(p => p.Id == providerId) is { } configProvider)
        {
            // OAuth2 providers publish no discovery document; endpoints come from configuration.
            if (configProvider.ProviderType == OidcProviderType.OAuth2)
                return DiscoveryFromOAuth2Settings(configProvider.OAuth2);

            return await FetchDiscoveryDocumentAsync(configProvider.IssuerUrl);
        }

        // In config-managed mode only the relay row is read from the table.
        var record = await _providers.GetAsync(providerId, CancellationToken.None);
        if (record == null || IsConfigManaged && !IsRelayRow(record))
            return null;

        // OAuth2 providers publish no discovery document; endpoints come from configuration.
        if (ParseType(record.ProviderType) == OidcProviderType.OAuth2)
            return DiscoveryFromOAuth2Settings(DeserializeOAuth2(record.OAuth2SettingsJson));

        // Check if we have a cached document that's still valid (less than 24 hours old)
        if (
            !forceRefresh
            && record.DiscoveryDocumentJson != null
            && record.DiscoveryCachedAt.HasValue
            && record.DiscoveryCachedAt.Value > DateTime.UtcNow.AddHours(-24)
        )
        {
            try
            {
                return JsonSerializer.Deserialize<OidcDiscoveryDocument>(
                    record.DiscoveryDocumentJson
                );
            }
            catch
            {
                // Fall through to fetch fresh document
            }
        }

        // Fetch fresh discovery document
        var document = await FetchDiscoveryDocumentAsync(record.IssuerUrl);
        if (document != null)
        {
            await _providers.CacheDiscoveryDocumentAsync(
                providerId, JsonSerializer.Serialize(document), DateTime.UtcNow, CancellationToken.None);
        }

        return document;
    }

    /// <inheritdoc />
    public async Task<OidcProviderTestResult> TestProviderAsync(Guid providerId)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = new OidcProviderTestResult { Warnings = new List<string>() };

        var provider = await GetProviderByIdAsync(providerId);
        if (provider == null)
        {
            result.Success = false;
            result.Error = "Provider not found";
            return result;
        }

        // OAuth2 providers expose no discovery document to fetch; validate the configured endpoints instead.
        if (provider.ProviderType == OidcProviderType.OAuth2)
        {
            stopwatch.Stop();
            result.ResponseTime = stopwatch.Elapsed;
            var doc = DiscoveryFromOAuth2Settings(provider.OAuth2);
            result.DiscoveryDocument = doc;
            result.Success = doc is not null
                && !string.IsNullOrEmpty(doc.AuthorizationEndpoint)
                && !string.IsNullOrEmpty(doc.TokenEndpoint);

            if (!result.Success)
                result.Error = "OAuth2 provider is missing an authorization or token endpoint";
            else if (string.IsNullOrEmpty(doc!.UserInfoEndpoint))
                result.Warnings.Add("No userinfo endpoint configured; identity cannot be resolved");

            return result;
        }

        try
        {
            var document = await FetchDiscoveryDocumentAsync(provider.IssuerUrl);
            stopwatch.Stop();

            if (document == null)
            {
                result.Success = false;
                result.Error = "Failed to fetch discovery document";
                result.ResponseTime = stopwatch.Elapsed;
                return result;
            }

            result.Success = true;
            result.DiscoveryDocument = document;
            result.ResponseTime = stopwatch.Elapsed;

            // Add warnings for potential issues
            if (string.IsNullOrEmpty(document.UserInfoEndpoint))
            {
                result.Warnings.Add("Provider does not expose a UserInfo endpoint");
            }

            if (string.IsNullOrEmpty(document.EndSessionEndpoint))
            {
                result.Warnings.Add("Provider does not support RP-initiated logout");
            }

            // Cache the document (DB providers only)
            if (!IsConfigManaged)
            {
                await _providers.CacheDiscoveryDocumentAsync(
                    providerId, JsonSerializer.Serialize(document), DateTime.UtcNow, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            result.Success = false;
            result.Error = "The provider could not be reached.";
            result.ResponseTime = stopwatch.Elapsed;
            _logger.LogWarning(ex, "Error testing OIDC provider {ProviderId}", providerId);
        }

        return result;
    }

    private Task<OidcDiscoveryDocument?> FetchDiscoveryDocumentAsync(string issuerUrl) =>
        FetchDiscoveryDocumentAsync(_httpClientFactory, issuerUrl, _logger, CancellationToken.None);

    /// <summary>
    /// Fetch the OIDC discovery document from the provider. Null, with a warning logged, when it
    /// cannot be read; a cancellation of <paramref name="ct"/> is thrown.
    /// </summary>
    internal static async Task<OidcDiscoveryDocument?> FetchDiscoveryDocumentAsync(
        IHttpClientFactory httpClientFactory, string issuerUrl, ILogger logger, CancellationToken ct)
    {
        try
        {
            var httpClient = httpClientFactory.CreateClient("OidcProvider");
            var wellKnownUrl = $"{OidcIssuer.Stored(issuerUrl)}/.well-known/openid-configuration";

            var response = await httpClient.GetAsync(wellKnownUrl, ct);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(ct);
            var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            return new OidcDiscoveryDocument
            {
                Issuer = root.GetProperty("issuer").GetString() ?? issuerUrl,
                AuthorizationEndpoint = GetStringOrDefault(root, "authorization_endpoint"),
                TokenEndpoint = GetStringOrDefault(root, "token_endpoint"),
                UserInfoEndpoint = GetStringOrDefault(root, "userinfo_endpoint"),
                EndSessionEndpoint = GetStringOrDefault(root, "end_session_endpoint"),
                JwksUri = GetStringOrDefault(root, "jwks_uri"),
                IntrospectionEndpoint = GetStringOrDefault(root, "introspection_endpoint"),
                RevocationEndpoint = GetStringOrDefault(root, "revocation_endpoint"),
                ResponseTypesSupported = GetStringArrayOrDefault(root, "response_types_supported"),
                GrantTypesSupported = GetStringArrayOrDefault(root, "grant_types_supported"),
                ScopesSupported = GetStringArrayOrDefault(root, "scopes_supported"),
                IdTokenSigningAlgValuesSupported = GetStringArrayOrDefault(
                    root,
                    "id_token_signing_alg_values_supported"
                ),
                CodeChallengeMethodsSupported = GetStringArrayOrDefault(root, "code_challenge_methods_supported"),
                IdpsSupported = root.TryGetProperty("idps_supported", out var idps) && idps.ValueKind == JsonValueKind.Array
                    ? GetStringArrayOrDefault(root, "idps_supported")
                    : null,
            };
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(
                ex,
                "Failed to fetch OIDC discovery document from {IssuerUrl}",
                issuerUrl
            );
            return null;
        }
    }

    /// <summary>
    /// Creates a deterministic GUID from an issuer URL using SHA-1, over its stored form so a
    /// trailing slash in configuration does not change it.
    /// Used for config-defined providers so IDs survive app restarts.
    /// </summary>
    public static Guid CreateDeterministicGuid(string issuerUrl)
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes("nocturne-oidc-provider:" + OidcIssuer.Stored(issuerUrl)));
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50); // version 5
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }

    private static List<string> EnsureOpenIdScope(List<string> scopes)
    {
        if (scopes.Contains("openid")) return scopes;
        return ["openid", ..scopes];
    }

    /// <summary>
    /// Applies the correct default and required scopes for the provider's protocol. OIDC providers
    /// must always request <c>openid</c>; OAuth2 providers use exactly the scopes they are configured
    /// with and must never have <c>openid</c> forced onto them. Apple has no <c>profile</c> scope:
    /// it names its own, <c>name</c> and <c>email</c>.
    /// </summary>
    private static List<string> NormalizeScopes(OidcProviderType type, List<string> scopes) => type switch
    {
        OidcProviderType.OAuth2 => scopes,
        OidcProviderType.Apple => scopes.Count > 0 ? EnsureOpenIdScope(scopes) : ["openid", "name", "email"],
        _ => scopes.Count > 0 ? EnsureOpenIdScope(scopes) : ["openid", "profile", "email"],
    };

    /// <summary>Parses the stored provider-type string, defaulting to <see cref="OidcProviderType.Oidc"/>.</summary>
    private static OidcProviderType ParseType(string? value) =>
        Enum.TryParse<OidcProviderType>(value, ignoreCase: true, out var type) ? type : OidcProviderType.Oidc;

    /// <summary>Serializes a provider type to its lower-case storage form.</summary>
    private static string TypeToString(OidcProviderType type) => type.ToString().ToLowerInvariant();

    /// <summary>
    /// Builds the discovery document for an OAuth2 provider from its configured endpoints. OAuth2
    /// providers publish no discovery document, so this stands in for one using the operator-supplied
    /// authorization, token, and userinfo endpoints.
    /// </summary>
    private static OidcDiscoveryDocument? DiscoveryFromOAuth2Settings(OAuth2ProviderSettings? settings)
    {
        if (settings is null)
            return null;

        return new OidcDiscoveryDocument
        {
            AuthorizationEndpoint = settings.AuthorizationEndpoint,
            TokenEndpoint = settings.TokenEndpoint,
            UserInfoEndpoint = settings.UserInfoEndpoint,
            JwksUri = string.Empty,
        };
    }

    private static string? SerializeOAuth2(OAuth2ProviderSettings? settings) =>
        settings is null ? null : JsonSerializer.Serialize(settings);

    private static OAuth2ProviderSettings? DeserializeOAuth2(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<OAuth2ProviderSettings>(json);
        }
        catch
        {
            return null;
        }
    }

    private static string? SerializeApple(AppleProviderSettings? settings) =>
        settings is null ? null : JsonSerializer.Serialize(settings);

    private static AppleProviderSettings? DeserializeApple(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<AppleProviderSettings>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The configured providers that have a synced row, by display order then name. One with no
    /// row, as before the startup sync or after it failed, is not served: its id would have no row
    /// for an identity's foreign key.
    /// </summary>
    private IEnumerable<OidcProvider> ServedConfigProviders(bool enabledOnly) =>
        _oidcOptions.Providers
            .Where(p => !enabledOnly || p.IsEnabled)
            .OrderBy(p => p.DisplayOrder)
            .ThenBy(p => p.Name)
            .Select(MapConfigToModel)
            .OfType<OidcProvider>();

    private OidcProvider? MapConfigToModel(OidcProviderConfig config) =>
        _configuredIds.TryGet(config.IssuerUrl, out var id) ? MapConfigToModel(config, id) : null;

    private static OidcProvider MapConfigToModel(OidcProviderConfig config, Guid id) => new()
    {
        Id = id,
        Name = config.Name,
        ProviderType = config.ProviderType,
        OAuth2 = config.OAuth2,
        Apple = config.Apple,
        IssuerUrl = OidcIssuer.Stored(config.IssuerUrl),
        ClientId = config.ClientId,
        ClientSecret = config.ClientSecret,
        Scopes = NormalizeScopes(config.ProviderType, config.Scopes),
        DefaultRoles = config.DefaultRoles,
        IsEnabled = config.IsEnabled,
        DisplayOrder = config.DisplayOrder,
        Icon = config.Icon,
        ButtonColor = config.ButtonColor,
        TrustEmailForAccountMatching = OidcEmailTrust.Resolve(config.TrustEmailForAccountMatching, config.IssuerUrl),
    };

    private OidcProvider MapToModel(OidcProviderRecord entity)
    {
        Dictionary<string, string>? claimMappings = null;
        if (!string.IsNullOrEmpty(entity.ClaimMappingsJson))
        {
            try
            {
                claimMappings = JsonSerializer.Deserialize<Dictionary<string, string>>(
                    entity.ClaimMappingsJson
                );
            }
            catch
            {
                claimMappings = new Dictionary<string, string>();
            }
        }

        OidcDiscoveryDocument? discoveryDoc = null;
        if (!string.IsNullOrEmpty(entity.DiscoveryDocumentJson))
        {
            try
            {
                discoveryDoc = JsonSerializer.Deserialize<OidcDiscoveryDocument>(
                    entity.DiscoveryDocumentJson
                );
            }
            catch
            { /* ignore */
            }
        }

        return new OidcProvider
        {
            Id = entity.Id,
            Name = entity.Name,
            ProviderType = ParseType(entity.ProviderType),
            OAuth2 = DeserializeOAuth2(entity.OAuth2SettingsJson),
            Apple = DeserializeApple(entity.AppleSettingsJson),
            IssuerUrl = entity.IssuerUrl,
            ClientId = entity.ClientId,
            ClientSecret =
                entity.ClientSecretEncrypted != null
                    ? DecryptSecret(entity.ClientSecretEncrypted)
                    : null,
            Scopes = [.. entity.Scopes],
            ClaimMappings = claimMappings ?? new Dictionary<string, string>(),
            DefaultRoles = [.. entity.DefaultRoles],
            IsEnabled = entity.IsEnabled,
            IsNocturneRelay = IsRelayRow(entity),
            DisplayOrder = entity.DisplayOrder,
            Icon = entity.Icon,
            ButtonColor = entity.ButtonColor,
            DiscoveryDocument = discoveryDoc,
            DiscoveryCachedAt = entity.DiscoveryCachedAt,
            TrustEmailForAccountMatching = OidcEmailTrust.Resolve(entity.TrustEmailForAccountMatching, entity.IssuerUrl),
        };
    }

    /// <summary>
    /// Encrypt a secret for storage using ASP.NET Core Data Protection
    /// </summary>
    private byte[] EncryptSecret(string secret)
    {
        var plaintext = Encoding.UTF8.GetBytes(secret);
        return _clientSecretProtector.Protect(plaintext);
    }

    /// <summary>
    /// Decrypt a stored secret
    /// </summary>
    private string DecryptSecret(byte[] encrypted)
    {
        try
        {
            var decryptedBytes = _clientSecretProtector.Unprotect(encrypted);
            return Encoding.UTF8.GetString(decryptedBytes);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to decrypt OIDC provider client secret; falling back to plaintext."
            );
            return Encoding.UTF8.GetString(encrypted);
        }
    }

    private static string GetStringOrDefault(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop)
            ? prop.GetString() ?? string.Empty
            : string.Empty;
    }

    private static List<string> GetStringArrayOrDefault(JsonElement element, string propertyName)
    {
        if (
            !element.TryGetProperty(propertyName, out var prop)
            || prop.ValueKind != JsonValueKind.Array
        )
            return new List<string>();

        return prop.EnumerateArray()
            .Select(e => e.GetString())
            .Where(s => s != null)
            .Cast<string>()
            .ToList();
    }
}
