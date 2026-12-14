using Nocturne.API.Models.Relay;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// Keeps this instance's side of the relay going: polls a connect that waits for approval, keeps a
/// valid entitlement token, and holds the one socket, reconnecting with backoff.
/// </summary>
/// <remarks>
/// Only the process that holds the socket lease does any of it, so replicas neither push each
/// other's socket off the relay nor poll one code twice. What each close code means is in
/// <see cref="RelayProtocol.CloseCodes"/>. The socket opens only with a current token whose state
/// is not ended: after a close for an ended entitlement (4403) it waits for a token issued later
/// that says otherwise, and after the relay refused the key (4401) it waits for an admin to connect
/// again.
/// </remarks>
public sealed class RelayWorker(
    IRelayRegistrationStore store,
    RelayConnector connector,
    RelayEntitlements entitlements,
    RelayClient client,
    IRelaySocketConnector sockets,
    RelayConnectionState state,
    RelayWakeup wakeup,
    TimeProvider time,
    ILogger<RelayWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan RefreshRetry = TimeSpan.FromMinutes(5);

    /// <summary>A session that lasted this long resets the backoff.</summary>
    internal static readonly TimeSpan StableSession = TimeSpan.FromSeconds(60);

    /// <summary>How many replaced sockets in a row are logged as another process holding this instance's key.</summary>
    internal const int ReplacedAlarm = 3;

    /// <summary>
    /// How long after a relay restart (1012) a refused proof counts as the relay's fresh start, not
    /// as this key being refused: the relay refuses a proof dated before it started, which a clock a
    /// little behind can still send.
    /// </summary>
    internal static readonly TimeSpan RestartProofGrace = TimeSpan.FromMinutes(2);

    /// <summary>How soon a refresh refused in <see cref="RestartProofGrace"/> is tried again.</summary>
    internal static readonly TimeSpan RestartRefreshRetry = TimeSpan.FromSeconds(10);

    private readonly Guid _holder = Guid.CreateVersion7();

    private Session? _session;
    private DateTimeOffset _nextConnectAt = DateTimeOffset.MinValue;
    private int _failures;
    private int _replacedInARow;
    private DateTimeOffset _nextRefreshAt = DateTimeOffset.MinValue;
    private int _refreshFailures;

    /// <summary>Whether the handshake was already retried with a fresh token after a 401.</summary>
    private bool _handshakeRetried;

    /// <summary>The issue time of the token in force when the relay closed the socket as ended.</summary>
    private DateTimeOffset? _endedAsOf;

    /// <summary>When the relay last closed the socket for a restart.</summary>
    private DateTimeOffset? _restartedAt;

    internal Func<double> Jitter { get; set; } = Random.Shared.NextDouble;

    /// <summary>The running session, for tests.</summary>
    internal Task<int?>? SessionTask => _session?.Task;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(stoppingToken);
                }
                catch (Exception ex) when (CallerCancellation.IsNot(ex, stoppingToken))
                {
                    logger.LogError(ex, "Error keeping the relay connection");
                }

                await wakeup.WaitAsync(TickInterval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await StopSessionAsync();
            try
            {
                await store.ReleaseSocketAsync(_holder, CancellationToken.None);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, CancellationToken.None))
            {
                logger.LogWarning(ex, "Could not release the relay socket lease");
            }
        }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        await SettleEndedSessionAsync(ct);

        var registration = await store.ReadAsync(ct);
        if (registration == RelayRegistration.None)
        {
            await StopSessionAsync();
            state.Held(false);
            return;
        }

        var now = time.GetUtcNow();
        if (!await store.TryHoldSocketAsync(_holder, now, now + LeaseDuration, ct))
        {
            await StopSessionAsync();
            state.Held(false);
            return;
        }

        state.Held(true);

        if (registration.Pending is { } pending && now >= pending.NextPollAt)
        {
            await connector.PollAsync(pending, ct);
            registration = await store.ReadAsync(ct);
        }

        if (registration is not { IsConnected: true, Key: { } key } || registration.Problem == RelayProblem.KeyRefused)
        {
            await StopSessionAsync();
            return;
        }

        var entitlement = entitlements.Stored(registration);
        if ((NeedsRefresh(registration, entitlement, now) || _endedAsOf is not null) && now >= _nextRefreshAt)
        {
            var (outcome, retryAfter) = await entitlements.RefreshAsync(registration, ct);
            if (outcome == RelayRefreshOutcome.KeyRefused)
            {
                await StopSessionAsync();
                return;
            }

            if (outcome == RelayRefreshOutcome.Refreshed)
            {
                _refreshFailures = 0;
                _nextRefreshAt = now + RelayProtocol.EntitlementRefresh;
            }
            else if (InRestartGrace(now))
            {
                _nextRefreshAt = now + RestartRefreshRetry;
            }
            else
            {
                _refreshFailures++;
                var backoff = TimeSpan.FromTicks(Math.Min(
                    RefreshRetry.Ticks * (1L << Math.Min(_refreshFailures - 1, 4)),
                    RelayProtocol.EntitlementRefresh.Ticks));
                _nextRefreshAt = now + (retryAfter is { } r && r > backoff ? r : backoff);
            }

            registration = await store.ReadAsync(ct);
            entitlement = entitlements.Stored(registration);
        }

        if (entitlement is null || !entitlement.IsCurrent(now) || entitlement.StateAt(now) == RelayEntitlementState.Ended)
        {
            await StopSessionAsync();
            return;
        }

        if (_endedAsOf is { } endedAsOf)
        {
            if (entitlement.IssuedAt <= endedAsOf)
            {
                await StopSessionAsync();
                return;
            }

            _endedAsOf = null;
        }

        if (_session is { } running)
        {
            if (running.Thumbprint == key.Thumbprint)
                return;

            // The key was swapped (a reconnect was approved): the old socket goes, the new key connects.
            await StopSessionAsync();
            _nextConnectAt = now;
        }

        if (now < _nextConnectAt)
            return;

        await OpenSessionAsync(registration, key, entitlement, ct);
    }

    private bool InRestartGrace(DateTimeOffset now) => _restartedAt is { } at && now - at < RestartProofGrace;

    private static bool NeedsRefresh(RelayRegistration registration, RelayEntitlement? entitlement, DateTimeOffset now) =>
        entitlement is null
        || !entitlement.IsCurrent(now)
        || registration.EntitlementFetchedAt is not { } fetchedAt
        || now - fetchedAt >= RelayProtocol.EntitlementRefresh;

    private async Task OpenSessionAsync(RelayRegistration registration, RelayKey key, RelayEntitlement entitlement, CancellationToken ct)
    {
        var (uri, headers) = client.SocketHandshake(key, entitlement.Token);
        System.Net.WebSockets.WebSocket socket;
        try
        {
            socket = await sockets.ConnectAsync(uri, headers, ct);
        }
        catch (RelayHandshakeRefusedException ex) when (ex.Status == System.Net.HttpStatusCode.Unauthorized)
        {
            // The handshake's body is not readable here, so a 401 may be invalid_token or unknown_key.
            // The entitlement fetch tells them apart: it marks a refused key, and otherwise brings a
            // fresh token to retry with once.
            logger.LogWarning("The relay refused the socket handshake with 401");
            if (InRestartGrace(time.GetUtcNow()) || _handshakeRetried)
            {
                ScheduleReconnect(null);
                return;
            }

            _handshakeRetried = true;
            var (outcome, _) = await entitlements.RefreshAsync(registration, ct);
            if (outcome == RelayRefreshOutcome.Refreshed)
                _nextConnectAt = time.GetUtcNow();
            else if (outcome == RelayRefreshOutcome.Failed)
                ScheduleReconnect(null);
            return;
        }
        catch (RelayHandshakeRefusedException ex)
        {
            logger.LogWarning("The relay refused the socket handshake with {Status}", (int)ex.Status);
            await ActOnCloseAsync(
                ex.Status == System.Net.HttpStatusCode.Forbidden ? RelayProtocol.CloseCodes.EntitlementEnded : null,
                key.Thumbprint, entitlement, lasted: TimeSpan.Zero, ct);
            return;
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or HttpRequestException
                                       or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not open the relay socket");
            ScheduleReconnect(RelayProtocol.CloseCodes.Idle);
            return;
        }

        var cts = new CancellationTokenSource();
        var session = new RelaySocketSession(
            socket,
            state,
            async (token, token2) => await OnEntitlementAsync(token, token2),
            async c => await store.TryHoldSocketAsync(_holder, time.GetUtcNow(), time.GetUtcNow() + LeaseDuration, c),
            time,
            logger);

        _handshakeRetried = false;
        _restartedAt = null;
        logger.LogInformation("Opened the relay socket");
        var task = RunSessionAsync(session, socket, cts.Token);
        _session = new Session(task, cts, key.Thumbprint, entitlement, time.GetUtcNow());
    }

    private async Task<int?> RunSessionAsync(RelaySocketSession session, System.Net.WebSockets.WebSocket socket, CancellationToken ct)
    {
        try
        {
            return await session.RunAsync(ct);
        }
        finally
        {
            socket.Dispose();
            wakeup.Wake();
        }
    }

    private async Task OnEntitlementAsync(string token, CancellationToken ct)
    {
        var entitlement = await entitlements.AcceptPushedAsync(await store.ReadAsync(ct), token, ct);
        if (entitlement is not null)
            _nextRefreshAt = time.GetUtcNow() + RelayProtocol.EntitlementRefresh;
    }

    /// <summary>Acts on the close of a session that ended since the last tick.</summary>
    private async Task SettleEndedSessionAsync(CancellationToken ct)
    {
        if (_session is not { Task.IsCompleted: true } ended)
            return;

        _session = null;
        ended.Cts.Dispose();
        int? code;
        try
        {
            code = await ended.Task;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "The relay socket session failed");
            code = null;
        }

        logger.LogInformation("The relay socket closed with {Code}", code);
        await ActOnCloseAsync(code, ended.Thumbprint, ended.Entitlement, time.GetUtcNow() - ended.StartedAt, ct);
    }

    private async Task ActOnCloseAsync(int? code, string thumbprint, RelayEntitlement entitlement, TimeSpan lasted, CancellationToken ct)
    {
        if (lasted >= StableSession)
            _failures = 0;

        // An approved reconnect swaps the key and the relay closes the old key's socket: the new key
        // connects at once, and the close says nothing about the key in use.
        if (code is RelayProtocol.CloseCodes.Replaced or RelayProtocol.CloseCodes.KeyRefused
            && (await store.ReadAsync(ct)).Key?.Thumbprint != thumbprint)
        {
            _replacedInARow = 0;
            _nextConnectAt = time.GetUtcNow();
            return;
        }

        if (code != RelayProtocol.CloseCodes.Replaced)
            _replacedInARow = 0;

        switch (code)
        {
            case RelayProtocol.CloseCodes.KeyRefused:
                logger.LogWarning("The relay refused this instance's key; it reconnects only after an admin connects again");
                await store.MarkKeyRefusedAsync(thumbprint, ct);
                break;

            case RelayProtocol.CloseCodes.Restarting:
                _restartedAt = time.GetUtcNow();
                ScheduleReconnect(code);
                break;

            case RelayProtocol.CloseCodes.EntitlementEnded:
                logger.LogWarning("The relay closed the socket: this instance's relay plan has ended");
                _endedAsOf = entitlement.IssuedAt;
                _nextRefreshAt = time.GetUtcNow();
                break;

            case RelayProtocol.CloseCodes.Replaced:
                _replacedInARow++;
                if (_replacedInARow >= ReplacedAlarm)
                {
                    logger.LogError(
                        "The relay socket of this instance was taken over {Count} times in a row. Another server may hold this instance's relay key: disconnect and connect again to change it",
                        _replacedInARow);
                }

                ScheduleReconnect(code);
                break;

            default:
                ScheduleReconnect(code);
                break;
        }
    }

    /// <summary>
    /// Exponential backoff with full jitter, capped at <see cref="MaxBackoff"/>. A relay restart
    /// (1012) waits only a short jitter, so a deploy does not hold alerts back.
    /// </summary>
    private void ScheduleReconnect(int? code)
    {
        TimeSpan wait;
        if (code == RelayProtocol.CloseCodes.Restarting)
        {
            wait = TimeSpan.FromSeconds(1 + 4 * Jitter());
        }
        else
        {
            var ceiling = TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, TimeSpan.FromSeconds(1).Ticks << Math.Min(_failures, 6)));
            wait = ceiling * (0.5 + 0.5 * Jitter());
        }

        _failures++;
        _nextConnectAt = time.GetUtcNow() + wait;
    }

    private async Task StopSessionAsync()
    {
        if (_session is not { } running)
            return;

        _session = null;
        await running.Cts.CancelAsync();
        try
        {
            await running.Task;
        }
        catch (Exception ex) when (RelaySocketSession.IsTransportEnd(ex))
        {
            logger.LogDebug(ex, "The relay socket session ended with an error while stopping");
        }

        running.Cts.Dispose();
    }

    private sealed record Session(
        Task<int?> Task, CancellationTokenSource Cts, string Thumbprint, RelayEntitlement Entitlement, DateTimeOffset StartedAt);
}
