using Nocturne.Connectors.Core.Utilities;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     Abstract base class for authentication token providers.
///     Handles thread-safe, per-tenant token caching via <see cref="IConnectorTokenCache"/>.
///     Derived classes only need to implement the AcquireTokenAsync method.
/// </summary>
/// <typeparam name="TConfig">The connector-specific configuration type</typeparam>
public abstract class AuthTokenProviderBase<TConfig>(
    HttpClient httpClient,
    IConnectorTokenCache tokenCache,
    IConnectorServerResolver<TConfig> serverResolver,
    ITenantAccessor tenantAccessor,
    ILogger logger,
    IRetryDelayStrategy retryDelayStrategy)
    : IAuthTokenProvider, IDisposable
    where TConfig : BaseConnectorConfiguration
{
    protected readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    protected readonly IConnectorTokenCache _tokenCache = tokenCache ?? throw new ArgumentNullException(nameof(tokenCache));
    protected readonly IConnectorServerResolver<TConfig> _serverResolver = serverResolver ?? throw new ArgumentNullException(nameof(serverResolver));
    protected readonly ITenantAccessor _tenantAccessor = tenantAccessor ?? throw new ArgumentNullException(nameof(tenantAccessor));
    protected readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    ///     The delay between login attempts of <see cref="ExecuteWithRetryAsync{T}"/>, for a provider
    ///     that runs <see cref="ConnectorRetryLoop"/> itself.
    /// </summary>
    protected IRetryDelayStrategy RetryDelayStrategy { get; } =
        retryDelayStrategy ?? throw new ArgumentNullException(nameof(retryDelayStrategy));
    private bool _disposed;

    /// <summary>
    ///     Why a login ended without a token, when another attempt could not have changed it. Null
    ///     while a login has not failed that way, including one that merely ran out of attempts,
    ///     which <see cref="ExecuteWithRetryAsync{T}"/> also reports as a null token.
    /// </summary>
    private ConnectorSyncReason? _signInFailure;

    /// <summary>
    ///     The refusal the last answer judged in the current login attempt proved, or null when it
    ///     proved none; see <see cref="RecordLoginAnswer(ConnectorSyncReason)"/>.
    /// </summary>
    private ConnectorSyncReason? _attemptRefusal;

    /// <summary>
    ///     Whether any request sent by <see cref="SendSignInRequestAsync"/> in the current login attempt
    ///     ended in a transport failure or a retryable status that its client's retry handler had
    ///     already retried.
    /// </summary>
    private bool _attemptSpentByRetryHandler;

    /// <summary>Whether the current login attempt was answered with a 429 last.</summary>
    private bool _attemptLimited;

    /// <summary>
    ///     Default token lifetime buffer in minutes.
    ///     Tokens will be refreshed this many minutes before actual expiry to prevent edge cases.
    /// </summary>
    protected virtual int TokenLifetimeBufferMinutes => 5;

    protected virtual bool RethrowTokenAcquisitionExceptions => false;

    /// <summary>
    ///     The connector name used as the cache key prefix, taken from the configuration type's own
    ///     registration so a provider cannot key its tokens under a name no other component knows.
    /// </summary>
    protected virtual string ConnectorName => ConnectorRegistrationAttribute.NameFor(typeof(TConfig));

    /// <inheritdoc />
    public bool IsTokenExpired
    {
        get
        {
            if (!_tenantAccessor.IsResolved) return true;
            var cached = _tokenCache.GetAsync(ConnectorName, _tenantAccessor.TenantId).GetAwaiter().GetResult();
            return cached == null;
        }
    }

    /// <inheritdoc />
    public DateTime? TokenExpiresAt
    {
        get
        {
            if (!_tenantAccessor.IsResolved) return null;
            var cached = _tokenCache.GetAsync(ConnectorName, _tenantAccessor.TenantId).GetAwaiter().GetResult();
            return cached?.ExpiresAt;
        }
    }

    /// <inheritdoc />
    public Task<string?> GetValidTokenAsync(CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("Use the overload that accepts TConfig");
    }

    /// <summary>
    ///     Gets a valid authentication token for the current tenant, refreshing if expired.
    ///     This method is thread-safe with per-tenant locking via the token cache.
    /// </summary>
    public async Task<string?> GetValidTokenAsync(TConfig config, CancellationToken cancellationToken = default)
    {
        if (!_tenantAccessor.IsResolved)
            throw new InvalidOperationException("Connector token request requires a resolved tenant context");

        var tenantId = _tenantAccessor.TenantId;

        // Fast path: check cache
        if (await CachedForAsync(config, tenantId) is { } cached)
            return cached.Token;

        // Acquire per-tenant lock
        var tenantLock = await _tokenCache.GetLockAsync(ConnectorName, tenantId);
        await tenantLock.WaitAsync(cancellationToken);
        try
        {
            // Double-check after lock
            if (await CachedForAsync(config, tenantId) is { } renewed)
                return renewed.Token;

            // Left in the cache, a session of other settings would outlive a sign-in that now fails.
            _tokenCache.Invalidate(ConnectorName, tenantId);

            _logger.LogDebug("Token expired or missing, acquiring new token for {ProviderName}", GetType().Name);

            _signInFailure = null;
            _attemptLimited = false;
            _tokenCache.SetSignInFailure(ConnectorName, tenantId, null);
            var signIn = new ConnectorSignIn(config, PersonOf(config));
            var result = await AcquireTokenAsync(config, cancellationToken);

            if (result.Token != null)
            {
                var expiresAt = result.ExpiresAt.AddMinutes(-TokenLifetimeBufferMinutes);
                await _tokenCache.SetAsync(ConnectorName, tenantId,
                    new ConnectorSession(result.Token, expiresAt, result.Metadata, signIn));

                _logger.LogInformation(
                    "Successfully acquired token for {ProviderName}, expires at {ExpiresAt}",
                    GetType().Name, expiresAt);

                return result.Token;
            }

            if (_signInFailure is { } failure)
                _tokenCache.SetSignInFailure(ConnectorName, tenantId, failure);

            _logger.LogWarning("Failed to acquire token for {ProviderName}", GetType().Name);
            return null;
        }
        catch (OutboundRefusedException ex) when (ex.IsFinal && !RethrowTokenAcquisitionExceptions)
        {
            _logger.LogError("Token acquisition for {ProviderName} was not sent: {Reason}", GetType().Name, ex.Message);
            EndLoginOnRefusal(ex);
            _tokenCache.SetSignInFailure(ConnectorName, tenantId, SignInFailureReason);
            return null;
        }
        // A withdrawn run is not a failed sign-in, so its cancellation travels instead of becoming a null token.
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogError(ex, "Error acquiring token for {ProviderName}", GetType().Name);
            if (RethrowTokenAcquisitionExceptions)
                throw;
            return null;
        }
        finally
        {
            tenantLock.Release();
        }
    }

    /// <summary>
    ///     The settings that say whose data a session reads beside those it is signed in with, such as the
    ///     patient of an account that follows several. A cached session of another person is not used.
    /// </summary>
    protected internal virtual string? PersonOf(TConfig config) => PatientSetting?.GetValue(config)?.ToString()?.Trim();

    private static readonly PropertyInfo? PatientSetting = typeof(TConfig).GetProperties().FirstOrDefault(property =>
        property.GetCustomAttribute<ConnectorPropertyAttribute>()?.Key is ConnectorPropertyKey.PatientId);

    /// <summary>
    ///     The cached session when it is one of <paramref name="config"/>, which it then belongs to: a token
    ///     this run stores moves on the secrets of this run, not those of the run that signed in.
    /// </summary>
    private async Task<ConnectorSession?> CachedForAsync(TConfig config, Guid tenantId)
    {
        var cached = await _tokenCache.GetAsync(ConnectorName, tenantId);
        if (cached?.SignedInWith is null)
            return cached;
        if (!cached.SignedInWith.IsOf(config, PersonOf(config)))
            return null;

        await _tokenCache.SetAsync(ConnectorName, tenantId, cached with { SignedInWith = new ConnectorSignIn(config, PersonOf(config)) });
        return cached;
    }

    /// <summary>
    ///     Why the last <see cref="GetValidTokenAsync(TConfig, CancellationToken)"/> returned no
    ///     token, for the connector service to pass to its sync result.
    /// </summary>
    /// <remarks>
    ///     Unlike the cached sign-in failure, a login that ran out of attempts or threw is reported
    ///     here too, as <see cref="ConnectorSyncReason.SignInUnavailable"/>, or as
    ///     <see cref="ConnectorSyncReason.RateLimited"/> when a 429 ended it: that run did fail, and
    ///     only a refusal may send the tenant to their credentials. Read it only right after the null
    ///     token it explains.
    /// </remarks>
    public ConnectorSyncReason SignInFailureReason =>
        _signInFailure ?? (_attemptLimited ? ConnectorSyncReason.RateLimited : ConnectorSyncReason.SignInUnavailable);

    /// <summary>
    ///     Attempts a live authentication with the supplied configuration; see
    ///     <see cref="SignInUncachedAsync"/>.
    /// </summary>
    /// <param name="config">The configuration carrying the credentials to verify.</param>
    /// <param name="cancellationToken">Cancels the sign-in.</param>
    /// <returns>
    ///     Verified, or failed with the reason <see cref="SignInFailureReason"/> gives a sync that
    ///     failed the same way.
    /// </returns>
    public async Task<ConnectorCredentialVerificationResult> VerifyCredentialsAsync(
        TConfig config, CancellationToken cancellationToken = default)
    {
        var (token, refusal) = await SignInUncachedAsync(config, cancellationToken);
        return token is null
            ? ConnectorCredentialVerificationResult.Failed(refusal)
            : ConnectorCredentialVerificationResult.Verified();
    }

    /// <summary>
    ///     Signs in with the supplied configuration, bypassing the per-tenant token cache entirely: no
    ///     cached session is read, nothing is stored, and no tenant context is required. For credentials a
    ///     person submitted, where a cache hit would skip the provider and a cache write would overwrite
    ///     the tenant's live session.
    /// </summary>
    /// <returns>The token, or null and why there is none. The reason has no meaning beside a token.</returns>
    public async Task<(string? Token, ConnectorSyncReason Refusal)> SignInUncachedAsync(
        TConfig config, CancellationToken cancellationToken = default)
    {
        _signInFailure = null;
        _attemptLimited = false;
        try
        {
            var result = await AcquireTokenAsync(config, cancellationToken);
            return (string.IsNullOrEmpty(result.Token) ? null : result.Token, SignInFailureReason);
        }
        catch (OutboundRefusedException ex) when (ex.IsFinal)
        {
            _logger.LogWarning("Sign-in with submitted credentials for {ProviderName} was not sent: {Reason}", GetType().Name, ex.Message);
            EndLoginOnRefusal(ex);
            return (null, SignInFailureReason);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Sign-in with submitted credentials failed for {ProviderName}", GetType().Name);
            return (null, SignInFailureReason);
        }
    }

    /// <summary>
    ///     Returns the cached session for the current tenant, or null if not cached.
    ///     Used by connector services that need to read metadata (e.g. session cookies, user data).
    /// </summary>
    public async Task<ConnectorSession?> GetCachedSessionAsync()
    {
        if (!_tenantAccessor.IsResolved) return null;
        return await _tokenCache.GetAsync(ConnectorName, _tenantAccessor.TenantId);
    }

    /// <inheritdoc />
    public void InvalidateToken()
    {
        if (_tenantAccessor.IsResolved)
            _tokenCache.Invalidate(ConnectorName, _tenantAccessor.TenantId);
        _logger.LogDebug("Token invalidated for {ProviderName}", GetType().Name);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Acquires a new authentication token from the external service.
    ///     This method is called when the cached token is expired or missing.
    /// </summary>
    /// <returns>A tuple containing the token, its expiry time, and optional metadata</returns>
    protected abstract Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
        TConfig config, CancellationToken cancellationToken);

    /// <summary>
    ///     The number of login attempts a token acquisition makes.
    ///     <see cref="BaseConnectorConfiguration.MaxRetryAttempts"/> counts total attempts and
    ///     permits 0; authenticating at all needs one.
    /// </summary>
    protected static int LoginAttempts(TConfig config) => Math.Max(1, config.MaxRetryAttempts);

    /// <summary>
    ///     Records the refusal an answer the login got proved, for an attempt that then ends with a
    ///     null token and no retry. The last answer recorded in an attempt wins, so a rejected refresh
    ///     token followed by a password grant failing another way is not reported as a refused
    ///     password. <see cref="HandleErrorResponseAsync"/> records every status it sees; a provider
    ///     calls this itself for a status it handles inline, for a refusal the source answers in a
    ///     success body, or for a body that proves more than the status (a locked account).
    /// </summary>
    protected void RecordLoginAnswer(ConnectorSyncReason refusal) => _attemptRefusal = refusal;

    /// <summary>
    ///     Records whether an answer refused the credentials; one that did not proves nothing, and an
    ///     attempt ending on it is <see cref="ConnectorSyncReason.SignInUnavailable"/>.
    /// </summary>
    protected void RecordLoginAnswer(bool credentialsRefused) =>
        _attemptRefusal = credentialsRefused ? ConnectorSyncReason.SignInCredentialsRefused : null;

    /// <summary>Whether the last answer recorded in the current login attempt refused the credentials.</summary>
    protected bool AttemptRefusedCredentials => _attemptRefusal == ConnectorSyncReason.SignInCredentialsRefused;

    /// <summary>
    ///     Records a failed status: 401 is the only answer about the credentials themselves. A 403 also
    ///     comes from a firewall in front of a source, and no vendor is known to answer a wrong password
    ///     with it. Every other status says the source could not be signed in to, which is not the same
    ///     claim. A refusal stops the scheduled sign-ins (<see cref="ConnectorSignInHold"/>), so a doubtful
    ///     answer must not read as one.
    /// </summary>
    protected void RecordLoginAnswer(HttpStatusCode status) =>
        RecordLoginAnswer(status is HttpStatusCode.Unauthorized);

    /// <summary>
    ///     Records that the source refused the sign-in, for an acquisition that ends with a null token
    ///     without running <see cref="ExecuteWithRetryAsync{T}"/>, such as a revoked refresh token with
    ///     no password to fall back on, which only the tenant can clear.
    /// </summary>
    protected void RecordSignInRefused(ConnectorSyncReason refusal) => _signInFailure = refusal;

    /// <summary>
    ///     Ends the current login on a request that was not sent and would be refused again
    ///     (<see cref="OutboundRefusedException.IsFinal"/>).
    /// </summary>
    private void EndLoginOnRefusal(OutboundRefusedException refusal) => _signInFailure = ConnectorFaults.ReasonOf(refusal);

    /// <summary>
    ///     Attempts <paramref name="operation"/> under the shared connector retry loop; see
    ///     <see cref="ConnectorRetryLoop.RunAsync{T}"/> for the attempt-budget and delay contract.
    /// </summary>
    /// <remarks>
    ///     A sign-in has one retry mechanism per client. The client's retry handler owns transport
    ///     failures and retryable statuses; this loop signs in again only after a refusal it can act
    ///     on. A request sent through <see cref="SendSignInRequestAsync"/> on a client with a handler
    ///     is never attempted again here for a transport failure or a retryable status. A client with
    ///     no handler leaves transport retries to this loop.
    /// </remarks>
    /// <param name="operation">
    ///     Receives the 0-based attempt index and returns the token it acquired, or null plus whether
    ///     the failure is worth another attempt.
    /// </param>
    /// <param name="maxRetries">Total attempts, not retries on top of a first try; clamped to a floor of one.</param>
    /// <param name="operationName">Names the sign-in in log messages.</param>
    /// <param name="cancellationToken">Cancels the attempts and the delays between them.</param>
    protected async Task<T?> ExecuteWithRetryAsync<T>(
        Func<int, Task<(T? Result, bool ShouldRetry)>> operation,
        int maxRetries,
        string operationName,
        CancellationToken cancellationToken)
        where T : class
    {
        return await ConnectorRetryLoop.RunAsync<T>(
            async (attempt, _) =>
            {
                _attemptRefusal = null;
                _attemptLimited = false;
                _attemptSpentByRetryHandler = false;
                try
                {
                    var (result, shouldRetry) = await operation(attempt);
                    if (result != null)
                        return RetryStep<T>.Complete(result);

                    if (shouldRetry)
                        return RetryOrStop();

                    // The source answered with something no further attempt can change. Only an answer
                    // the provider recorded as a refusal says the credentials were the problem.
                    _signInFailure = _attemptRefusal ?? ConnectorSyncReason.SignInUnavailable;
                    return RetryStep<T>.Complete(default);
                }
                catch (OutboundRefusedException ex) when (ex.IsFinal)
                {
                    _logger.LogError(
                        "{OperationName} attempt {Attempt} was not sent: {Reason}",
                        operationName,
                        attempt + 1,
                        ex.Message);

                    EndLoginOnRefusal(ex);
                    return RetryStep<T>.Complete(default);
                }
                catch (HttpRequestException ex)
                {
                    // A status is the source's verdict on the request, so a rejected credential
                    // (401/403/400) must not be sent again. No status means no answer arrived at
                    // all — a transport failure, which another attempt can change.
                    var shouldRetry = ex.StatusCode is not { } status
                                      || HttpResponseExtensions.IsRetryableStatusCode(status);
                    _attemptLimited = ex.StatusCode is HttpStatusCode.TooManyRequests;

                    _logger.Log(
                        shouldRetry ? LogLevel.Warning : LogLevel.Error,
                        ex,
                        "HTTP error during {OperationName} attempt {Attempt}",
                        operationName,
                        attempt + 1);

                    if (shouldRetry)
                        return RetryOrStop();

                    RecordLoginAnswer(ex.StatusCode!.Value);
                    _signInFailure = _attemptRefusal ?? ConnectorSyncReason.SignInUnavailable;

                    return RetryStep<T>.Complete(default);
                }
                catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
                {
                    _logger.LogError(
                        ex,
                        "Unexpected error during {OperationName} attempt {Attempt}",
                        operationName,
                        attempt + 1);

                    return RetryStep<T>.Complete(default);
                }
            },
            RetryDelayStrategy,
            maxRetries,
            attempts =>
            {
                _logger.LogError("{OperationName} failed after {MaxRetries} attempts", operationName, attempts);
                return null;
            },
            cancellationToken);

        RetryStep<T> RetryOrStop()
        {
            if (!_attemptSpentByRetryHandler)
                return RetryStep<T>.RetryAfterDelay;

            _logger.LogError("{OperationName} failed after its retry handler stopped retrying", operationName);
            return RetryStep<T>.Complete(default);
        }
    }

    /// <summary>
    ///     Sends a request of a sign-in, marking it repeatable within the tenant's attempt budget so a
    ///     retry handler on <see cref="_httpClient"/> may send it again. Which mechanism retries the
    ///     sign-in is stated on <see cref="ExecuteWithRetryAsync{T}"/>.
    /// </summary>
    protected async Task<HttpResponseMessage> SendSignInRequestAsync(
        HttpRequestMessage request, TConfig config, CancellationToken cancellationToken)
    {
        request.MarkRepeatable(LoginAttempts(config));

        try
        {
            var response = await _httpClient.SendAsync(request, cancellationToken);
            _attemptSpentByRetryHandler |= RepeatableRequest.PassedRetryHandler(request) && response.IsRetryableError();
            return response;
        }
        catch (HttpRequestException ex) when (
            RepeatableRequest.PassedRetryHandler(request)
            && (ex.StatusCode is null || HttpResponseExtensions.IsRetryableStatusCode(ex.StatusCode)))
        {
            _attemptSpentByRetryHandler = true;
            throw;
        }
    }

    /// <summary>
    ///     Reads the error response body from a failed HTTP response, logs it with the appropriate
    ///     severity based on whether the error is retryable, and returns whether a retry is warranted.
    ///     This consolidates the common error handling pattern used across connector token providers.
    ///     The status is recorded through <see cref="RecordLoginAnswer(HttpStatusCode)"/>, so a 401
    ///     handled here is reported as refused credentials.
    /// </summary>
    /// <param name="response">The failed HTTP response (caller must verify !IsSuccessStatusCode before calling)</param>
    /// <param name="operationName">A human-readable name for the operation, used in log messages</param>
    /// <param name="cancellationToken">Cancels reading the body.</param>
    /// <returns>True if the error is retryable and the caller should retry; false otherwise</returns>
    protected async Task<bool> HandleErrorResponseAsync(
        HttpResponseMessage response,
        string operationName,
        CancellationToken cancellationToken)
    {
        RecordLoginAnswer(response.StatusCode);
        _attemptLimited = response.StatusCode is HttpStatusCode.TooManyRequests;
        var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsRetryableError())
        {
            _logger.LogWarning(
                "{OperationName} failed with retryable error: {StatusCode} - {Error}",
                operationName,
                response.StatusCode,
                errorContent);
            return true;
        }

        _logger.LogError(
            "{OperationName} failed with non-retryable error: {StatusCode} - {Error}",
            operationName,
            response.StatusCode,
            errorContent);
        return false;
    }

    /// <summary>
    ///     <see cref="HandleErrorResponseAsync"/> for an OAuth 2.0 token endpoint, which answers
    ///     rejected credentials with 400 <c>invalid_grant</c> (RFC 6749 section 5.2) rather than 401,
    ///     so that answer is recorded as a refusal too.
    /// </summary>
    protected async Task<bool> HandleOAuthErrorResponseAsync(
        HttpResponseMessage response,
        string operationName,
        CancellationToken cancellationToken)
    {
        var shouldRetry = await HandleErrorResponseAsync(response, operationName, cancellationToken);

        if (response.StatusCode == HttpStatusCode.BadRequest
            && ReadJsonString(await response.Content.ReadAsStringAsync(cancellationToken), "error") == "invalid_grant")
            RecordLoginAnswer(credentialsRefused: true);

        return shouldRetry;
    }

    /// <summary>
    ///     The string value of a top-level property of a JSON object body, or null when the body is
    ///     not such an object or lacks that string.
    /// </summary>
    public static string? ReadJsonString(string body, string propertyName)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(propertyName, out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    protected void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;
    }
}
