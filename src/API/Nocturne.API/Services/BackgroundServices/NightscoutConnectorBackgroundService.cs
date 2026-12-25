using Nocturne.Connectors.Core.Services;
using Nocturne.API.Multitenancy;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Web;
using SocketIOClient;
using SocketIOClient.Common;
using SocketIOClient.Protocol.Http;
using SocketIOClient.Protocol.WebSocket;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Polls a legacy Nightscout instance through <see cref="NightscoutConnectorService"/>, enabling
/// migration or mirroring workflows, and connects to each tenant's Nightscout Socket.IO endpoint to
/// sync at once when upstream data changes.
/// </summary>
public class NightscoutConnectorBackgroundService
    : ConnectorBackgroundService<NightscoutConnectorService, NightscoutConnectorConfiguration>,
        IConnectorRealtimeListeners
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ActiveTenantSnapshot _activeTenants;

    private readonly ConcurrentDictionary<Guid, SocketIO> _socketClients = new();

    /// <summary>
    /// The clients this service stopped itself. SocketIOClient can report the end of such a connection as a
    /// transport error, which would otherwise read as one lost and be connected again.
    /// </summary>
    private readonly ConditionalWeakTable<SocketIO, object> _stopped = new();

    /// <summary>
    /// The address, and when, of each tenant's last failed WebSocket upgrade. Held in memory only: the
    /// address can carry a secret path or token, so it is never stored or logged.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, FailedUpgrade> _failedUpgrades = new();

    private sealed record FailedUpgrade(Uri Address, DateTimeOffset At);

    /// <summary>
    /// How long a site whose WebSocket upgrade failed is connected on polling without trying the
    /// upgrade again. A fixed proxy is found within a day, and a site that still refuses costs one
    /// failed attempt a day.
    /// </summary>
    internal static readonly TimeSpan UpgradeRetryPeriod = TimeSpan.FromDays(1);

    /// <summary>When each tenant's listener may connect again after failing.</summary>
    private readonly RealtimeReconnectBackoff _backoff;

    /// <summary>
    /// The tenants whose listener is being connected now, so a supervision pass and a reconnect after a
    /// lost connection never connect one tenant twice at once.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _connecting = new();

    /// <summary>
    /// The tenants whose lost connection is being retried on <see cref="RealtimeReconnectBackoff.QuickRetries"/>,
    /// which a supervision pass leaves to that series, and the series that retries it.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, ReconnectSeries> _reconnecting = new();

    /// <summary>Cancels the reconnects of lost connections that are still waiting, at shutdown.</summary>
    private CancellationTokenSource _reconnects = new();

    /// <summary>
    /// Per-tenant cap on establishing the initial Socket.IO connection. Tenants are connected
    /// concurrently and a failure falls back to polling, so this only bounds how long service
    /// startup waits on unreachable Nightscout instances.
    /// </summary>
    internal TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How many tenants' listeners connect at once.</summary>
    private const int ConcurrentConnects = 8;

    /// <param name="serviceProvider">Root provider each listener's configuration scope is opened from.</param>
    /// <param name="budget">The process-wide budget.</param>
    /// <param name="ledger">The job ledger.</param>
    /// <param name="activeTenants">The active tenants a listener is started for.</param>
    /// <param name="logger">Logger instance for this background service.</param>
    /// <param name="timeProvider">Clock the schedule is computed against.</param>
    /// <param name="nudge">Delivers configuration writes for this connector.</param>
    /// <param name="metrics">Connector sync instruments.</param>
    /// <param name="runGuard">Refuses a sync for a key another run already holds.</param>
    public NightscoutConnectorBackgroundService(
        IServiceProvider serviceProvider,
        ConnectorSyncBudget budget,
        IJobLedger ledger,
        ActiveTenantSnapshot activeTenants,
        ILogger<NightscoutConnectorBackgroundService> logger,
        TimeProvider timeProvider,
        ConnectorPollerNudge? nudge = null,
        ConnectorSyncMetrics? metrics = null,
        TenantRunGuard? runGuard = null
    )
        : base(budget, ledger, logger, timeProvider, nudge, metrics, runGuard)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _activeTenants = activeTenants ?? throw new ArgumentNullException(nameof(activeTenants));
        _backoff = new RealtimeReconnectBackoff(timeProvider);
    }

    /// <inheritdoc />
    public async Task StartRealtimeListenersAsync(CancellationToken cancellationToken)
    {
        var tenants = await _activeTenants.GetAsync(cancellationToken);
        await StopInactiveListenersAsync(_socketClients, tenants, DisconnectAndDisposeAsync);

        // Connect tenants concurrently: each tenant waits up to ConnectTimeout, so connecting them in
        // sequence would hold the supervision pass for the sum of every unreachable instance's timeout.
        await Parallel.ForEachAsync(
            tenants,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = ConcurrentConnects,
                CancellationToken = cancellationToken
            },
            async (tenant, ct) =>
            {
                try
                {
                    await StartListenerForTenantAsync(
                        new ListenerTenant(tenant.Id, tenant.Slug, tenant.DisplayName), series: null, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.LogWarning(
                        ex,
                        "Unexpected error starting real-time listener for tenant {TenantSlug}",
                        tenant.Slug);
                }
            });
    }

    /// <summary>What an attempt to start a tenant's listener came to.</summary>
    private enum ListenerStart
    {
        /// <summary>A listener is connected, or none is wanted, or another connect is under way.</summary>
        Settled,

        /// <summary>The connect failed.</summary>
        Failed,
    }

    /// <summary>
    /// Connects the tenant's listener unless one is connected with the stored settings or being
    /// connected, and stops one connected with other settings. A supervision pass
    /// honours the tenant's hold and records a failed connect in it; a connect of a
    /// <paramref name="series"/> does neither, as the series records its own outcome, and it waits for a
    /// connect under way, which can be the end of the one whose connection the series retries.
    /// </summary>
    private async Task<ListenerStart> StartListenerForTenantAsync(
        ListenerTenant listener, ReconnectSeries? series, CancellationToken cancellationToken)
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (!_connecting.TryAdd(listener.Id, ended))
        {
            if (series is null)
                return ListenerStart.Settled;
            if (_connecting.TryGetValue(listener.Id, out var underWay))
                await underWay.Task.WaitAsync(cancellationToken);
        }

        try
        {
            return await StartListenerCoreAsync(listener, series, cancellationToken);
        }
        finally
        {
            _connecting.TryRemove(listener.Id, out _);
            ended.SetResult();
        }
    }

    private async Task<ListenerStart> StartListenerCoreAsync(
        ListenerTenant listener, ReconnectSeries? series, CancellationToken cancellationToken)
    {
        var (tenantId, tenantSlug, displayName) = listener;
        if (series is null && _reconnecting.ContainsKey(tenantId))
            return ListenerStart.Settled;

        await ListenerNeedsStartAsync(
            _socketClients, tenantId, tenantSlug, c => c.Connected, DisconnectAndDisposeAsync);

        await using var tenantScope = TenantJobScope.Open(
            _serviceProvider,
            new TenantContext(tenantId, tenantSlug, displayName, true, IsDemo: false),
            AuditEndpoint);

        var loader = tenantScope.ServiceProvider
            .GetRequiredService<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();

        NightscoutConnectorConfiguration config;
        try
        {
            config = await loader.LoadForTenantAsync(cancellationToken);
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, cancellationToken))
        {
            Logger.LogWarning(
                ex,
                "Failed to load Nightscout config for tenant {TenantSlug}, skipping real-time listener",
                tenantSlug);
            return ListenerStart.Settled;
        }

        // A deployment may expose bounded REST reads through an adapter while the original
        // Nightscout origin still provides Socket.IO. Keep Url as the polling source and use the
        // optional real-time origin only for the listener. Existing configurations fall back to
        // Url unchanged. Both values may be bare hosts, so normalise through the same helper the
        // sync path uses rather than parsing them directly.
        var realtimeUrl = string.IsNullOrWhiteSpace(config.RealtimeUrl)
            ? config.Url
            : config.RealtimeUrl;

        var address = config.Enabled
            && !string.IsNullOrWhiteSpace(config.Url)
            && !await IsHeldAsync(tenantScope.ServiceProvider, config, cancellationToken)
            && ResolveListenerBaseUrl(realtimeUrl, tenantSlug) is { } resolvedUrl
                ? NightscoutAddress.Resolve(resolvedUrl)
                : null;
        var target = address is null ? null : ListenerTarget.Of(address, config.ApiSecret);

        if (await ListenerIsCurrentAsync(_socketClients, tenantId, tenantSlug, target, DisconnectAndDisposeAsync)
            || address is null || target is null)
            return ListenerStart.Settled;

        if (series is null && _backoff.HeldUntil(tenantId, target) is { } heldUntil)
        {
            Logger.LogDebug(
                "Not connecting Socket.IO for tenant {TenantSlug} before {NextAttempt}, as its last connect failed",
                tenantSlug, heldUntil);
            return ListenerStart.Settled;
        }

        // The listener dials the WebSocket transport, and polling only where the WebSocket fails and
        // polling connects, as behind a proxy that does not pass Upgrade on. Such a site stays on
        // polling until UpgradeRetryPeriod passes or its address changes. SocketIOClient's own upgrade
        // from polling is not used (see NewClient).
        SocketIO? client;
        if (UpgradeIsKnownToFail(tenantId, address))
        {
            Logger.LogDebug(
                "Connecting Socket.IO for tenant {TenantSlug} on polling, as its WebSocket upgrade failed before",
                tenantSlug);
            client = await ConnectOrLogAsync(TransportProtocol.Polling);
        }
        else
        {
            Exception? webSocketFailure;
            (client, webSocketFailure) = await ConnectListenerAsync(
                listener, address, target, config.ApiSecret, TransportProtocol.WebSocket, cancellationToken);
            if (client is not null)
            {
                _failedUpgrades.TryRemove(tenantId, out _);
            }
            else
            {
                Logger.LogDebug(
                    webSocketFailure,
                    "The Socket.IO WebSocket failed for tenant {TenantSlug}, trying polling",
                    tenantSlug);
                client = await ConnectOrLogAsync(TransportProtocol.Polling);
                if (client is not null)
                {
                    _failedUpgrades[tenantId] = new FailedUpgrade(address.BaseUri, Clock.GetUtcNow());
                    Logger.LogInformation(
                        webSocketFailure,
                        "The Socket.IO WebSocket upgrade failed for tenant {TenantSlug} at {Url}, listening on polling",
                        tenantSlug, address.Origin);
                }
            }
        }

        async Task<SocketIO?> ConnectOrLogAsync(TransportProtocol transport)
        {
            var (connected, failure) = await ConnectListenerAsync(
                listener, address, target, config.ApiSecret, transport, cancellationToken);
            if (connected is null)
            {
                Logger.LogWarning(
                    failure,
                    "Failed to connect Socket.IO for tenant {TenantSlug} at {Url}, will rely on polling",
                    tenantSlug, address.Origin);
            }

            return connected;
        }

        if (client is null)
        {
            if (series is null)
            {
                Logger.LogInformation(
                    "Not connecting Socket.IO for tenant {TenantSlug} again before {NextAttempt}",
                    tenantSlug, _backoff.Failed(tenantId, target));
            }

            return ListenerStart.Failed;
        }

        // The series ends before its client is one that can be lost: a loss reported while the series still
        // held the tenant would start no series of its own.
        if (series is not null)
            EndSeries(tenantId, series);

        if (!TrackListener(_socketClients, tenantId, client, target))
        {
            await DisconnectAndDisposeAsync(client);
            return ListenerStart.Settled;
        }

        // StopRealtimeListenersAsync cancels before it disposes the tracked clients, so a client added
        // after it read them is seen here and not left connected.
        if (cancellationToken.IsCancellationRequested)
        {
            _socketClients.TryRemove(new KeyValuePair<Guid, SocketIO>(tenantId, client));
            await DisconnectAndDisposeAsync(client);
            return ListenerStart.Settled;
        }

        Logger.LogInformation(
            "Started real-time listener for Nightscout tenant {TenantSlug}",
            tenantSlug);
        return ListenerStart.Settled;
    }

    private bool UpgradeIsKnownToFail(Guid tenantId, NightscoutAddress address) =>
        _failedUpgrades.TryGetValue(tenantId, out var failed)
        && failed.Address == address.BaseUri
        && Clock.GetUtcNow() - failed.At < UpgradeRetryPeriod;

    /// <summary>
    /// The tenant's listener connected on <paramref name="transport"/>, or null and what failed it.
    /// </summary>
    private async Task<(SocketIO? Client, Exception? Failure)> ConnectListenerAsync(
        ListenerTenant listener,
        NightscoutAddress address,
        ListenerTarget target,
        string? apiSecret,
        TransportProtocol transport,
        CancellationToken cancellationToken)
    {
        var (tenantId, tenantSlug, _) = listener;
        var client = NewClient(
            address,
            _serviceProvider.GetRequiredService<IHttpClientFactory>(),
            _serviceProvider.GetRequiredService<IHttpMessageHandlerFactory>(),
            transport);

        foreach (var evt in new[] { "dataUpdate", "create", "update" })
            client.On(evt, _ => { RequestImmediateSync(tenantId); return Task.CompletedTask; });

        // Nightscout sends data events only to a socket that has authorized with read access, and
        // forgets it on every reconnect. It answers authorize with a full dataUpdate, so each
        // (re)connect syncs once: the catch-up for whatever changed while the socket was down.
        var authorize = AuthorizeMessage(apiSecret, address.Token);
        // Stamped by whichever comes first: the library raises OnConnected in the background, which can
        // run after ConnectAsync has returned.
        long connectedAtTicks = 0;
        void StampConnected() => Interlocked.CompareExchange(ref connectedAtTicks, Clock.GetUtcNow().UtcTicks, 0);
        client.OnConnected += (_, _) =>
        {
            StampConnected();
            Observe(AuthorizeAsync(client, authorize, tenantSlug), tenantSlug);
        };
        client.OnDisconnected += (_, reason) =>
        {
            if (_stopped.TryGetValue(client, out _))
                return;

            var ticks = Volatile.Read(ref connectedAtTicks);
            ListenerLost(
                listener,
                target,
                ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero),
                reason);
        };

        try
        {
            using var deadline = new CancellationTokenSource(ConnectTimeout, Clock);
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

            await client.ConnectAsync(connectCts.Token);
            StampConnected();
            return (client, null);
        }
        catch (Exception ex)
        {
            client.Dispose();

            // The service is shutting down — let the caller unwind rather than reporting a failure.
            if (cancellationToken.IsCancellationRequested)
                throw;

            return (null, ex);
        }
    }

    /// <summary>
    /// Records a connection SocketIOClient lost, which it does not reconnect itself (see
    /// <see cref="NewClient"/>). One that had lasted is connected again on the
    /// <see cref="RealtimeReconnectBackoff.QuickRetries"/> schedule; one that had not counts as a failed
    /// connect, and the next supervision pass after its hold connects it.
    /// </summary>
    private void ListenerLost(ListenerTenant listener, ListenerTarget target, DateTimeOffset? connectedAt, string reason)
    {
        if (string.Equals(reason, DisconnectReason.IOClientDisconnect, StringComparison.Ordinal))
            return;

        if (_backoff.Lost(listener.Id, target, connectedAt) is { } nextAttempt)
        {
            Logger.LogWarning(
                "The Socket.IO listener for tenant {TenantSlug} lost its connection ({Reason}) soon after it connected; not connecting it again before {NextAttempt}, will rely on polling",
                listener.Slug, reason, nextAttempt);
            return;
        }

        CancellationToken stopping;
        try
        {
            stopping = Volatile.Read(ref _reconnects).Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var series = new ReconnectSeries();
        if (stopping.IsCancellationRequested || !_reconnecting.TryAdd(listener.Id, series))
            return;

        Logger.LogInformation(
            "The Socket.IO listener for tenant {TenantSlug} lost its connection ({Reason}); connecting it again",
            listener.Slug, reason);
        _ = ReconnectAsync(listener, target, series, stopping);
    }

    /// <summary>
    /// Connects a tenant whose lasting connection was lost after each wait of
    /// <see cref="RealtimeReconnectBackoff.QuickRetries"/> until a connect settles, and records one
    /// failed connect when none did. Stops when the tenant is no longer active.
    /// </summary>
    private async Task ReconnectAsync(
        ListenerTenant listener, ListenerTarget target, ReconnectSeries series, CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 0; attempt < RealtimeReconnectBackoff.QuickRetries.Length; attempt++)
            {
                var wait = _backoff.QuickRetryWait(attempt);
                var waiting = Task.Delay(wait, Clock, cancellationToken);
                Logger.LogDebug(
                    "Connecting the Socket.IO listener for tenant {TenantSlug} again in {Wait} (attempt {Attempt})",
                    listener.Slug, wait, attempt + 1);
                await waiting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (cancellationToken.IsCancellationRequested)
                    return;

                var tenants = await _activeTenants.GetAsync(cancellationToken);
                if (!tenants.Any(t => t.Id == listener.Id))
                    return;

                if (await StartListenerForTenantAsync(listener, series, cancellationToken) == ListenerStart.Settled)
                    return;
            }

            Logger.LogInformation(
                "Not connecting Socket.IO for tenant {TenantSlug} again before {NextAttempt}",
                listener.Slug, _backoff.Failed(listener.Id, target));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(
                ex,
                "Unexpected error starting real-time listener for tenant {TenantSlug}",
                listener.Slug);
        }
        finally
        {
            EndSeries(listener.Id, series);
        }
    }

    /// <summary>Ends <paramref name="series"/>, and leaves a later one the tenant already has.</summary>
    private void EndSeries(Guid tenantId, ReconnectSeries series) =>
        _reconnecting.TryRemove(new KeyValuePair<Guid, ReconnectSeries>(tenantId, series));

    /// <summary>The retries of one lost connection, told apart from the tenant's next by reference.</summary>
    private sealed class ReconnectSeries;

    private sealed record ListenerTenant(Guid Id, string Slug, string DisplayName);

    /// <summary>
    /// A client for the Socket.IO endpoint of <paramref name="address"/>. The client reads a URL's
    /// path as a Socket.IO namespace, so a site under a sub-path is reached by its origin and the
    /// endpoint path instead. The URL's query goes with the handshake, as it goes with every read.
    /// Its polling transport sends through the
    /// <see cref="NightscoutConnectorInstaller.RealtimeHttpClientName"/> connector client, which keeps
    /// the site's path out of telemetry, in place of the <see cref="HttpClient"/> the library would
    /// build itself, and fails a polling answer that is not a success (<see cref="EngineIoPollingHttpClient"/>).
    /// Its WebSocket goes through that client's handlers with its default headers
    /// (<see cref="ConnectorClientWebSocket"/>).
    /// The client does not reconnect itself: it would dial again at once, with no wait of its own past a
    /// few seconds, so a site that accepts the handshake and then drops the session would be dialled in
    /// a loop. A lost connection is reconnected by this service under <see cref="RealtimeReconnectBackoff"/>.
    /// It connects only through a connector client (<see cref="ConnectorClientHandler.Guarded"/>):
    /// with any other under that name, the connect fails before a request leaves.
    /// It connects on <paramref name="transport"/> alone and does not upgrade: the library's upgrade
    /// from polling to a WebSocket races its own connect, which can then keep the polling session it
    /// left as the one it sends on and give the WebSocket's loss to no handler, so a WebSocket that
    /// drops is never reported and the client reads as connected.
    /// </summary>
    internal static SocketIO NewClient(
        NightscoutAddress address,
        IHttpClientFactory clients,
        IHttpMessageHandlerFactory handlers,
        TransportProtocol transport = TransportProtocol.WebSocket)
    {
        var options = new SocketIOOptions
        {
            Path = address.SocketIoPath,
            Transport = transport,
            AutoUpgrade = false,
            Reconnection = false,
        };
        if (address.Query is { } query)
            options.Query = HandshakeQuery(query);

        return new SocketIO(
            new Uri(address.Origin),
            options,
            services =>
            {
                services.AddSingleton(_ => ConnectorClientHandler.GuardedClient(
                    clients, handlers, NightscoutConnectorInstaller.RealtimeHttpClientName));
                services.AddSingleton<IHttpClient>(provider =>
                    new EngineIoPollingHttpClient(provider.GetRequiredService<HttpClient>()));
                services.AddScoped<IWebSocketClient>(provider => new ConnectorClientWebSocket(
                    handlers,
                    NightscoutConnectorInstaller.RealtimeHttpClientName,
                    provider.GetRequiredService<HttpClient>().DefaultRequestHeaders));
            });
    }

    /// <summary>
    /// <paramref name="query"/> as SocketIOClient takes it. The client ignores a query on the URL it
    /// is given and form-encodes each value of <see cref="SocketIOOptions.Query"/> (a space as
    /// <c>+</c>, a <c>+</c> as <c>%2B</c>), so each value is form-decoded here and the handshake
    /// carries the bytes the reads send, up to the case of a percent escape. A key given twice is
    /// the one shape it cannot carry: the client joins its values with a comma.
    /// </summary>
    internal static NameValueCollection HandshakeQuery(string query) => HttpUtility.ParseQueryString(query);

    /// <summary>
    /// The <c>authorize</c> message Nightscout's own web client sends: the SHA-1 of the API secret
    /// and the access token, each only when there is one. With neither, Nightscout gives the
    /// socket its default role, which reads on a site that is readable without a secret.
    /// </summary>
    internal static Dictionary<string, object> AuthorizeMessage(string? apiSecret, string? token)
    {
        var message = new Dictionary<string, object> { ["client"] = "web", ["history"] = 1 };
        if (NightscoutConnectorService.ApiSecretHeaderValue(apiSecret) is { } secret)
            message["secret"] = secret;
        if (!string.IsNullOrEmpty(token))
            message["token"] = token;
        return message;
    }

    private async Task AuthorizeAsync(SocketIO client, Dictionary<string, object> message, string tenantSlug)
    {
        try
        {
            await client.EmitAsync("authorize", [message]);
        }
        catch (Exception ex) when (ex is SocketIOClient.Exceptions.ConnectionException
                                       or SocketIOClient.Session.ConnectionFailedException
                                       or InvalidOperationException or ObjectDisposedException or IOException
                                       or HttpRequestException or WebSocketException or TimeoutException
                                       or OperationCanceledException)
        {
            Logger.LogWarning(
                ex,
                "Could not authorize the Socket.IO listener for tenant {TenantSlug}, will rely on polling",
                tenantSlug);
        }
    }

    /// <summary>
    /// Logs a fault of <paramref name="authorizing"/> that <see cref="AuthorizeAsync"/> did not
    /// expect. It runs from an event handler that nothing awaits, so the fault is observed here.
    /// </summary>
    private void Observe(Task authorizing, string tenantSlug) =>
        authorizing.ContinueWith(
            faulted => Logger.LogWarning(
                faulted.Exception,
                "Authorizing the Socket.IO listener for tenant {TenantSlug} failed, will rely on polling",
                tenantSlug),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>
    /// Disposes <paramref name="client"/>, telling the site first only while it is connected: a client
    /// that lost its connection would post the disconnect to a session the site has dropped. The site gets
    /// <see cref="ConnectTimeout"/> to answer: the client waits for its Close frame, and one that sends
    /// anything but that would hold the supervision pass of every tenant.
    /// </summary>
    private async Task DisconnectAndDisposeAsync(SocketIO client)
    {
        _stopped.TryAdd(client, client);
        try
        {
            if (client.Connected)
            {
                using var deadline = new CancellationTokenSource(ConnectTimeout, Clock);
                await client.DisconnectAsync(deadline.Token);
            }
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <inheritdoc />
    public async Task StopRealtimeListenersAsync()
    {
        // Cancelled before the clients are disconnected and replaced only after, so a connection lost
        // while they are is not retried, and a retry that connects meanwhile disposes its own client.
        using var stopped = _reconnects;
        await stopped.CancelAsync();

        foreach (var (tenantId, client) in _socketClients)
        {
            try
            {
                await DisconnectAndDisposeAsync(client);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(
                    ex,
                    "Error disconnecting Socket.IO client for tenant {TenantId}",
                    tenantId);
            }
        }

        _socketClients.Clear();
        _reconnects = new CancellationTokenSource();

        Logger.LogInformation("Stopped all Nightscout real-time listeners");
    }
}
