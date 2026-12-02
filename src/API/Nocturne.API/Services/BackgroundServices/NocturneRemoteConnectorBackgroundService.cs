using Nocturne.API.Multitenancy;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.NocturneRemote;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Connectors.NocturneRemote.Services;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Pulls data from a remote Nocturne V4 instance through <see cref="NocturneRemoteConnectorService"/>,
/// and connects to each tenant's Nocturne SignalR hub to sync at once when upstream data changes.
/// </summary>
public class NocturneRemoteConnectorBackgroundService
    : ConnectorBackgroundService<NocturneRemoteConnectorService, NocturneRemoteConnectorConfiguration>,
        IConnectorRealtimeListeners
{
    private readonly ConcurrentDictionary<Guid, HubConnection> _hubConnections = new();
    private readonly IServiceProvider _serviceProvider;
    private readonly ActiveTenantSnapshot _activeTenants;

    /// <param name="serviceProvider">Root provider each listener's configuration scope is opened from.</param>
    /// <param name="budget">The process-wide budget.</param>
    /// <param name="ledger">The job ledger.</param>
    /// <param name="activeTenants">The active tenants a listener is started for.</param>
    /// <param name="logger">Logger instance for this background service.</param>
    /// <param name="timeProvider">Clock the schedule is computed against.</param>
    /// <param name="nudge">Delivers configuration writes for this connector.</param>
    /// <param name="metrics">Connector sync instruments.</param>
    /// <param name="runGuard">Refuses a sync for a key another run already holds.</param>
    public NocturneRemoteConnectorBackgroundService(
        IServiceProvider serviceProvider,
        ConnectorSyncBudget budget,
        IJobLedger ledger,
        ActiveTenantSnapshot activeTenants,
        ILogger<NocturneRemoteConnectorBackgroundService> logger,
        TimeProvider timeProvider,
        ConnectorPollerNudge? nudge = null,
        ConnectorSyncMetrics? metrics = null,
        TenantRunGuard? runGuard = null
    )
        : base(budget, ledger, logger, timeProvider, nudge, metrics, runGuard)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _activeTenants = activeTenants ?? throw new ArgumentNullException(nameof(activeTenants));
    }

    /// <inheritdoc />
    public async Task StartRealtimeListenersAsync(CancellationToken cancellationToken)
    {
        var tenants = await _activeTenants.GetAsync(cancellationToken);

        foreach (var tenant in tenants)
        {
            try
            {
                // Reconnection is infinite, so anything short of Disconnected is still a live listener.
                if (!await ListenerNeedsStartAsync(
                        _hubConnections, tenant.Id, tenant.Slug,
                        c => c.State != HubConnectionState.Disconnected, StopAndDisposeAsync))
                    continue;

                await using var tenantScope = TenantJobScope.Open(
                    _serviceProvider,
                    new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, true, IsDemo: false),
                    AuditEndpoint);

                var loader = tenantScope.ServiceProvider
                    .GetRequiredService<IConnectorConfigurationLoader<NocturneRemoteConnectorConfiguration>>();

                NocturneRemoteConnectorConfiguration config;
                try
                {
                    config = await loader.LoadForTenantAsync(cancellationToken);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(
                        ex,
                        "Failed to load NocturneRemote config for tenant {TenantSlug}, skipping real-time listener",
                        tenant.Slug);
                    continue;
                }

                if (!config.Enabled || string.IsNullOrWhiteSpace(config.Url))
                    continue;

                if (ResolveListenerBaseUrl(config.Url, tenant.Slug) is not { } baseUrl)
                    continue;

                var hubUrl = $"{baseUrl}/hubs/data";
                var tenantId = tenant.Id;

                var connection = new HubConnectionBuilder()
                    .WithUrl(hubUrl, options =>
                    {
                        options.Headers.Add("Authorization", $"Bearer {config.AccessToken}");
                        SendThroughConnectorClient(
                            options,
                            _serviceProvider.GetRequiredService<IHttpClientFactory>(),
                            _serviceProvider.GetRequiredService<IHttpMessageHandlerFactory>());
                    })
                    .WithAutomaticReconnect(new InfiniteRetryPolicy())
                    .Build();

                foreach (var evt in new[] { "dataUpdate", "create", "update" })
                    connection.On<object>(evt, _ => RequestImmediateSync(tenantId));

                try
                {
                    await connection.StartAsync(cancellationToken);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(
                        ex,
                        "Failed to connect SignalR for tenant {TenantSlug} at {Url}, will rely on polling",
                        tenant.Slug, hubUrl);

                    await connection.DisposeAsync();
                    continue;
                }

                if (!_hubConnections.TryAdd(tenantId, connection))
                {
                    await StopAndDisposeAsync(connection);
                    continue;
                }

                Logger.LogInformation(
                    "Started real-time listener for NocturneRemote tenant {TenantSlug}",
                    tenant.Slug);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(
                    ex,
                    "Unexpected error starting real-time listener for tenant {TenantSlug}",
                    tenant.Slug);
            }
        }
    }

    /// <summary>
    /// Sends everything a connection opens through the
    /// <see cref="NocturneRemoteConnectorInstaller.RealtimeHttpClientName"/> connector client, as the
    /// connector's reads are sent through theirs (<see cref="ConnectorClientHandler"/>): the negotiate
    /// request, wherever the remote redirects it, the server-sent events and long polling transports,
    /// and each WebSocket. The SignalR client dials a WebSocket of its own with a bare
    /// <see cref="ClientWebSocket"/>, which <see cref="HttpConnectionOptions.HttpMessageHandlerFactory"/>
    /// does not reach, so the socket is opened here. A connection opens only through a connector
    /// client (<see cref="ConnectorClientHandler.Guarded"/>).
    /// </summary>
    internal static void SendThroughConnectorClient(
        HttpConnectionOptions options,
        IHttpClientFactory clients,
        IHttpMessageHandlerFactory handlers)
    {
        options.HttpMessageHandlerFactory = _ => new ConnectionCookies(
            options.Cookies,
            ConnectorClientHandler.Guarded(handlers, NocturneRemoteConnectorInstaller.RealtimeHttpClientName));
        options.WebSocketFactory = (context, cancellationToken) =>
            OpenWebSocketAsync(context, clients, handlers, cancellationToken);
    }

    /// <summary>
    /// A WebSocket connected through the connector client's handlers. Its handshake carries that
    /// client's default headers, then what the SignalR client puts on a socket of its own: the
    /// connection's headers, the access token of a negotiate redirect in place of the configured one,
    /// and the connection's cookies (<see cref="ConnectionCookies"/>).
    /// </summary>
    private static async ValueTask<WebSocket> OpenWebSocketAsync(
        WebSocketConnectionContext context,
        IHttpClientFactory clients,
        IHttpMessageHandlerFactory handlers,
        CancellationToken cancellationToken)
    {
        const string clientName = NocturneRemoteConnectorInstaller.RealtimeHttpClientName;

        var handler = ConnectorClientHandler.Guarded(handlers, clientName);
        var cookies = context.Options.Cookies;
        var socket = new ClientWebSocket();
        var connected = false;
        try
        {
            using (var client = clients.CreateClient(clientName))
                ConnectorClientHandler.CarryDefaultHeaders(socket.Options, client.DefaultRequestHeaders);

            socket.Options.SetRequestHeader("X-Requested-With", "XMLHttpRequest");
            foreach (var (name, value) in context.Options.Headers)
                socket.Options.SetRequestHeader(name, value);

            if (context.Options.AccessTokenProvider is { } accessTokens
                && await accessTokens() is { } accessToken
                && !string.IsNullOrWhiteSpace(accessToken))
            {
                socket.Options.SetRequestHeader("Authorization", $"Bearer {accessToken}");
            }

            if (CookieHeader(cookies, context.Uri) is { } cookie)
                socket.Options.SetRequestHeader("Cookie", cookie);
            socket.Options.CollectHttpResponseDetails = true;

            await ConnectorClientHandler.ConnectAsync(socket, context.Uri, handler, cancellationToken);

            if (socket.HttpResponseHeaders is { } answered && answered.TryGetValue("Set-Cookie", out var set))
                Keep(cookies, context.Uri, set);
            socket.HttpResponseHeaders = null;

            connected = true;
            return socket;
        }
        finally
        {
            if (!connected)
                socket.Dispose();
        }
    }

    /// <summary>
    /// Sends a connection's cookies with its requests and keeps the ones a response sets, in the
    /// container the SignalR client holds for that connection alone
    /// (<see cref="HttpConnectionOptions.Cookies"/>). A remote behind a load balancer that pins a client
    /// by cookie then sees the transport come from the client that negotiated. The connector client's
    /// own transport keeps no cookies, since every tenant's requests share it.
    /// </summary>
    /// <remarks>
    /// A redirect the connector client's handlers follow happens beneath this handler. A hop is sent
    /// the header made for the first address, or none when it leaves that origin, and what an
    /// intermediate hop sets is not kept.
    /// </remarks>
    private sealed class ConnectionCookies(CookieContainer cookies, HttpMessageHandler inner)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (CookieHeader(cookies, request.RequestUri!) is { } cookie)
                request.Headers.TryAddWithoutValidation("Cookie", cookie);

            var response = await base.SendAsync(request, cancellationToken);

            if (response.Headers.TryGetValues("Set-Cookie", out var set))
                Keep(cookies, response.RequestMessage?.RequestUri ?? request.RequestUri!, set);

            return response;
        }
    }

    /// <summary>
    /// The <c>Cookie</c> header a connection sends to <paramref name="uri"/>, or null when it has none:
    /// the cookies its container holds for the address, each as the container writes it, less any a
    /// header cannot carry. The container keeps a cookie with a control character or a character
    /// outside ASCII. A WebSocket's options refuse a header that holds the first, and the transport
    /// fails a request whose header holds the second, so one such cookie would cost the connection
    /// every other. The requests and the WebSocket send the same cookies.
    /// </summary>
    private static string? CookieHeader(CookieContainer cookies, Uri uri)
    {
        var carried = string.Join("; ", cookies.GetCookies(uri)
            .Select(cookie => cookie.ToString())
            .Where(cookie => !cookie.AsSpan().ContainsAnyExceptInRange(' ', '~')));

        return carried.Length > 0 ? carried : null;
    }

    /// <summary>Keeps each cookie <paramref name="uri"/> may set, as an <see cref="HttpClient"/>'s own jar does.</summary>
    private static void Keep(CookieContainer cookies, Uri uri, IEnumerable<string> setCookies)
    {
        foreach (var setCookie in setCookies)
        {
            try
            {
                cookies.SetCookies(uri, setCookie);
            }
            catch (CookieException)
            {
                // The container refuses it, for its domain or for an attribute it cannot read.
            }
        }
    }

    private static async Task StopAndDisposeAsync(HubConnection connection)
    {
        await connection.StopAsync();
        await connection.DisposeAsync();
    }

    /// <inheritdoc />
    public async Task StopRealtimeListenersAsync()
    {
        foreach (var (tenantId, connection) in _hubConnections)
        {
            try
            {
                await StopAndDisposeAsync(connection);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(
                    ex,
                    "Error disconnecting SignalR client for tenant {TenantId}",
                    tenantId);
            }
        }

        _hubConnections.Clear();

        Logger.LogInformation("Stopped all NocturneRemote real-time listeners");
    }

    private sealed class InfiniteRetryPolicy : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retryContext)
        {
            var delay = Math.Min(1000 * Math.Pow(2, retryContext.PreviousRetryCount), 30_000);
            return TimeSpan.FromMilliseconds(delay);
        }
    }
}
