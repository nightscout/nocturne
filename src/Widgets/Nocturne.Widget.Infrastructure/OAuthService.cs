using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Widget.Contracts;

namespace Nocturne.Widget.Infrastructure;

/// <summary>
/// OAuth service implementation for device authorization flow
/// </summary>
public class OAuthService : IOAuthService
{
    private const string SoftwareId = "com.nocturne.widget.windows";
    private const string ClientName = "Nocturne Windows Widget";
    private const string ClientUri = "https://github.com/nightscout/nocturne";

    // The device flow never redirects, but RFC 7591 registration requires at least
    // one valid redirect URI. A custom scheme must contain a dot to be accepted.
    private const string RedirectUri = "com.nocturne.widget.windows://oauth/callback";

    private const string DefaultScopes =
        "glucose.read treatments.read devices.read therapy.read alerts.read";

    private readonly OAuthHttpClient _httpClient;
    private readonly ICredentialStore _credentialStore;
    private readonly ILogger<OAuthService> _logger;
    private readonly OAuthTokens _tokens;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Initializes with the HTTP client for token endpoint calls, credential persistence, and logging.
    /// </summary>
    public OAuthService(
        OAuthHttpClient httpClient,
        ICredentialStore credentialStore,
        ILogger<OAuthService> logger
    )
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _credentialStore =
            credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _tokens = new OAuthTokens(credentialStore, httpClient, TimeProvider.System, logger);
    }

    /// <inheritdoc />
    public async Task<DeviceAuthorizationResult> InitiateDeviceAuthorizationAsync(
        string apiUrl,
        IEnumerable<string>? scopes = null
    )
    {
        try
        {
            var scopeString = scopes != null ? string.Join(" ", scopes) : DefaultScopes;

            // RFC 7591 Dynamic Client Registration issues a new client_id on every call; the
            // stored credentials keep it for refresh.
            var clientId = await RegisterClientAsync(apiUrl, scopeString);
            if (string.IsNullOrEmpty(clientId))
            {
                return new DeviceAuthorizationResult
                {
                    Success = false,
                    Error = "Could not register with the Nocturne server",
                };
            }

            var requestUri = $"{apiUrl.TrimEnd('/')}/api/oauth/device";

            var content = new FormUrlEncodedContent(
                new Dictionary<string, string> { ["client_id"] = clientId, ["scope"] = scopeString }
            );

            var response = await _httpClient.PostAsync(requestUri, content);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadFromJsonAsync<OAuthErrorResponse>(
                    JsonOptions
                );
                _logger.LogWarning("Device authorization failed: {Error}", error?.Error);
                return new DeviceAuthorizationResult
                {
                    Success = false,
                    Error = error?.ErrorDescription ?? error?.Error ?? "Unknown error",
                };
            }

            var deviceResponse =
                await response.Content.ReadFromJsonAsync<DeviceAuthorizationResponse>(JsonOptions);
            if (deviceResponse is null)
            {
                return new DeviceAuthorizationResult
                {
                    Success = false,
                    Error = "Invalid response from server",
                };
            }

            var state = new DeviceAuthorizationState
            {
                ApiUrl = apiUrl,
                ClientId = clientId,
                DeviceCode = deviceResponse.DeviceCode,
                UserCode = deviceResponse.UserCode,
                VerificationUri = deviceResponse.VerificationUri,
                VerificationUriComplete = deviceResponse.VerificationUriComplete,
                ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(deviceResponse.ExpiresIn),
                Interval = deviceResponse.Interval,
            };

            await _credentialStore.SaveDeviceAuthStateAsync(state);

            _logger.LogInformation(
                "Device authorization initiated. User code: {UserCode}, Verification: {Uri}",
                state.UserCode,
                state.VerificationUri
            );

            return new DeviceAuthorizationResult { Success = true, State = state };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error initiating device authorization");
            return new DeviceAuthorizationResult { Success = false, Error = ex.Message };
        }
    }

    /// <summary>
    /// Registers this widget with the Nocturne server via RFC 7591 Dynamic Client
    /// Registration and returns the new client_id the server assigned.
    /// </summary>
    private async Task<string?> RegisterClientAsync(string apiUrl, string scopeString)
    {
        try
        {
            var requestUri = $"{apiUrl.TrimEnd('/')}/api/oauth/register";
            var payload = new
            {
                ClientName,
                SoftwareId,
                ClientUri,
                RedirectUris = new[] { RedirectUri },
                Scope = scopeString,
            };

            var response = await _httpClient.PostAsJsonAsync(requestUri, payload, JsonOptions);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadFromJsonAsync<OAuthErrorResponse>(JsonOptions);
                _logger.LogWarning("Client registration failed: {Error}", error?.Error);
                return null;
            }

            var registration = await response.Content.ReadFromJsonAsync<ClientRegistrationResponse>(
                JsonOptions
            );
            return registration?.ClientId;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error registering client with {ApiUrl}", apiUrl);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<DevicePollResult> PollForAuthorizationAsync()
    {
        try
        {
            var state = await _credentialStore.GetDeviceAuthStateAsync();
            if (state is null)
            {
                return new DevicePollResult
                {
                    Success = false,
                    Error = "No pending device authorization",
                };
            }

            if (DateTimeOffset.UtcNow >= state.ExpiresAt)
            {
                await _credentialStore.ClearDeviceAuthStateAsync();
                return new DevicePollResult
                {
                    Success = false,
                    Expired = true,
                    Error = "Device code has expired",
                };
            }

            var requestUri = $"{state.ApiUrl.TrimEnd('/')}/api/oauth/token";
            var content = new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["grant_type"] = EnumWireNames<OAuthTokenGrantType>.Of(OAuthTokenGrantType.DeviceCode),
                    ["device_code"] = state.DeviceCode,
                    ["client_id"] = state.ClientId,
                }
            );

            var response = await _httpClient.PostAsync(requestUri, content);

            if (response.IsSuccessStatusCode)
            {
                var tokenResponse = await response.Content.ReadFromJsonAsync<TokenResponse>(
                    JsonOptions
                );
                if (tokenResponse is null)
                {
                    return new DevicePollResult
                    {
                        Success = false,
                        Error = "Invalid token response",
                    };
                }

                // Parse scopes from response
                var scopes =
                    tokenResponse.Scope?.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    ?? Array.Empty<string>();

                var credentials = new NocturneCredentials
                {
                    ApiUrl = state.ApiUrl,
                    ClientId = state.ClientId,
                    AccessToken = tokenResponse.AccessToken,
                    RefreshToken = tokenResponse.RefreshToken ?? string.Empty,
                    ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(tokenResponse.ExpiresIn),
                    Scopes = scopes.ToList().AsReadOnly(),
                };

                await _tokens.SaveAsync(credentials);
                await _credentialStore.ClearDeviceAuthStateAsync();

                _logger.LogInformation("Device authorization completed successfully");

                return new DevicePollResult { Success = true };
            }

            var error = await response.Content.ReadFromJsonAsync<OAuthErrorResponse>(JsonOptions);
            var errorCode = error?.Error ?? "unknown_error";

            return EnumWireNames<OAuthErrorCode>.Parse(error?.Error) switch
            {
                OAuthErrorCode.AuthorizationPending => new DevicePollResult { Success = false, Pending = true },
                OAuthErrorCode.SlowDown => new DevicePollResult
                {
                    Success = false,
                    Pending = true,
                    SlowDown = true,
                },
                OAuthErrorCode.ExpiredToken => new DevicePollResult
                {
                    Success = false,
                    Expired = true,
                    Error = "Device code has expired",
                },
                OAuthErrorCode.AccessDenied => new DevicePollResult
                {
                    Success = false,
                    AccessDenied = true,
                    Error = "User denied the authorization",
                },
                _ => new DevicePollResult
                {
                    Success = false,
                    Error = error?.ErrorDescription ?? errorCode,
                },
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error polling for device authorization");
            return new DevicePollResult { Success = false, Error = ex.Message };
        }
    }

    /// <inheritdoc />
    public Task<NocturneCredentials?> GetValidCredentialsAsync(CancellationToken cancellationToken) =>
        _tokens.GetValidAsync(cancellationToken);

    /// <inheritdoc />
    public Task<HttpResponseMessage> GetAsync(string path, CancellationToken cancellationToken) =>
        _tokens.GetAsync(path, cancellationToken);

    /// <inheritdoc />
    public async Task SignOutAsync()
    {
        await _tokens.SignOutAsync();
        await _credentialStore.ClearDeviceAuthStateAsync();
    }

    #region Response Models

    private class DeviceAuthorizationResponse
    {
        [JsonPropertyName("device_code")]
        public string DeviceCode { get; set; } = string.Empty;

        [JsonPropertyName("user_code")]
        public string UserCode { get; set; } = string.Empty;

        [JsonPropertyName("verification_uri")]
        public string VerificationUri { get; set; } = string.Empty;

        [JsonPropertyName("verification_uri_complete")]
        public string? VerificationUriComplete { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }

        [JsonPropertyName("interval")]
        public int Interval { get; set; } = 5;
    }

    private class TokenResponse
    {
        [JsonPropertyName("access_token")]
        public string AccessToken { get; set; } = string.Empty;

        [JsonPropertyName("token_type")]
        public string TokenType { get; set; } = string.Empty;

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("scope")]
        public string? Scope { get; set; }
    }

    private class ClientRegistrationResponse
    {
        [JsonPropertyName("client_id")]
        public string ClientId { get; set; } = string.Empty;
    }

    private class OAuthErrorResponse
    {
        [JsonPropertyName("error")]
        public string Error { get; set; } = string.Empty;

        [JsonPropertyName("error_description")]
        public string? ErrorDescription { get; set; }
    }

    #endregion
}
