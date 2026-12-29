using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Models;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Tidepool.Services;

/// <summary>
///     Token provider for Tidepool authentication.
///     Uses HTTP Basic Auth to login, extracts session token from response header.
/// </summary>
public class TidepoolAuthTokenProvider(
    HttpClient httpClient,
    IConnectorTokenCache tokenCache,
    IConnectorServerResolver<TidepoolConnectorConfiguration> serverResolver,
    ITenantAccessor tenantAccessor,
    ILogger<TidepoolAuthTokenProvider> logger,
    IRetryDelayStrategy retryDelayStrategy,
    TimeProvider timeProvider)
    : AuthTokenProviderBase<TidepoolConnectorConfiguration>(
        httpClient, tokenCache, serverResolver, tenantAccessor, logger, retryDelayStrategy)
{
    private readonly TimeProvider _timeProvider = timeProvider;

    /// <summary>
    ///     A session is kept for 23 hours, an upper bound and not Tidepool's own lifetime: Tidepool
    ///     drops sessions far sooner (within about 20 minutes in production) and does not say when.
    ///     A refused session is replaced when a fetch meets it
    ///     (<see cref="TidepoolConnectorService.RefusesSession"/>), which costs one sign-in when it is
    ///     needed; a shorter guess would sign in on syncs whose session still works.
    /// </summary>
    protected override int TokenLifetimeBufferMinutes => 60;

    protected override string? PersonOf(TidepoolConnectorConfiguration config) => config.UserId?.Trim();

    protected override async Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
        TidepoolConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var maxRetries = LoginAttempts(config);
        string? authUserId = null;
        IReadOnlyList<string?> ownNames = [];

        var sessionToken = await ExecuteWithRetryAsync(
            async attempt =>
            {
                _logger.LogInformation(
                    "Authenticating with Tidepool for account: {Username} (attempt {Attempt}/{MaxRetries})",
                    config.Username,
                    attempt + 1,
                    maxRetries);

                var (token, account, shouldRetry) = await LoginAsync(config, cancellationToken);
                if (string.IsNullOrEmpty(token))
                    return (null, shouldRetry);

                authUserId = string.IsNullOrEmpty(account?.Userid) ? null : account.Userid;
                ownNames = [config.Username, account?.Username, .. account?.Emails ?? []];
                return (token, false);
            },
            maxRetries,
            "Tidepool authentication",
            cancellationToken
        );

        if (string.IsNullOrEmpty(sessionToken))
            return (null, DateTime.MinValue, null);

        var (resolvedUserId, understood) = TidepoolUserId.Resolve(config.UserId, authUserId, ownNames);
        if (!understood)
        {
            _logger.LogWarning("The configured Tidepool user id is not a Tidepool user id, so no data is read");
            RecordSignInRefused(ConnectorSyncReason.PatientNotFound);
            return (null, DateTime.MinValue, null);
        }

        var expiresAt = _timeProvider.GetUtcNow().UtcDateTime.AddHours(24);
        _logger.LogInformation(
            "Tidepool authentication successful for user {UserId}, session expires at {ExpiresAt}",
            resolvedUserId,
            expiresAt);

        var metadata = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(resolvedUserId))
            metadata["UserId"] = resolvedUserId;

        return (sessionToken, expiresAt, metadata.Count > 0 ? metadata : null);
    }

    /// <summary>
    ///     The reason in the 403 body of a sign-in whose password was right but whose email address the
    ///     person has not confirmed yet.
    /// </summary>
    private const string NotVerified = "The user hasn't verified this account yet";

    /// <summary>The reason in the 401 body of a sign-in whose password was right but whose account did not load.</summary>
    private const string ErrorFindingUser = "Error finding user";

    /// <remarks>
    ///     The answers are those of Tidepool's own server (tidepool-org/shoreline, <c>Login</c> in
    ///     <c>user/api.go</c>), each with <c>{ "code", "reason" }</c>: 400 without credentials, 401 for a
    ///     user name and password that match no account, 401 for <see cref="ErrorFindingUser"/>, 403 for
    ///     <see cref="NotVerified"/> and 500 for other faults. A fault of its identity server gets the
    ///     same 401 as a wrong password, so the two cannot be told apart. Any other 403 comes from
    ///     something in front of the server and says nothing about the credentials.
    /// </remarks>
    private async Task<(string? Token, TidepoolAuthResponse? Account, bool ShouldRetry)> LoginAsync(TidepoolConnectorConfiguration config, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            _serverResolver.BuildUrl(config, "/auth/login"));

        // Tidepool uses HTTP Basic Authentication
        var credentials = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes($"{config.Username}:{config.Password}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            // Honour the retryable verdict: a 401/400 (bad/missing credentials) is non-retryable, so
            // don't burn three attempts with multi-minute backoff — that blocks every other tenant of
            // this connector. Transient errors (5xx, 429) still return true and retry.
            var shouldRetry = await HandleErrorResponseAsync(response, "Tidepool authentication", cancellationToken);
            var reason = ReadJsonString(await response.Content.ReadAsStringAsync(cancellationToken), "reason");
            if (response.StatusCode == HttpStatusCode.Forbidden && reason == NotVerified)
                RecordLoginAnswer(ConnectorSyncReason.SignInAccountActionRequired);
            else if (reason == ErrorFindingUser)
                RecordLoginAnswer(credentialsRefused: false);
            return (null, null, shouldRetry);
        }

        // Session token is in the response header
        if (!response.Headers.TryGetValues(TidepoolConstants.Headers.SessionToken, out var tokenValues))
        {
            _logger.LogError("Tidepool authentication response missing {Header} header",
                TidepoolConstants.Headers.SessionToken);
            return (null, null, true);
        }

        var token = tokenValues.FirstOrDefault();
        if (string.IsNullOrEmpty(token))
        {
            _logger.LogError("Tidepool authentication returned empty session token");
            return (null, null, true);
        }

        // Extract user ID from response body
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var authResponse = JsonSerializer.Deserialize<TidepoolAuthResponse>(body, JsonDefaults.CaseInsensitive);

        if (string.IsNullOrEmpty(authResponse?.Userid))
            _logger.LogWarning("Tidepool authentication response did not contain a user ID");

        return (token, authResponse, false);
    }
}
