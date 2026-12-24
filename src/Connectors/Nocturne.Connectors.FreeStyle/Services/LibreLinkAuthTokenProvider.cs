using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.FreeStyle.Configurations;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.FreeStyle.Services;

/// <summary>
///     Token provider for LibreLinkUp authentication.
///     Returns a Bearer token for API requests.
/// </summary>
public class LibreLinkAuthTokenProvider(
    HttpClient httpClient,
    IConnectorTokenCache tokenCache,
    IConnectorServerResolver<LibreLinkUpConnectorConfiguration> serverResolver,
    ITenantAccessor tenantAccessor,
    ILogger<LibreLinkAuthTokenProvider> logger,
    IRetryDelayStrategy retryDelayStrategy,
    TimeProvider timeProvider
) : AuthTokenProviderBase<LibreLinkUpConnectorConfiguration>(
    httpClient, tokenCache, serverResolver, tenantAccessor, logger, retryDelayStrategy)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly TimeProvider _timeProvider = timeProvider;

    /// <summary>
    ///     LibreLinkUp tokens typically last 24 hours.
    /// </summary>
    protected override int TokenLifetimeBufferMinutes => 60;

    protected override async Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
        LibreLinkUpConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var maxRetries = LoginAttempts(config);

        var token = await ExecuteWithRetryAsync(
            async attempt =>
            {
                _logger.LogInformation(
                    "Authenticating with LibreLinkUp for user: {Username} (attempt {Attempt}/{MaxRetries})",
                    config.Username,
                    attempt + 1,
                    maxRetries);

                var loginPayload = new
                {
                    email = config.Username,
                    password = config.Password
                };

                var json = JsonSerializer.Serialize(loginPayload);
                var content = new StringContent(json, Encoding.UTF8, "application/json");

                var response = await _httpClient.PostAsync(
                    _serverResolver.BuildUrl(config, LibreLinkUpConstants.ApiPaths.Login),
                    content,
                    cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    var shouldRetry = await HandleErrorResponseAsync(
                        response, "LibreLinkUp authentication", cancellationToken);
                    return (null, shouldRetry);
                }

                var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

                if (IsLockedOutResponse(responseContent))
                {
                    _logger.LogWarning(
                        "LibreLinkUp locked (429), backing off for 5 minutes"
                    );
                    await Task.Delay(TimeSpan.FromMinutes(5), cancellationToken);
                    return (null, true);
                }

                var loginResponse = JsonSerializer.Deserialize<LibreLoginResponse>(
                    responseContent,
                    JsonOptions
                );

                if (loginResponse?.Data?.AuthTicket?.Token != null) return (loginResponse.Data.AuthTicket.Token, false);

                if (loginResponse?.Status == LibreLinkUpConstants.RejectedCredentialStatus)
                {
                    RecordLoginAnswer(credentialsRefused: true);
                    _logger.LogError("LibreLinkUp authentication failed: credentials were not accepted");
                    return (null, false);
                }

                if (loginResponse?.Status == LibreLinkUpConstants.AccountActionRequiredStatus)
                {
                    RecordLoginAnswer(ConnectorSyncReason.SignInAccountActionRequired);
                    _logger.LogError(
                        "LibreLinkUp authentication failed: the account must accept updated terms in the LibreLinkUp app");
                    return (null, false);
                }

                if (loginResponse?.Data?.Redirect == true)
                {
                    RecordLoginAnswer(ConnectorSyncReason.SignInWrongServer);
                    _logger.LogError(
                        "LibreLinkUp authentication failed: the account is not in region {Region}, LibreLinkUp names {AccountRegion}",
                        config.Region,
                        loginResponse.Data.Region);
                    return (null, false);
                }

                _logger.LogError("LibreLinkUp authentication failed: Invalid response structure");
                return (null, false);
            },
            maxRetries,
            "LibreLinkUp authentication",
            cancellationToken
        );

        if (string.IsNullOrEmpty(token)) return (null, DateTime.MinValue, null);

        var expiresAt = _timeProvider.GetUtcNow().UtcDateTime.AddHours(24);

        _logger.LogInformation(
            "LibreLinkUp authentication successful, token expires at {ExpiresAt}",
            expiresAt);

        return (token, expiresAt, null);
    }

    private static bool IsLockedOutResponse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;

        try
        {
            using var doc = JsonDocument.Parse(content);
            if (!doc.RootElement.TryGetProperty("data", out var data))
                return false;

            if (data.TryGetProperty("code", out var code) && code.GetInt32() != 60)
                return false;

            if (!data.TryGetProperty("message", out var message))
                return false;

            var messageText = message.GetString();
            return !string.IsNullOrWhiteSpace(messageText) &&
                   string.Equals(messageText, "locked", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private class LibreLoginResponse
    {
        public int? Status { get; set; }
        public LibreLoginData? Data { get; set; }
    }

    private class LibreLoginData
    {
        public LibreAuthTicket? AuthTicket { get; set; }

        /// <summary>
        ///     Set, with no ticket and as HTTP 200, when the account lives on the server of another region
        ///     (<c>{"status":0,"data":{"redirect":true,"region":"us"}}</c>).
        /// </summary>
        public bool? Redirect { get; set; }

        /// <summary>The region <see cref="Redirect"/> names.</summary>
        public string? Region { get; set; }
    }

    private class LibreAuthTicket
    {
        public string? Token { get; set; }
    }
}
