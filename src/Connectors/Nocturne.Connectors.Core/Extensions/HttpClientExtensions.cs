using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Infrastructure.Outbound;
using Polly;

namespace Nocturne.Connectors.Core.Extensions;

/// <summary>
///     Extension methods for configuring HttpClient instances in connectors
/// </summary>
public static class HttpClientExtensions
{
    /// <summary>
    ///     Default User-Agent for Nocturne connectors
    /// </summary>
    private const string DefaultUserAgent = "Nocturne-Connect/1.0";

    /// <summary>
    ///     The longest answer a connector reads: a page of 1,000 device statuses with their predictions, at up to
    ///     100 KB each, is the longest real one.
    /// </summary>
    public const long DefaultMaxResponseBytes = 128 * 1024 * 1024;

    extension(IHttpClientBuilder builder)
    {
        /// <summary>
        ///     Generic connector client configuration with sensible defaults.
        ///     Use this for new connectors instead of creating connector-specific extensions.
        /// </summary>
        /// <param name="baseUrl">Base URL for the API (e.g., "api.example.com" or "https://api.example.com")</param>
        /// <param name="additionalHeaders">Optional additional headers to include in all requests</param>
        /// <param name="userAgent">Custom User-Agent string (defaults to "Nocturne-Connect/1.0")</param>
        /// <param name="timeout">Request timeout (defaults to 2 minutes)</param>
        /// <param name="connectTimeout">Connection timeout (defaults to 5 seconds)</param>
        /// <param name="addResilience">Whether to add resilience policies (retry, circuit breaker)</param>
        /// <param name="pacedByAddress">
        ///     Whether the syncs of all tenants at one address take turns (<see cref="SourcePace"/>). Off for a
        ///     source whose limits are those of an application or a user.
        /// </param>
        /// <param name="maxResponseBytes">The longest answer to read, after decompression</param>
        public IHttpClientBuilder ConfigureConnectorClient(
            string? baseUrl,
            Dictionary<string, string>? additionalHeaders = null,
            string? userAgent = null,
            TimeSpan? timeout = null,
            TimeSpan? connectTimeout = null,
            bool addResilience = false,
            bool pacedByAddress = true,
            long maxResponseBytes = DefaultMaxResponseBytes)
        {
            var effectiveTimeout = timeout ?? TimeSpan.FromMinutes(2);
            var effectiveConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(5);
            var effectiveUserAgent = userAgent ?? DefaultUserAgent;

            builder
                .ConfigureHttpClient(client =>
                {
                    if (baseUrl != null)
                        client.BaseAddress = BaseAddressFor(baseUrl, builder.Name);

                    client.DefaultRequestHeaders.Accept.Clear();
                    client.DefaultRequestHeaders.Accept.Add(
                        new MediaTypeWithQualityHeaderValue("application/json")
                    );
                    client.DefaultRequestHeaders.Add("User-Agent", effectiveUserAgent);
                    client.Timeout = effectiveTimeout;

                    // Add any additional headers
                    if (additionalHeaders == null) return;
                    foreach (var header in additionalHeaders)
                    {
                        client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
                    }
                })
                .ConfigurePrimaryHttpMessageHandler(() =>
                    new SocketsHttpHandler
                    {
                        // No Brotli. The runtime bundles google/brotli 1.1.0, whose decoder has an
                        // out-of-bounds write on crafted input (CVE-2026-111497). A member can point
                        // a tenant-URL connector at a server that serves such input.
                        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                        ConnectTimeout = effectiveConnectTimeout,
                        PooledConnectionLifetime = effectiveTimeout,
                        // The handler — and therefore an automatic CookieContainer — is shared by
                        // every tenant's requests through this named client, so provider session
                        // cookies from one tenant would override the manually-set Cookie headers
                        // of another. Connectors that need cookies manage them per-session
                        // themselves (see GlookoHttpHelper); isolated flows use OutboundHttpClient.
                        UseCookies = false,
                        // LinkLocalGuardHandler follows redirects itself so it can re-check each
                        // hop; see its remarks for why neither leaving them on nor refusing them
                        // outright works.
                        AllowAutoRedirect = false,
                        ConnectCallback =
                            new PinnedConnector(OutboundAddressPolicy.PublicUnlessPermitted).ConnectAsync
                    }
                );

            // Outermost, so it sees the address the connector asked and not each hop of a redirect.
            if (pacedByAddress)
            {
                builder.Services.TryAddSingleton(services => new SourcePace(services.GetRequiredService<TimeProvider>()));
                builder.AddHttpMessageHandler(services => new SourcePaceHandler(
                    services.GetRequiredService<SourcePace>(), services.GetRequiredService<TimeProvider>()));
            }

            // At the sink rather than at config-validation time, so a base URL already sitting in
            // the database is covered too.
            builder.Services.AddTransient<LinkLocalGuardHandler>();
            builder.AddHttpMessageHandler<LinkLocalGuardHandler>();
            builder.AddHttpMessageHandler(() => new HeaderValueGuardHandler());

            builder.Services.TryAddSingleton(TimeProvider.System);
            builder.Services.TryAddSingleton(services => new CachedAddressResolver(
                OutboundDestination.SystemResolver, services.GetRequiredService<TimeProvider>()));
            builder.Services.TryAddSingleton<IPrivateAddressRule, EveryPrivateAddress>();
            builder.Services.TryAddSingleton<ConnectorResponseCaptureStore>();
            builder.Services.TryAddTransient<ResponseCaptureHandler>();
            builder.AddHttpMessageHandler<ResponseCaptureHandler>();
            builder.AddHttpMessageHandler(() => new ResponseSizeHandler(maxResponseBytes));

            if (addResilience)
            {
                builder.ConfigureConnectorResilience();
            }

            return builder;
        }

        /// <summary>
        ///     Adds a Bearer Authorization header to all requests made by the HttpClient.
        /// </summary>
        public IHttpClientBuilder AddBearerAuthorization(string accessToken)
        {
            if (!string.IsNullOrEmpty(accessToken))
            {
                builder.ConfigureHttpClient(client =>
                {
                    client.DefaultRequestHeaders.Authorization =
                        new AuthenticationHeaderValue("Bearer", accessToken);
                });
            }

            return builder;
        }

        /// <summary>
        ///     Configures resilience settings optimized for connector services that make
        ///     multiple sequential API calls. Uses longer timeouts per-request (2 minutes)
        ///     and a longer total timeout (10 minutes) to accommodate sync operations.
        /// </summary>
        /// <remarks>
        ///     The standard Aspire resilience handler has a 30-second per-request timeout
        ///     which is too short for connectors that need to fetch data from multiple
        ///     endpoints sequentially (e.g., Glooko fetches glucose, treatments, food, etc.).
        ///     This configuration:
        ///     - 2 minute timeout per individual HTTP request (AttemptTimeout)
        ///     - 10 minute total timeout for all retries (TotalRequestTimeout)
        ///     - Retries a <see cref="RepeatableRequest"/> up to 3 times, or fewer when it carries a smaller attempt
        ///     budget, with exponential backoff for transient failures
        ///     - Circuit breaker to fail fast when the remote service is consistently failing
        /// </remarks>
        private IHttpClientBuilder ConfigureConnectorResilience(TimeSpan? attemptTimeout = null,
            TimeSpan? totalTimeout = null
        )
        {
            var perAttemptTimeout = attemptTimeout ?? TimeSpan.FromMinutes(2);
            var totalRequestTimeout = totalTimeout ?? TimeSpan.FromMinutes(10);

            builder.AddHttpMessageHandler(() => new RepeatableRequest.PassageRecorder());
            builder.AddResilienceHandler(
                "ConnectorResilience",
                resilienceBuilder =>
                {
                    // Add total request timeout (outermost - applies to all retries)
                    resilienceBuilder.AddTimeout(totalRequestTimeout);

                    // Add retry with exponential backoff for transient failures
                    resilienceBuilder.AddRetry(
                        new HttpRetryStrategyOptions
                        {
                            MaxRetryAttempts = 3,
                            Delay = TimeSpan.FromSeconds(2),
                            BackoffType = DelayBackoffType.Exponential,
                            UseJitter = true,
                            ShouldHandle = RepeatableRequest.ShouldRetry
                        }
                    );

                    // Add circuit breaker
                    resilienceBuilder.AddCircuitBreaker(
                        new HttpCircuitBreakerStrategyOptions
                        {
                            SamplingDuration = TimeSpan.FromSeconds(60),
                            FailureRatio = 0.5,
                            MinimumThroughput = 5,
                            BreakDuration = TimeSpan.FromSeconds(30),
                            ShouldHandle = args =>
                                ValueTask.FromResult(
                                    HttpClientResiliencePredicates.IsTransient(args.Outcome)
                                )
                        }
                    );

                    // Add per-attempt timeout (innermost - applies to each individual request)
                    resilienceBuilder.AddTimeout(perAttemptTimeout);
                }
            );

            return builder;
        }
    }

    /// <summary>
    ///     A base address whose path ends in a slash. Without one, resolving a relative request
    ///     against it drops the last path segment, so an instance hosted under a subpath would
    ///     lose that subpath.
    /// </summary>
    private static Uri BaseAddressFor(string baseUrl, string connectorName)
    {
        var resolved = new Uri(ConnectorUrl.ResolveBase(baseUrl, connectorName));

        return resolved.AbsolutePath.EndsWith('/')
            ? resolved
            : new UriBuilder(resolved) { Path = $"{resolved.AbsolutePath}/" }.Uri;
    }
}