using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Twiist.Configurations;
using Nocturne.Connectors.Twiist.Models;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.Connectors.Twiist.Services;

/// <summary>
/// Token provider for Twiist Insight via AWS Cognito.
/// Handles USER_PASSWORD_AUTH login and REFRESH_TOKEN_AUTH refresh.
/// </summary>
public class TwiistAuthTokenProvider(
    HttpClient httpClient,
    IConnectorTokenCache tokenCache,
    IConnectorServerResolver<TwiistConnectorConfiguration> serverResolver,
    ITenantAccessor tenantAccessor,
    ILogger<TwiistAuthTokenProvider> logger,
    IRetryDelayStrategy retryDelayStrategy,
    TimeProvider? timeProvider = null)
    : AuthTokenProviderBase<TwiistConnectorConfiguration>(
        httpClient, tokenCache, serverResolver, tenantAccessor, logger, retryDelayStrategy)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Cognito access tokens typically expire in 1 hour. Refresh 5 minutes early.
    /// </summary>
    protected override int TokenLifetimeBufferMinutes => 5;

    protected override async Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
        TwiistConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var maxRetries = LoginAttempts(config);

        // The cache has already dropped the expired session, so the token that outlives it is the stored secret.
        var refreshToken = config.RefreshToken;

        var accessToken = await ExecuteWithRetryAsync(
            async attempt =>
            {
                _logger.LogInformation(
                    "Authenticating with Twiist Cognito for account: {Username} (attempt {Attempt}/{MaxRetries})",
                    config.Username,
                    attempt + 1,
                    maxRetries);

                // Try refresh token first if we have one
                if (!string.IsNullOrEmpty(refreshToken))
                {
                    var refreshResult = await TryRefreshTokenAsync(refreshToken, cancellationToken);
                    if (refreshResult is { } refreshed)
                    {
                        if (!string.IsNullOrEmpty(refreshed.RefreshToken))
                            refreshToken = refreshed.RefreshToken;
                        return (refreshed.AccessToken, false);
                    }

                    _logger.LogInformation("Refresh token expired, falling back to password auth");
                    refreshToken = null;
                }

                // Fall back to password auth. A failed status leaves PostCognitoAsync as an exception,
                // so reaching here with no token means Cognito answered 2xx without one — a challenge
                // (new password, MFA) that a second identical request cannot clear.
                var (loginAccessToken, loginRefreshToken) = await LoginWithPasswordAsync(config, cancellationToken);
                if (loginAccessToken == null)
                    return (null, false);

                refreshToken = loginRefreshToken;

                return (loginAccessToken, false);
            },
            maxRetries,
            "Twiist Cognito authentication",
            cancellationToken);

        if (string.IsNullOrEmpty(accessToken))
            return (null, DateTime.MinValue, null);

        // Cognito tokens expire in ~1 hour
        var expiresAt = _timeProvider.GetUtcNow().UtcDateTime.AddHours(1);
        _logger.LogInformation(
            "Twiist Cognito authentication successful, token expires at {ExpiresAt}",
            expiresAt);

        var metadata = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(refreshToken))
            metadata["RefreshToken"] = refreshToken;

        return (accessToken, expiresAt, metadata.Count > 0 ? metadata : null);
    }

    private async Task<(string? AccessToken, string? RefreshToken)> LoginWithPasswordAsync(
        TwiistConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new
        {
            AuthFlow = "USER_PASSWORD_AUTH",
            AuthParameters = new
            {
                USERNAME = config.Username,
                PASSWORD = config.Password
            },
            ClientId = TwiistConstants.Cognito.ClientId
        });

        var result = await PostCognitoAsync(body, cancellationToken);
        if (result?.AuthenticationResult == null)
        {
            _logger.LogError(
                "Twiist Cognito login returned no tokens; challenge: {ChallengeName}",
                result?.ChallengeName ?? "none");
            return (null, null);
        }

        return (result.AuthenticationResult.AccessToken, result.AuthenticationResult.RefreshToken);
    }

    private async Task<(string AccessToken, string? RefreshToken)?> TryRefreshTokenAsync(string refreshToken, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new
        {
            AuthFlow = "REFRESH_TOKEN_AUTH",
            AuthParameters = new
            {
                REFRESH_TOKEN = refreshToken
            },
            ClientId = TwiistConstants.Cognito.ClientId
        });

        try
        {
            var result = await PostCognitoAsync(body, cancellationToken);
            return result?.AuthenticationResult is { AccessToken: { Length: > 0 } accessToken }
                ? (accessToken, result.AuthenticationResult.RefreshToken)
                : null;
        }
        catch (HttpRequestException ex) when (!ConnectorFaults.IsFinalRefusal(ex))
        {
            return null;
        }
    }

    /// <summary>
    ///     Cognito answers a wrong password or an unknown user with 400 and the reason in
    ///     <c>__type</c>, not with 401, so that answer is carried as 401 for the refusal to be
    ///     reported. <c>__type</c> may carry a namespace prefix ending in <c>#</c>.
    /// </summary>
    private static bool RejectsTheCredentials(HttpStatusCode status, string errorBody)
    {
        if (status != HttpStatusCode.BadRequest)
            return false;

        var type = ReadJsonString(errorBody, "__type");
        return type?[(type.LastIndexOf('#') + 1)..] is "NotAuthorizedException" or "UserNotFoundException";
    }

    private async Task<CognitoAuthResponse?> PostCognitoAsync(
        string jsonBody, CancellationToken cancellationToken)
    {
        var url = $"{TwiistConstants.Cognito.BaseUrl}{TwiistConstants.Cognito.PoolId}";

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(jsonBody, Encoding.UTF8, TwiistConstants.Cognito.ContentType);
        request.Headers.Add("X-Amz-Target", TwiistConstants.Cognito.AmzTarget);

        var response = await _httpClient.SendAsync(request, cancellationToken);

        // The status is carried on the exception so ExecuteWithRetryAsync decides whether another
        // attempt is worth making; a refresh caller treats every failure as a fallback to password auth.
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError(
                "Cognito authentication failed with HTTP {StatusCode}: {Error}",
                (int)response.StatusCode,
                errorBody);

            throw new HttpRequestException(
                $"Cognito auth failed: {response.StatusCode}",
                null,
                RejectsTheCredentials(response.StatusCode, errorBody)
                    ? HttpStatusCode.Unauthorized
                    : response.StatusCode);
        }

        return await JsonSerializer.DeserializeAsync<CognitoAuthResponse>(
            await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
    }
}
