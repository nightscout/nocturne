using Nocturne.Infrastructure.Outbound;
using Nocturne.API.Multitenancy;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.NocturneRemote;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Connectors.NocturneRemote.Services;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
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
        await StopInactiveListenersAsync(_hubConnections, tenants, StopAndDisposeAsync);

        await StartListenersAsync(tenants, StartListenerForTenantAsync, cancellationToken);
    }

    private async Task StartListenerForTenantAsync(ActiveTenant tenant, CancellationToken cancellationToken)
    {
        // Reconnection is infinite, so anything short of Disconnected is still a live listener.
        await ListenerNeedsStartAsync(
            _hubConnections, tenant.Id, tenant.Slug,
            c => c.State != HubConnectionState.Disconnected, StopAndDisposeAsync);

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
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, cancellationToken))
        {
            Logger.LogWarning(
                ex,
                "Failed to load NocturneRemote config for tenant {TenantSlug}, skipping real-time listener",
                tenant.Slug);
            return;
        }

        // The connection goes on after this method, under the permit it was opened under.
        using var reach = PrivateAddressPermit.Enter(config.ApprovedOrigins);

        var baseUrl = config.Enabled && !string.IsNullOrWhiteSpace(config.Url)
            && !await IsHeldAsync(tenantScope.ServiceProvider, config, cancellationToken)
            ? ResolveListenerBaseUrl(config.Url, tenant.Slug)
            : null;
        var token = baseUrl is null ? null : ConfiguredOriginToken.For(new Uri(baseUrl), config.AccessToken);
        if (baseUrl is not null && token is null)
        {
            Logger.LogWarning(
                "The NocturneRemote access token for tenant {TenantSlug} cannot be sent in a header, skipping real-time listener",
                tenant.Slug);
        }

        var target = baseUrl is null || token is null
            ? null
            : ListenerTarget.Of(new Uri(baseUrl), config.AccessToken);
        if (await ListenerIsCurrentAsync(_hubConnections, tenant.Id, tenant.Slug, target, StopAndDisposeAsync)
            || token is null || target is null)
            return;

        var hubUrl = $"{baseUrl}/hubs/data";
        var tenantId = tenant.Id;

        var connection = new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                SendThroughConnectorClient(
                    options,
                    _serviceProvider.GetRequiredService<IHttpClientFactory>(),
                    _serviceProvider.GetRequiredService<IHttpMessageHandlerFactory>(),
                    token,
                    UpgradeTimeout,
                    Clock);
            })
            .WithAutomaticReconnect(new InfiniteRetryPolicy())
            .Build();

        foreach (var hubEvent in new[] { HubEvent.DataUpdate, HubEvent.Create, HubEvent.Update })
            connection.On<object>(EnumWireNames<HubEvent>.Of(hubEvent), _ => RequestImmediateSync(tenantId));

        using var deadline = new CancellationTokenSource(ConnectTimeout, Clock);
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var starting = connection.StartAsync(connect.Token);
        try
        {
            await starting.WaitAsync(connect.Token);
        }
        catch (Exception ex)
        {
            _ = DisposeOnceStartEndsAsync(connection, starting, tenant.Slug);
            if (!IsFailedConnect(ex, cancellationToken))
                throw;

            Logger.LogWarning(
                ex,
                "Failed to connect SignalR for tenant {TenantSlug} at {Url}, will rely on polling",
                tenant.Slug, ConnectorAddress.Shown(hubUrl));
            return;
        }

        if (!TrackListener(_hubConnections, tenantId, connection, target))
        {
            await StopAndDisposeAsync(connection);
            return;
        }

        Logger.LogInformation(
            "Started real-time listener for NocturneRemote tenant {TenantSlug}",
            tenant.Slug);
    }

    /// <summary>
    /// Disposes a connection that did not start in time, once its start has ended. The SignalR client does not take the
    /// token of a start to the requests it sends and ends a cancelled start with, so a remote that leaves one of them
    /// open would hold the caller well past the token.
    /// </summary>
    private async Task DisposeOnceStartEndsAsync(HubConnection connection, Task starting, string tenantSlug)
    {
        await starting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(
                ex, "Error disposing a SignalR connection that did not start for tenant {TenantSlug}", tenantSlug);
        }
    }

    /// <summary>
    /// How long a remote has to answer a WebSocket upgrade: half of the connect, so the other half is
    /// left for the transport the SignalR client tries next. The upgrade needs a limit of its own
    /// because the client puts none on it when it reconnects, and a reconnect that waits for ever still
    /// reads as a live listener.
    /// </summary>
    private TimeSpan UpgradeTimeout => ConnectTimeout / 2;

    /// <summary>
    /// Sends everything a connection opens through the
    /// <see cref="NocturneRemoteConnectorInstaller.RealtimeHttpClientName"/> connector client, as the
    /// connector's reads are sent through theirs (<see cref="ConnectorClientHandler"/>): the negotiate
    /// request, wherever the remote redirects it, the server-sent events and long polling transports,
    /// and each WebSocket. The SignalR client dials a WebSocket of its own with a bare
    /// <see cref="ClientWebSocket"/>, which <see cref="HttpConnectionOptions.HttpMessageHandlerFactory"/>
    /// does not reach, so the socket is opened here. A connection opens only through a connector
    /// client (<see cref="ConnectorClientHandler.Guarded"/>). Its requests and its sockets carry the
    /// site's stored token where <paramref name="token"/> gives it. A WebSocket opens within
    /// <paramref name="upgradeTimeout"/> or fails.
    /// </summary>
    internal static void SendThroughConnectorClient(
        HttpConnectionOptions options,
        IHttpClientFactory clients,
        IHttpMessageHandlerFactory handlers,
        ConfiguredOriginToken token,
        TimeSpan upgradeTimeout,
        TimeProvider clock)
    {
        options.HttpMessageHandlerFactory = _ => new ConnectionCookies(
            options.Cookies,
            new ConfiguredOriginAuthorization(
                token,
                ConnectorClientHandler.Guarded(handlers, NocturneRemoteConnectorInstaller.RealtimeHttpClientName)));
        options.WebSocketFactory = async (context, cancellationToken) =>
        {
            using var deadline = new CancellationTokenSource(upgradeTimeout, clock);
            using var upgrade = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            return await OpenWebSocketAsync(context, clients, handlers, token, upgrade.Token);
        };
    }

    /// <summary>
    /// A WebSocket connected through the connector client's handlers. Its handshake carries that
    /// client's default headers, then what the SignalR client puts on a socket of its own: the
    /// connection's headers, the access token of a negotiate redirect or else the stored one where
    /// <see cref="ConfiguredOriginToken"/> sends it, and the connection's cookies
    /// (<see cref="ConnectionCookies"/>).
    /// </summary>
    private static async ValueTask<WebSocket> OpenWebSocketAsync(
        WebSocketConnectionContext context,
        IHttpClientFactory clients,
        IHttpMessageHandlerFactory handlers,
        ConfiguredOriginToken token,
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
            else if (token.AuthorizationFor(context.Uri) is { } authorization)
            {
                socket.Options.SetRequestHeader("Authorization", authorization);
            }

            if (CookieHeader(cookies, context.Uri) is { } cookie)
                socket.Options.SetRequestHeader("Cookie", cookie);
            socket.Options.CollectHttpResponseDetails = true;

            await ConnectorClientHandler.ConnectAsync(socket, context.Uri, handler, cancellationToken);

            if (socket.HttpResponseHeaders is { } answered && answered.TryGetValue("Set-Cookie", out var set))
                Keep(cookies, context.Uri, set);
            socket.HttpResponseHeaders = null;

            connected = true;
            return new HubMessageLimitWebSocket(socket);
        }
        finally
        {
            if (!connected)
                socket.Dispose();
        }
    }

    /// <summary>
    /// The access token a site stored for its remote, as the <c>Authorization</c> header of a request
    /// to the origin the connector is configured with and of no other. It is held here and not in
    /// <see cref="HttpConnectionOptions.Headers"/>, which the SignalR client sends to each address a
    /// negotiate response names for the connection. Once a negotiate response supplies an access
    /// token the SignalR client sends that one, to the address it named and to each one after it,
    /// the configured origin among them, and the stored token is not added.
    /// </summary>
    /// <remarks>
    /// An origin is a scheme, a host and a port: <c>ws</c> reads as <c>http</c> and <c>wss</c> as
    /// <c>https</c>, a default port is the same written or not, and a host is compared in its ASCII
    /// form. The same host on the other scheme is another origin, so a request addressed there is
    /// given no token. A request's redirect from <c>http</c> on port 80 to <c>https</c> on port 443 of
    /// one host is followed beneath this, by <see cref="LinkLocalGuardHandler"/>, with the headers the
    /// request had. A socket's handshake is not such a request: that handler follows a redirect of a
    /// handshake from <c>ws</c> to <c>https</c> as a redirect to another origin.
    /// </remarks>
    internal sealed class ConfiguredOriginToken
    {
        private readonly (string Scheme, string Host, int Port) _origin;
        private readonly string _authorization;

        private ConfiguredOriginToken(Uri configured, string accessToken)
        {
            _origin = Origin(configured);
            _authorization = $"Bearer {accessToken}";
        }

        /// <summary>
        /// The token for the origin of <paramref name="configured"/>, or null when
        /// <paramref name="accessToken"/> is not one a header can carry (<see cref="ConnectorHeaderValue"/>).
        /// </summary>
        public static ConfiguredOriginToken? For(Uri configured, string accessToken) =>
            ConnectorHeaderValue.Carries(accessToken) ? new ConfiguredOriginToken(configured, accessToken) : null;

        /// <summary>The header of a request to <paramref name="address"/>, or null when that is another origin.</summary>
        public string? AuthorizationFor(Uri address) =>
            Origin(address) == _origin ? _authorization : null;

        private static (string Scheme, string Host, int Port) Origin(Uri address) => (
            address.Scheme == Uri.UriSchemeWs ? Uri.UriSchemeHttp
                : address.Scheme == Uri.UriSchemeWss ? Uri.UriSchemeHttps
                : address.Scheme,
            address.IdnHost,
            address.Port);
    }

    /// <summary>
    /// Puts the stored token on each request <see cref="ConfiguredOriginToken"/> gives it to, unless
    /// the SignalR client has put a negotiate redirect's access token there.
    /// </summary>
    private sealed class ConfiguredOriginAuthorization(ConfiguredOriginToken token, HttpMessageHandler inner)
        : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.Headers.NonValidated.Contains("Authorization")
                && token.AuthorizationFor(request.RequestUri!) is { } authorization)
            {
                request.Headers.TryAddWithoutValidation("Authorization", authorization);
            }

            return base.SendAsync(request, cancellationToken);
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
    /// header cannot carry (<see cref="ConnectorHeaderValue"/>). The container keeps a cookie with a
    /// control character or a character outside ASCII. A WebSocket's options refuse a header that holds the
    /// first, and the transport fails a request whose header holds the second, so one such cookie
    /// would cost the connection every other. The requests and the WebSocket send the same cookies.
    /// </summary>
    private static string? CookieHeader(CookieContainer cookies, Uri uri)
    {
        var carried = string.Join("; ", cookies.GetCookies(uri)
            .Select(cookie => cookie.ToString())
            .Where(cookie => ConnectorHeaderValue.Carries(cookie)));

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

    /// <summary>
    /// Stops and disposes <paramref name="connection"/>, waiting for the remote no longer than
    /// <see cref="ConnectorBackgroundService{TConfig}.ConnectTimeout"/>: on long polling the client asks the remote to end the connection,
    /// and one that does not answer would hold the caller. The stop then ends behind it.
    /// </summary>
    private Task StopAndDisposeAsync(HubConnection connection)
    {
        return EndAsync().WaitAsync(ConnectTimeout, Clock);

        async Task EndAsync()
        {
            try
            {
                await connection.StopAsync();
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// What a connect that did not complete throws: the transport, a negotiate or handshake the remote
    /// refused, or, when every offered transport failed, those wrapped in an <see cref="AggregateException"/>.
    /// A defect inside a transport start is wrapped the same way, so each inner exception, or the cause
    /// the client wraps it around, must be one.
    /// </summary>
    internal static bool IsFailedConnect(Exception ex, CancellationToken cancellationToken) =>
        ex is AggregateException aggregate
            ? aggregate.InnerExceptions.All(inner =>
                IsFailedConnect(inner, cancellationToken)
                || inner.InnerException is { } cause && IsFailedConnect(cause, cancellationToken))
            : ex is HttpRequestException
                or WebSocketException
                or InvalidDataException
                or InvalidOperationException
                or Microsoft.AspNetCore.SignalR.HubException
            || CallerCancellation.IsTimeout(ex, cancellationToken);

    /// <inheritdoc />
    public async Task StopRealtimeListenersAsync()
    {
        foreach (var (tenantId, connection) in _hubConnections)
        {
            try
            {
                await StopAndDisposeAsync(connection);
            }
            catch (Exception ex) when (ex is TimeoutException || IsFailedConnect(ex, CancellationToken.None))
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
