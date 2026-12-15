using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.API.Models.Compatibility;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Contracts.Multitenancy;
using Polly;

namespace Nocturne.API.Services.Compatibility;

/// <summary>
/// Forwards cloned requests to the upstream Nightscout instance as part of the compatibility proxy.
/// </summary>
/// <seealso cref="RequestForwardingService"/>
public interface IRequestForwardingService
{
    /// <summary>
    /// Forwards a cloned request to the Nightscout instance.
    /// Returns <see langword="null"/> when the circuit breaker is open, avoiding unnecessary
    /// network calls while Nightscout is unavailable. A path that
    /// <see cref="CredentialPathRedactor.CarriesCredentialRoute"/> is not sent: the response carries
    /// <see cref="CredentialPathRedactor.CredentialRouteMessage"/>.
    /// </summary>
    Task<TargetResponse?> ForwardToNightscoutAsync(
        ClonedRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Forwards a manual test request to <paramref name="address"/> on the client that never retries.
    /// The circuit breaker and the configured <c>api-secret</c> belong to the configured Nightscout
    /// and are not used. A refused request has <see cref="TargetResponse.Refused"/> set.
    /// </summary>
    Task<TargetResponse> ForwardManualTestAsync(
        NightscoutAddress address,
        ClonedRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="IRequestForwardingService"/> implementation that mirrors requests to the
/// configured Nightscout URL for compatibility comparison.
/// </summary>
/// <remarks>
/// <para>
/// Nightscout API authentication is added via the SHA-1 hash of the <c>api-secret</c>
/// configuration value (matching the original Nightscout authentication scheme), only when the
/// incoming request carries no <c>api-secret</c> of its own: Nightscout reads one value, so the
/// caller's goes alone. An empty <c>api-secret</c> counts as none and is not forwarded.
/// </para>
/// <para>
/// The <c>NightscoutCircuitBreaker</c> is consulted before each request; when open, the method
/// returns <see langword="null"/> immediately. Successful responses call
/// <c>RecordSuccess()</c> and exceptions call <c>RecordFailure()</c> to update breaker state, which
/// is kept for the request's tenant and for proxy traffic only.
/// </para>
/// <para>
/// Error messages are filtered through <see cref="Configuration.CompatibilityProxyConfiguration"/>
/// redaction rules before being stored or forwarded, preventing Nightscout credentials from
/// leaking into logs or discrepancy reports.
/// </para>
/// </remarks>
/// <seealso cref="IRequestForwardingService"/>
public class RequestForwardingService : IRequestForwardingService
{
    private const string ApiSecretHeader = "api-secret";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptions<CompatibilityProxyConfiguration> _configuration;
    private readonly NightscoutConnectorConfiguration _nightscoutConfig;
    private readonly NightscoutCircuitBreaker _circuitBreaker;
    private readonly ITenantAccessor _tenant;
    private readonly ICorrelationService _correlationService;
    private readonly CredentialPathRedactor _pathRedactor;
    private readonly ILogger<RequestForwardingService> _logger;

    /// <summary>
    /// Initializes a new instance of the RequestForwardingService class
    /// </summary>
    public RequestForwardingService(
        IHttpClientFactory httpClientFactory,
        IOptions<CompatibilityProxyConfiguration> configuration,
        NightscoutConnectorConfiguration nightscoutConfig,
        NightscoutCircuitBreaker circuitBreaker,
        ITenantAccessor tenant,
        ICorrelationService correlationService,
        CredentialPathRedactor pathRedactor,
        ILogger<RequestForwardingService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _nightscoutConfig = nightscoutConfig;
        _circuitBreaker = circuitBreaker;
        _tenant = tenant;
        _correlationService = correlationService;
        _pathRedactor = pathRedactor;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<TargetResponse?> ForwardToNightscoutAsync(
        ClonedRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_circuitBreaker.IsOpen(_tenant.TenantId, NightscoutBreakerTraffic.CompatibilityProxy))
        {
            _logger.LogWarning(
                "Circuit breaker is open, skipping Nightscout forwarding for {Method} {Path}",
                LogText.Sanitize(request.Method),
                LogText.Sanitize(request.Path));
            return null;
        }

        var nightscoutUrl = _nightscoutConfig.Url;
        if (string.IsNullOrEmpty(nightscoutUrl))
        {
            _logger.LogWarning(
                "Nightscout URL not configured [CorrelationId: {CorrelationId}]",
                _correlationService.GetCurrentCorrelationId());
            return new TargetResponse { Target = "Nightscout", ErrorMessage = "Nightscout URL not configured" };
        }

        if (!NightscoutAddress.TryResolve(nightscoutUrl, out var address))
        {
            return new TargetResponse
            {
                Target = "Nightscout",
                ErrorMessage = NightscoutAddress.InvalidUrlMessage,
                StatusCode = 500,
            };
        }

        return await SendAsync(address, request, configured: true, cancellationToken);
    }

    /// <inheritdoc />
    public Task<TargetResponse> ForwardManualTestAsync(
        NightscoutAddress address,
        ClonedRequest request,
        CancellationToken cancellationToken = default) =>
        SendAsync(address, request, configured: false, cancellationToken);

    private async Task<TargetResponse> SendAsync(
        NightscoutAddress address,
        ClonedRequest request,
        bool configured,
        CancellationToken cancellationToken)
    {
        if (_pathRedactor.CarriesCredentialRoute(request.Path))
        {
            return new TargetResponse
            {
                Target = "Nightscout",
                ErrorMessage = CredentialPathRedactor.CredentialRouteMessage,
                Refused = true,
            };
        }

        var correlationId = _correlationService.GetCurrentCorrelationId();
        var stopwatch = Stopwatch.StartNew();
        var response = new TargetResponse { Target = "Nightscout" };
        var timeout = TimeSpan.Zero;

        try
        {
            var forwardedPath = CredentialPathRedactor.WithoutCredentialQuery(request.Path);
            if (!address.TryFor(forwardedPath, out var requestUri))
            {
                response.ErrorMessage = NightscoutAddress.OutsideBaseMessage;
                response.StatusCode = 500;
                response.Refused = true;
                return response;
            }

            using var httpClient = _httpClientFactory.CreateClient(
                configured ? "NightscoutClient" : CompatibilityProxyServiceExtensions.ManualTestHttpClientName);

            timeout = httpClient.Timeout;

            using var httpRequest = new HttpRequestMessage(
                new HttpMethod(request.Method),
                requestUri);
            httpRequest.ShowRedacted(address, forwardedPath, _pathRedactor);

            if (!string.IsNullOrEmpty(correlationId))
            {
                httpRequest.Headers.Add("X-Correlation-ID", correlationId);
            }

            if (configured && !CarriesApiSecret(request))
            {
                AddNightscoutAuth(httpRequest);
            }

            foreach (var header in request.Headers)
            {
                if (header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (IsApiSecret(header.Key) && !HasValue(header.Value))
                    continue;
                httpRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            if (request.Body?.Length > 0)
            {
                httpRequest.Content = new ByteArrayContent(request.Body);
                if (!string.IsNullOrEmpty(request.ContentType))
                {
                    httpRequest.Content.Headers.TryAddWithoutValidation(
                        "Content-Type",
                        request.ContentType);
                }
            }

            _logger.LogDebug(
                "Sending request to Nightscout {Origin}: {Method} {Path} [CorrelationId: {CorrelationId}]",
                address.Origin,
                LogText.Sanitize(request.Method),
                LogText.Sanitize(forwardedPath),
                correlationId);

            using var httpResponse = await httpClient.SendAsync(httpRequest, cancellationToken);

            response.StatusCode = (int)httpResponse.StatusCode;
            response.IsSuccess = httpResponse.IsSuccessStatusCode;
            response.ContentType = httpResponse.Content.Headers.ContentType?.ToString();
            response.Body = await httpResponse.Content.ReadAsByteArrayAsync(cancellationToken);

            foreach (var header in httpResponse.Headers)
            {
                response.Headers[header.Key] = header.Value.ToArray();
            }
            foreach (var header in httpResponse.Content.Headers)
            {
                response.Headers[header.Key] = header.Value.ToArray();
            }

            if (configured)
            {
                _circuitBreaker.RecordSuccess(_tenant.TenantId, NightscoutBreakerTraffic.CompatibilityProxy);
            }

            _logger.LogDebug(
                "Received response from Nightscout: {StatusCode} in {ResponseTime}ms [CorrelationId: {CorrelationId}]",
                response.StatusCode,
                stopwatch.ElapsedMilliseconds,
                correlationId);
        }
        catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            if (configured)
            {
                _circuitBreaker.RecordFailure(_tenant.TenantId, NightscoutBreakerTraffic.CompatibilityProxy);
            }
            _logger.LogWarning(
                "Request to Nightscout timed out after {Timeout}s [CorrelationId: {CorrelationId}]",
                timeout.TotalSeconds,
                correlationId);
            response.ErrorMessage = "Request timed out";
            response.StatusCode = 408;
        }
        catch (Exception ex) when (ex is HttpRequestException
            or OperationCanceledException
            or ExecutionRejectedException
            or IOException
            or InvalidOperationException
            or ArgumentException)
        {
            if (configured)
            {
                _circuitBreaker.RecordFailure(_tenant.TenantId, NightscoutBreakerTraffic.CompatibilityProxy);
            }
            _logger.LogError(
                ex,
                "Error forwarding request to Nightscout [CorrelationId: {CorrelationId}]",
                correlationId);
            response.ErrorMessage = FilterSensitiveErrorMessage(ex.Message);
            response.StatusCode = 500;
        }
        finally
        {
            response.ResponseTimeMs = stopwatch.ElapsedMilliseconds;
        }

        return response;
    }

    private static bool CarriesApiSecret(ClonedRequest request) =>
        request.Headers.Any(header => IsApiSecret(header.Key) && HasValue(header.Value));

    private static bool IsApiSecret(string headerName) =>
        string.Equals(headerName, ApiSecretHeader, StringComparison.OrdinalIgnoreCase);

    private static bool HasValue(string[] values) => values.Any(value => !string.IsNullOrEmpty(value));

    private void AddNightscoutAuth(HttpRequestMessage request)
    {
        var apiSecret = _nightscoutConfig.ApiSecret;
        if (string.IsNullOrEmpty(apiSecret))
            return;

        request.Headers.Add(ApiSecretHeader, ComputeSha1Hash(apiSecret));
        _logger.LogDebug("Added api-secret header to Nightscout request");
    }

    private static string ComputeSha1Hash(string input)
    {
        var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private string FilterSensitiveErrorMessage(string errorMessage)
    {
        var redactionSettings = _configuration.Value.Redaction;
        var filteredMessage = errorMessage;

        foreach (var sensitiveField in redactionSettings.GetAllSensitiveFields())
        {
            filteredMessage = filteredMessage.Replace(
                sensitiveField,
                redactionSettings.ReplacementText,
                StringComparison.OrdinalIgnoreCase);
        }

        return filteredMessage;
    }
}
