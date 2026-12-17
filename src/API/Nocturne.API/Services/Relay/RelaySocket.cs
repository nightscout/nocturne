using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Models.Relay;

namespace Nocturne.API.Services.Relay;

/// <summary>Opens the relay socket. A seam so tests can stand a fake relay in its place.</summary>
public interface IRelaySocketConnector
{
    /// <exception cref="RelayHandshakeRefusedException">The relay answered the handshake with an HTTP error.</exception>
    Task<WebSocket> ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
}

/// <summary>The relay refused the socket handshake with <see cref="Status"/>.</summary>
public sealed class RelayHandshakeRefusedException(HttpStatusCode status)
    : Exception($"The relay refused the socket handshake: {(int)status}")
{
    public HttpStatusCode Status { get; } = status;
}

public sealed class ClientWebSocketConnector : IRelaySocketConnector
{
    public async Task<WebSocket> ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        // The relay closes a socket that sends nothing for 60 seconds; the heartbeat is the keep-alive.
        socket.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;
        foreach (var (name, value) in headers)
            socket.Options.SetRequestHeader(name, value);

        try
        {
            await socket.ConnectAsync(uri, ct);
            return socket;
        }
        catch (WebSocketException) when (socket.HttpStatusCode is >= HttpStatusCode.BadRequest and var status)
        {
            socket.Dispose();
            throw new RelayHandshakeRefusedException(status);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>
/// The relay socket as this process last saw it. One per process: only the process that holds the
/// socket lease (<see cref="IRelayRegistrationStore.TryHoldSocketAsync"/>) has one open.
/// </summary>
public sealed class RelayConnectionState(TimeProvider time)
{
    private readonly object _lock = new();
    private bool _connected;
    private bool _heldHere;
    private DateTimeOffset? _since = time.GetUtcNow();
    private DateTimeOffset? _lastHeartbeatAt;
    private int? _lastRoundTrip;
    private List<RelayTransportStatus> _transports = [];

    public void Held(bool held)
    {
        lock (_lock)
            _heldHere = held;
    }

    public void Opened()
    {
        lock (_lock)
        {
            _connected = true;
            _since = time.GetUtcNow();
            _lastHeartbeatAt = null;
            _lastRoundTrip = null;
            _transports = [];
        }
    }

    public void Closed()
    {
        lock (_lock)
        {
            if (!_connected)
                return;
            _connected = false;
            _since = time.GetUtcNow();
        }
    }

    public void Heartbeat(TimeSpan roundTrip, List<RelayTransportStatus> transports)
    {
        lock (_lock)
        {
            _lastHeartbeatAt = time.GetUtcNow();
            _lastRoundTrip = (int)Math.Round(roundTrip.TotalMilliseconds, MidpointRounding.AwayFromZero);
            _transports = transports;
        }
    }

    /// <summary>What the holder records of the socket when it renews the lease.</summary>
    public RelaySocketReport Report()
    {
        lock (_lock)
            return new RelaySocketReport(_connected, _since, _lastHeartbeatAt, [.. _transports]);
    }

    public RelaySocketSummary Snapshot()
    {
        lock (_lock)
        {
            return new RelaySocketSummary
            {
                Connected = _connected,
                Since = _since,
                LastHeartbeatAt = _lastHeartbeatAt,
                LastRoundTripMilliseconds = _lastRoundTrip,
                HeldHere = _heldHere,
                Transports = [.. _transports],
            };
        }
    }
}

/// <summary>
/// One open relay socket, from the relay's <c>hello</c> to its close: the heartbeat every
/// <c>heartbeat_seconds</c>, the relay's per-transport status in each <c>pong</c>, and the
/// entitlement tokens it pushes.
/// </summary>
/// <remarks>
/// The heartbeat sends a ping and nothing else, so nothing slow (the database, a token check) can
/// hold a ping past the relay's idle limit.
/// </remarks>
public sealed class RelaySocketSession(
    WebSocket socket,
    RelayConnectionState state,
    Func<string, CancellationToken, Task> onEntitlement,
    string instanceId,
    TimeProvider time,
    ILogger logger)
{
    /// <summary>The longest frame read. The relay's frames in this lane are a few hundred bytes.</summary>
    private const int MaxFrameBytes = 64 * 1024;

    /// <summary>
    /// The longest heartbeat this side keeps, whatever the relay asks: half its 60-second idle limit,
    /// so a ping never arrives on that boundary.
    /// </summary>
    internal const int MaxHeartbeatSeconds = 30;

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly RelayFrameBudget _budget = new(time);
    private readonly Dictionary<string, long> _pingsInFlight = [];
    private TimeSpan _heartbeat = RelayProtocol.DefaultHeartbeat;
    private long _nextPing;

    /// <summary>Runs until the socket closes, the lease is lost or <paramref name="ct"/> is cancelled.</summary>
    /// <returns>The relay's close code, or null when this side ended the session.</returns>
    public async Task<int?> RunAsync(CancellationToken ct)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        state.Opened();
        var heartbeat = HeartbeatAsync(session.Token);
        try
        {
            return await ReceiveAsync(session.Token);
        }
        finally
        {
            await session.CancelAsync();
            try
            {
                await heartbeat;
            }
            catch (Exception ex) when (IsTransportEnd(ex))
            {
            }

            state.Closed();
            await CloseQuietlyAsync();
        }
    }

    private async Task<int?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxFrameBytes);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var length = 0;
                WebSocketReceiveResult result;
                do
                {
                    if (length == MaxFrameBytes)
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, null, CancellationToken.None);
                        return null;
                    }

                    try
                    {
                        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, MaxFrameBytes - length), ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return null;
                    }

                    if (result.MessageType == WebSocketMessageType.Close)
                        return (int?)socket.CloseStatus ?? (int)WebSocketCloseStatus.Empty;

                    length += result.Count;
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                    await HandleAsync(buffer.AsMemory(0, length), ct);
            }

            return null;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException)
        {
            logger.LogWarning(ex, "The relay socket failed");
            return (int?)socket.CloseStatus;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task HandleAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        Frame? message;
        try
        {
            message = JsonSerializer.Deserialize<Frame>(frame.Span, RelayProtocol.Reading);
        }
        catch (JsonException)
        {
            logger.LogWarning("The relay sent a frame that is not JSON");
            return;
        }

        switch (message?.Type)
        {
            case RelayProtocol.Frames.Hello:
                if (message.HeartbeatSeconds is > 0 and var seconds)
                    _heartbeat = TimeSpan.FromSeconds(Math.Min(seconds, MaxHeartbeatSeconds));
                if (message.InstanceId != instanceId)
                    logger.LogWarning("The relay greeted the socket as instance {Greeted}, not {InstanceId}", message.InstanceId, instanceId);
                break;

            case RelayProtocol.Frames.Pong when message.Id is { } id:
                long sent;
                lock (_pingsInFlight)
                {
                    if (!_pingsInFlight.Remove(id, out sent))
                        break;
                }

                state.Heartbeat(
                    time.GetElapsedTime(sent),
                    (message.Transports ?? [])
                        .Select(t => new RelayTransportStatus { Name = t.Key, Ok = t.Value.Status == "ok", Reason = t.Value.Reason })
                        .OrderBy(t => t.Name, StringComparer.Ordinal)
                        .ToList());
                break;

            case RelayProtocol.Frames.Entitlement when message.Entitlement is { } token:
                await onEntitlement(token, ct);
                break;
        }
    }

    private async Task HeartbeatAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(_heartbeat, time, ct);
            var id = (++_nextPing).ToString(System.Globalization.CultureInfo.InvariantCulture);
            lock (_pingsInFlight)
            {
                // A pong that never came is not waited for; the relay closes an idle socket itself.
                if (_pingsInFlight.Count > 8)
                    _pingsInFlight.Clear();
                _pingsInFlight[id] = time.GetTimestamp();
            }

            await SendAsync(new Frame { Type = RelayProtocol.Frames.Ping, Id = id }, ct);
        }
    }

    private async Task SendAsync(Frame frame, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (_budget.Take() is var wait && wait > TimeSpan.Zero)
                await Task.Delay(wait, time, ct);
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Sends a close frame. The session ends when the relay answers it; a socket already closing is
    /// left alone.
    /// </summary>
    public async Task CloseAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _sendLock.WaitAsync(timeout.Token);
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task CloseQuietlyAsync()
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
            return;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
        }
        catch (Exception ex) when (IsTransportEnd(ex))
        {
        }
    }

    /// <summary>
    /// How a socket whose other end is already gone fails a send or a close. Each transport throws
    /// its own: <see cref="System.Net.WebSockets.ClientWebSocket"/> a <see cref="WebSocketException"/>,
    /// a stream it wraps an <see cref="IOException"/> or an <see cref="ObjectDisposedException"/>.
    /// </summary>
    internal static bool IsTransportEnd(Exception ex) =>
        ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException;

    private sealed record Frame
    {
        [JsonPropertyName("type")]
        public string? Type { get; init; }

        [JsonPropertyName("id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Id { get; init; }

        [JsonPropertyName("instance_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? InstanceId { get; init; }

        [JsonPropertyName("heartbeat_seconds")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? HeartbeatSeconds { get; init; }

        [JsonPropertyName("transports")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, TransportFrame>? Transports { get; init; }

        [JsonPropertyName("entitlement")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Entitlement { get; init; }
    }

    private sealed record TransportFrame
    {
        [JsonPropertyName("status")]
        public string? Status { get; init; }

        [JsonPropertyName("reason")]
        public string? Reason { get; init; }
    }
}

/// <summary>
/// A token bucket over <see cref="RelayProtocol.FrameBudget"/>, so frames queue rather than trip the
/// relay's flood limit. Not safe for concurrent callers; the session takes it under its send lock.
/// </summary>
internal sealed class RelayFrameBudget(TimeProvider time)
{
    private double _tokens = RelayProtocol.FrameBudget.Burst;
    private long _at = time.GetTimestamp();

    /// <summary>Takes one frame's share and returns how long the frame waits before it goes.</summary>
    public TimeSpan Take()
    {
        var now = time.GetTimestamp();
        _tokens = Math.Min(
            RelayProtocol.FrameBudget.Burst,
            _tokens + time.GetElapsedTime(_at, now).TotalSeconds * RelayProtocol.FrameBudget.PerSecond);
        _at = now;
        _tokens -= 1;
        return _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / RelayProtocol.FrameBudget.PerSecond);
    }
}
