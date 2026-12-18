using Nocturne.API.Models.Relay;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// Keeps this instance's side of the relay going: polls a connect that waits for approval, keeps a
/// valid entitlement token, and holds the one socket, reconnecting with backoff.
/// </summary>
/// <remarks>
/// Only the process that holds the socket lease does any of it, so replicas neither push each
/// other's socket off the relay nor poll one code twice. The tick renews the lease; the socket's
/// heartbeat never waits on the database. What each close code means is in
/// <see cref="RelayProtocol.CloseCodes"/>. The socket opens only with a current token whose state is
/// not ended: after a close for an ended entitlement (4403) it waits for a token issued later that
/// says otherwise, and after the relay refused the key (4401) it waits for an admin to connect again.
/// While the plan reads stopped it fetches the token on <see cref="StoppedRecheck"/>'s schedule rather
/// than hourly: the relay pushes a renewal only down an open socket, and an ended plan has none.
/// </remarks>
public sealed class RelayWorker(
    IRelayRegistrationStore store,
    RelayConnector connector,
    RelayEntitlements entitlements,
    RelayClient client,
    IRelaySocketConnector sockets,
    RelayConnectionState state,
    RelayWakeup wakeup,
    RelayChat chat,
    RelaySignIn signIn,
    TimeProvider time,
    ILogger<RelayWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan RefreshRetry = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long the socket handshake may take. Without it, a relay that accepts the connection and
    /// never answers the upgrade would hold the tick, and with it the lease and every refresh.
    /// </summary>
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    /// <summary>How long a socket being stopped waits for the relay to answer its close frame.</summary>
    internal static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(5);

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

    /// <summary>For how long after the plan reads stopped the token is fetched every <see cref="StoppedRecheckFast"/>.</summary>
    internal static readonly TimeSpan StoppedFastWindow = TimeSpan.FromMinutes(30);

    /// <summary>The fetch interval in <see cref="StoppedFastWindow"/>, jittered a quarter either way.</summary>
    internal static readonly TimeSpan StoppedRecheckFast = TimeSpan.FromMinutes(1);

    /// <summary>The shortest fetch interval after <see cref="StoppedFastWindow"/>, jittered up to twice it.</summary>
    internal static readonly TimeSpan StoppedRecheckSlow = TimeSpan.FromMinutes(5);

    private readonly Guid _holder = Guid.CreateVersion7();

    private Session? _session;
    private DateTimeOffset _nextConnectAt = DateTimeOffset.MinValue;
    private int _failures;
    private int _replacedInARow;
    private DateTimeOffset _nextRefreshAt = DateTimeOffset.MinValue;
    private int _refreshFailures;

    /// <summary>
    /// The token fetched after a handshake was refused with 401. A 401 for that token too goes to
    /// backoff; a 401 for any other token (a refresh brought one since) fetches again.
    /// </summary>
    private string? _tokenAfterRefusal;

    /// <summary>The issue time of the token in force when the relay closed the socket as ended.</summary>
    private DateTimeOffset? _endedAsOf;

    /// <summary>When the relay last closed the socket for a restart.</summary>
    private DateTimeOffset? _restartedAt;

    /// <summary>When this process first saw the plan stopped (<see cref="PlanStopped"/>); null while it is not.</summary>
    private DateTimeOffset? _stoppedSince;

    /// <summary>Whether the unreadable key was logged, so it is logged once rather than every tick.</summary>
    private bool _keyUnreadableLogged;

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
                await store.ReleaseSocketAsync(_holder, time.GetUtcNow(), CancellationToken.None);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, CancellationToken.None))
            {
                logger.LogWarning(ex, "Could not release the relay socket lease");
            }
        }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        if (await KeepConnectionAsync(ct) is { } registration)
            await signIn.ReconcileProviderAsync(registration, ct);
        else
            signIn.ForgetSaved();
    }

    /// <summary>
    /// One tick of the connection. Returns the registration as last read when this process acts for
    /// the instance (it holds the lease, or there is no registration), else null.
    /// </summary>
    private async Task<RelayRegistration?> KeepConnectionAsync(CancellationToken ct)
    {
        await SettleEndedSessionAsync(ct);

        var registration = await store.ReadAsync(ct);
        if (registration == RelayRegistration.None)
        {
            await StopSessionAsync();
            state.Held(false);
            return registration;
        }

        var now = time.GetUtcNow();
        if (!await store.TryHoldSocketAsync(_holder, now, now + LeaseDuration, state.Report(), ct))
        {
            logger.LogDebug("Another process holds the relay socket lease");
            await StopSessionAsync();
            state.HeldElsewhere();
            return null;
        }

        state.Held(true);

        if (registration.Pending is { } pending && now >= pending.NextPollAt)
        {
            await connector.PollAsync(pending, ct);
            registration = await store.ReadAsync(ct);
        }

        LogKeyUnreadableOnce(registration);
        if (registration is not { IsConnected: true, Key: { } key } || registration.Problem == RelayProblem.KeyRefused)
        {
            await StopSessionAsync();
            return registration;
        }

        var entitlement = entitlements.Stored(registration);
        var stopped = TrackStop(entitlement, now);
        if ((NeedsRefresh(registration, entitlement, now) || stopped) && now >= _nextRefreshAt)
        {
            var (outcome, retryAfter) = await entitlements.RefreshAsync(registration, ct);
            if (outcome == RelayRefreshOutcome.KeyRefused)
            {
                await StopSessionAsync();
                return registration;
            }

            registration = await store.ReadAsync(ct);
            entitlement = entitlements.Stored(registration);
            stopped = TrackStop(entitlement, now);

            if (outcome == RelayRefreshOutcome.Refreshed)
            {
                _refreshFailures = 0;
                _nextRefreshAt = now + (stopped ? StoppedRecheck(now) : RelayProtocol.EntitlementRefresh);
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
                if (stopped && StoppedRecheck(now) is var recheck && recheck < backoff)
                    backoff = recheck;
                _nextRefreshAt = now + (retryAfter is { } r && r > backoff ? r : backoff);
            }
        }

        if (entitlement is null || !entitlement.IsCurrent(now) || entitlement.StateAt(now) == RelayEntitlementState.Ended)
        {
            await StopSessionAsync();
            return registration;
        }

        if (_endedAsOf is { } endedAsOf)
        {
            if (entitlement.IssuedAt <= endedAsOf)
            {
                await StopSessionAsync();
                return registration;
            }

            _endedAsOf = null;
        }

        if (_session is { } running)
        {
            if (running.Thumbprint == key.Thumbprint)
                return registration;

            // The key was swapped (a reconnect was approved): the old socket goes, the new key connects.
            await StopSessionAsync();
            _nextConnectAt = now;
        }

        if (now < _nextConnectAt)
            return registration;

        await OpenSessionAsync(registration, key, entitlement, ct);
        return registration;
    }

    private void LogKeyUnreadableOnce(RelayRegistration registration)
    {
        if (registration.Problem != RelayProblem.KeyUnreadable)
        {
            _keyUnreadableLogged = false;
            return;
        }

        if (_keyUnreadableLogged)
            return;

        _keyUnreadableLogged = true;
        logger.LogWarning(
            "The Data Protection key ring cannot read this server's relay key, so nothing is sent to the relay. An admin can connect again, which makes a new key for the same instance and makes the relay refuse the old one");
    }

    private bool InRestartGrace(DateTimeOffset now) => _restartedAt is { } at && now - at < RestartProofGrace;

    /// <summary>
    /// Whether relaying is stopped for the plan: the token in force says it ended (its state, or
    /// <c>grace_until</c> passed), or the relay closed the socket as ended and no token issued since
    /// says otherwise. An expired token is not a stopped plan: <see cref="NeedsRefresh"/> covers it.
    /// </summary>
    private bool PlanStopped(RelayEntitlement? entitlement, DateTimeOffset now) =>
        entitlement is { } e && e.IsCurrent(now) && e.StateAt(now) == RelayEntitlementState.Ended
        || _endedAsOf is { } endedAsOf && (entitlement is null || entitlement.IssuedAt <= endedAsOf);

    /// <summary>
    /// Notes when the plan was first seen stopped, and forgets it once it is not. A plan seen stopped
    /// before the hourly fetch was due (a token pushed down the socket said it ended) brings the next
    /// fetch forward, unless a failed fetch set it.
    /// </summary>
    private bool TrackStop(RelayEntitlement? entitlement, DateTimeOffset now)
    {
        if (!PlanStopped(entitlement, now))
        {
            _stoppedSince = null;
            return false;
        }

        if (_stoppedSince is null)
        {
            _stoppedSince = now;
            if (_refreshFailures == 0 && now + StoppedRecheck(now) is var due && due < _nextRefreshAt)
                _nextRefreshAt = due;
        }

        return true;
    }

    /// <summary>
    /// How long until the next fetch while the plan is stopped: about a minute for
    /// <see cref="StoppedFastWindow"/>, then 5 to 10 minutes, so a renewal relays again within about a
    /// minute of a lapse, and a plan that stays ended costs the relay a fetch every few minutes.
    /// </summary>
    private TimeSpan StoppedRecheck(DateTimeOffset now) =>
        _stoppedSince is { } since && now - since < StoppedFastWindow
            ? StoppedRecheckFast * (0.75 + 0.5 * Jitter())
            : StoppedRecheckSlow * (1 + Jitter());

    private static bool NeedsRefresh(RelayRegistration registration, RelayEntitlement? entitlement, DateTimeOffset now) =>
        entitlement is null
        || !entitlement.IsCurrent(now)
        || registration.EntitlementFetchedAt is not { } fetchedAt
        || now - fetchedAt >= RelayProtocol.EntitlementRefresh;

    private async Task OpenSessionAsync(RelayRegistration registration, RelayKey key, RelayEntitlement entitlement, CancellationToken ct)
    {
        var (uri, headers) = client.SocketHandshake(key, entitlement.Token);
        System.Net.WebSockets.WebSocket socket;
        using var connectTimeout = new CancellationTokenSource(ConnectTimeout, time);
        using var connecting = CancellationTokenSource.CreateLinkedTokenSource(ct, connectTimeout.Token);
        try
        {
            socket = await sockets.ConnectAsync(uri, headers, connecting.Token);
        }
        catch (RelayHandshakeRefusedException ex) when (ex.Status == System.Net.HttpStatusCode.Unauthorized)
        {
            // The handshake's body is not readable here, so a 401 may be invalid_token or unknown_key.
            // The entitlement fetch tells them apart: it marks a refused key, and otherwise brings a
            // fresh token to retry with.
            logger.LogWarning("The relay refused the socket handshake with 401");
            if (InRestartGrace(time.GetUtcNow()) || entitlement.Token == _tokenAfterRefusal)
            {
                ScheduleReconnect(null);
                return;
            }

            var (outcome, _) = await entitlements.RefreshAsync(registration, ct);
            if (outcome == RelayRefreshOutcome.Refreshed)
            {
                _tokenAfterRefusal = entitlements.Stored(await store.ReadAsync(ct))?.Token;
                _nextConnectAt = time.GetUtcNow();
            }
            else if (outcome == RelayRefreshOutcome.Failed)
            {
                ScheduleReconnect(null);
            }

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
                                       or OperationCanceledException && !ct.IsCancellationRequested)
        {
            if (connectTimeout.IsCancellationRequested)
                logger.LogWarning("The relay socket did not open within {Timeout}", ConnectTimeout);
            else
                logger.LogWarning(ex, "Could not open the relay socket");
            ScheduleReconnect(RelayProtocol.CloseCodes.Idle);
            return;
        }

        var cts = new CancellationTokenSource();
        var session = new RelaySocketSession(
            socket,
            state,
            async (token, token2) => await OnEntitlementAsync(token, token2),
            registration.InstanceId!,
            time,
            logger,
            chat);

        _tokenAfterRefusal = null;
        _restartedAt = null;
        logger.LogInformation("Opened the relay socket");
        var task = RunSessionAsync(session, socket, cts.Token);
        _session = new Session(task, session, cts, key.Thumbprint, entitlement, time.GetUtcNow());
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

    /// <summary>
    /// Runs on the session's task, not the tick's, so it touches nothing of the worker's: the store
    /// keeps whichever token was issued last, and the tick reads it from there.
    /// </summary>
    private async Task OnEntitlementAsync(string token, CancellationToken ct) =>
        await entitlements.AcceptPushedAsync(await store.ReadAsync(ct), token, ct);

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
                // One fetch confirms it before relay delivery stops until an admin acts: the
                // entitlement endpoint marks the key refused only when the relay answers unknown_key.
                var (outcome, _) = await entitlements.RefreshAsync(await store.ReadAsync(ct), ct);
                if (outcome == RelayRefreshOutcome.KeyRefused)
                {
                    logger.LogWarning("The relay refused this instance's key; it reconnects only after an admin connects again");
                    break;
                }

                ScheduleReconnect(code);
                break;

            case RelayProtocol.CloseCodes.Restarting:
                _restartedAt = time.GetUtcNow();
                ScheduleReconnect(code);
                break;

            case RelayProtocol.CloseCodes.EntitlementEnded:
                logger.LogWarning("The relay closed the socket: this instance's relay plan has ended");
                _endedAsOf = entitlement.IssuedAt;
                _stoppedSince ??= time.GetUtcNow();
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

    /// <summary>
    /// Ends the running session with a close frame, so the relay sees this side let go rather than a
    /// dropped connection, and cuts it off if the relay does not answer within <see cref="CloseWait"/>.
    /// </summary>
    private async Task StopSessionAsync()
    {
        if (_session is not { } running)
            return;

        _session = null;
        try
        {
            await running.Socket.CloseAsync();
            await running.Task.WaitAsync(CloseWait, time);
        }
        catch (TimeoutException)
        {
            logger.LogDebug("The relay did not answer the close of its socket");
        }
        catch (Exception ex) when (RelaySocketSession.IsTransportEnd(ex))
        {
            logger.LogDebug(ex, "The relay socket session ended with an error while stopping");
        }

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
        Task<int?> Task,
        RelaySocketSession Socket,
        CancellationTokenSource Cts,
        string Thumbprint,
        RelayEntitlement Entitlement,
        DateTimeOffset StartedAt);
}
