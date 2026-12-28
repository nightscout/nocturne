using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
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
    private bool _heldElsewhere;
    private DateTimeOffset? _since = time.GetUtcNow();
    private DateTimeOffset? _lastHeartbeatAt;
    private int? _lastRoundTrip;
    private List<RelayTransportStatus> _transports = [];
    private TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Held(bool held)
    {
        lock (_lock)
        {
            _heldHere = held;
            _heldElsewhere = false;
        }
    }

    /// <summary>Records that another process holds the socket lease.</summary>
    public void HeldElsewhere()
    {
        lock (_lock)
        {
            _heldHere = false;
            _heldElsewhere = true;
        }
    }

    /// <summary>Whether the last tick found another process holding the socket lease.</summary>
    public bool IsHeldElsewhere
    {
        get
        {
            lock (_lock)
                return _heldElsewhere;
        }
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
            _opened.TrySetResult();
            _opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>
    /// Completes when this process has the socket open, or after <paramref name="timeout"/>, whichever
    /// comes first. Returns whether it is open.
    /// </summary>
    public async Task<bool> WaitOpenAsync(TimeSpan timeout, CancellationToken ct)
    {
        Task opened;
        lock (_lock)
        {
            if (_connected)
                return true;
            opened = _opened.Task;
        }

        try
        {
            await opened.WaitAsync(timeout, time, ct);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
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
/// hold a ping past the relay's idle limit. The reads wait on <paramref name="onEntitlement"/>, as on
/// <see cref="IRelayChatSink.Inbound"/>, so it must not wait: a pong or an answer behind it would come
/// too late, and a live socket would be taken for a dead one.
/// </remarks>
public sealed class RelaySocketSession(
    WebSocket socket,
    RelayConnectionState state,
    Action<string> onEntitlement,
    string instanceId,
    TimeProvider time,
    ILogger logger,
    IRelayChatSink? chat = null)
{
    /// <summary>The longest frame read or sent: the relay's cap (wire protocol v1.4 section 6).</summary>
    internal const int MaxFrameBytes = 64 * 1024;

    /// <summary>
    /// The longest heartbeat this side keeps, whatever the relay asks: half its 60-second idle limit,
    /// so a ping never arrives on that boundary.
    /// </summary>
    internal const int MaxHeartbeatSeconds = 30;

    /// <summary>The longest this side waits on a relay that does not take its close.</summary>
    internal static readonly TimeSpan CloseWithin = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The longest a frame waits for its answer: the relay's own limit, and a little more for the frame's
    /// way there and back. A later ping has its pong within it when the frame goes out at once, as the
    /// heartbeat is at most <see cref="MaxHeartbeatSeconds"/>. A frame that waited long for its turn can
    /// close a socket that is slow but alive, which costs a reconnect.
    /// </summary>
    internal static readonly TimeSpan AnswerWithin = RelayProtocol.SendResultWithin + TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly RelayFrameBudget _budget = new(time);
    private readonly RelayFrameBudget _controlBudget =
        new(time, RelayProtocol.ControlBudget.Burst, RelayProtocol.ControlBudget.PerSecond);
    private readonly Dictionary<string, (long Ping, long SentAt)> _pingsInFlight = [];
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _requests = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _ended = new();
    private TimeSpan _heartbeat = RelayProtocol.DefaultHeartbeat;
    private long _nextPing;
    private long _lastPingSent;
    private long _lastPingAnswered;
    private int _unansweredPings;

    /// <summary>Whether this side is letting the session go, so that a send that fails or a pong that is missing from here on is no fault to log.</summary>
    private volatile bool _stopping;

    private bool _endLogged;

    private bool IsOpen => socket.State is WebSocketState.Open or WebSocketState.CloseReceived;

    /// <summary>
    /// Sends a frame that the relay answers with a frame carrying the same <paramref name="id"/>
    /// (a <c>send_result</c> or a <c>link_result</c>), and returns that answer. It waits
    /// <paramref name="within"/>, but no longer than <see cref="AnswerWithin"/>. A <paramref name="control"/>
    /// frame counts against the relay's budget for frames other than sends
    /// (<see cref="RelayProtocol.ControlBudget"/>).
    /// </summary>
    /// <remarks>
    /// The relay reads frames in order, so a pong to a ping sent after the frame proves that it took the
    /// frame. A <c>send</c> with neither an answer nor that proof within <see cref="AnswerWithin"/> is on a
    /// dead socket, and ends the session. Anything else the relay sent proves nothing: it may have left
    /// before the frame arrived. A link frame only times out, because it is not known to be safe to repeat
    /// (<see cref="RelayProtocol.Frames"/>).
    /// </remarks>
    /// <exception cref="RelaySessionEndedException">
    /// The socket closed before the answer came, failed the send or was found dead, which ends the session
    /// so that the frame goes again on the next socket.
    /// </exception>
    /// <exception cref="TimeoutException">No answer came in time.</exception>
    /// <exception cref="RelayFrameIdInUseException">A frame with <paramref name="id"/> waits on this socket.</exception>
    public async Task<JsonElement> RequestAsync(
        string type, string id, Action<Utf8JsonWriter> body, bool control, TimeSpan within, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_ended.IsCancellationRequested)
            throw new RelaySessionEndedException();
        if (!_requests.TryAdd(id, answer))
            throw new RelayFrameIdInUseException();

        try
        {
            var bytes = WriteFrame(type, id, body);
            if (bytes.Length > MaxFrameBytes)
                throw new ArgumentException($"The {type} frame is larger than the relay's 64 KiB cap", nameof(body));

            // A frame that never has its turn was not taken, whatever pong arrives.
            var lastPingBefore = long.MaxValue;
            using var answerTimeout = new CancellationTokenSource(
                TimeSpan.FromTicks(Math.Min(within.Ticks, AnswerWithin.Ticks)), time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, answerTimeout.Token, _ended.Token);
            try
            {
                var sending = SendBytesAsync(
                    bytes, control, () => Volatile.Write(ref lastPingBefore, Volatile.Read(ref _lastPingSent)), linked.Token);
                await Observed(sending).WaitAsync(linked.Token);
                return await answer.Task.WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                var foundDead = type == RelayProtocol.Frames.Send
                                && within >= AnswerWithin
                                && Volatile.Read(ref _lastPingAnswered) <= Volatile.Read(ref lastPingBefore);
                if (answerTimeout.IsCancellationRequested && !foundDead)
                    throw new TimeoutException();

                if (!_ended.IsCancellationRequested)
                {
                    await EndHereAsync(() => logger.LogWarning(
                        "The relay answered neither a frame nor a later heartbeat within {Limit}; closing the socket to open another",
                        AnswerWithin));
                }

                throw new RelaySessionEndedException();
            }
        }
        finally
        {
            _requests.TryRemove(new KeyValuePair<string, TaskCompletionSource<JsonElement>>(id, answer));
        }
    }

    internal static byte[] WriteFrame(string type, string id, Action<Utf8JsonWriter> body)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", type);
            writer.WriteString("id", id);
            body(writer);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Runs until the socket closes, the lease is lost or <paramref name="ct"/> is cancelled.</summary>
    /// <returns>The relay's close code, or null when it sent none or this side closed the socket first.</returns>
    public async Task<int?> RunAsync(CancellationToken ct)
    {
        // A receive can outlive the abort of its socket, and must not keep a session that ended here from
        // returning: the worker opens the next socket only then.
        using var session = CancellationTokenSource.CreateLinkedTokenSource(_ended.Token);
        // Not a link to ct: a send that the stop aborts must find the stop already recorded.
        using var stop = ct.Register(() =>
        {
            _stopping = true;
            session.Cancel();
        });
        state.Opened();
        chat?.Opened(this);
        var heartbeat = KeepHeartbeatAsync(session.Token);
        try
        {
            return await ReceiveAsync(session.Token);
        }
        finally
        {
            await EndRequestsAsync();

            try
            {
                await heartbeat;
            }
            catch (Exception ex) when (IsTransportEnd(ex))
            {
            }

            state.Closed();
            if (IsOpen)
                await CloseQuietlyAsync(timeout => socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout));
        }
    }

    /// <summary>
    /// Ends the session from this side. The abort alone does not: until the receive returns, the chat
    /// would hand this session out.
    /// </summary>
    /// <param name="log">Logs why. Only the first of several ends that meet logs, and none while <see cref="_stopping"/>.</param>
    private async Task EndHereAsync(Action log)
    {
        if (!_stopping && !Interlocked.Exchange(ref _endLogged, true))
            log();
        await EndRequestsAsync();
        socket.Abort();
    }

    /// <summary>
    /// Takes no more frames, and fails those that wait, so that each goes again on the next socket: the
    /// chat lets go of this session first, or it would hand the same one back.
    /// </summary>
    private async Task EndRequestsAsync()
    {
        chat?.Closed(this);
        await _ended.CancelAsync();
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
                        await CloseQuietlyAsync(timeout => socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, null, timeout));
                        return null;
                    }

                    try
                    {
                        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, MaxFrameBytes - length), ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // The relay's close code, if one was read before this side ended the session.
                        return (int?)socket.CloseStatus;
                    }

                    if (result.MessageType == WebSocketMessageType.Close)
                        return (int?)socket.CloseStatus ?? (int)WebSocketCloseStatus.Empty;

                    length += result.Count;
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                    Handle(buffer.AsMemory(0, length));
            }

            return (int?)socket.CloseStatus;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException || _ended.IsCancellationRequested && IsTransportEnd(ex))
        {
            if (!_ended.IsCancellationRequested)
                logger.LogWarning(ex, "The relay socket failed");
            return (int?)socket.CloseStatus;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Handle(ReadOnlyMemory<byte> frame)
    {
        Frame? message;
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(frame, new JsonDocumentOptions { AllowDuplicateProperties = false });
            root = document.RootElement.Clone();
            message = root.Deserialize<Frame>(RelayProtocol.Reading);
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
                chat?.Hello(this, RelayDiscordHello.Read(root));
                break;

            case RelayProtocol.Frames.SendResult or RelayProtocol.Frames.LinkResult when message.Id is { } answered:
                if (_requests.TryGetValue(answered, out var request))
                    request.TrySetResult(root);
                break;

            case RelayProtocol.Frames.Inbound:
                chat?.Inbound(root);
                break;

            case RelayProtocol.Frames.Pong when message.Id is { } id:
                (long Ping, long SentAt) sent;
                lock (_pingsInFlight)
                {
                    if (!_pingsInFlight.Remove(id, out sent))
                        break;
                }

                Volatile.Write(ref _lastPingAnswered, sent.Ping);
                Interlocked.Exchange(ref _unansweredPings, 0);

                state.Heartbeat(
                    time.GetElapsedTime(sent.SentAt),
                    (message.Transports ?? [])
                        .Select(t => new RelayTransportStatus { Name = t.Key, Ok = t.Value.Status == "ok", Reason = t.Value.Reason })
                        .OrderBy(t => t.Name, StringComparer.Ordinal)
                        .ToList());
                break;

            case RelayProtocol.Frames.Entitlement when message.Entitlement is { } token:
                onEntitlement(token);
                break;
        }
    }

    /// <summary>
    /// Sends heartbeats until the session ends, and ends it when they stop for a reason of their own: a
    /// session without them would never find its socket dead.
    /// </summary>
    private async Task KeepHeartbeatAsync(CancellationToken ct)
    {
        try
        {
            await HeartbeatAsync(ct);
        }
        catch (Exception ex) when (!IsTransportEnd(ex))
        {
            await EndHereAsync(() => logger.LogError(ex, "The relay heartbeat failed; closing the socket to open another"));
        }
    }

    private async Task HeartbeatAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(_heartbeat, time, ct);

            // A socket whose other end went away without closing it stays open here until TCP gives
            // up, which takes far longer than alerts can wait: after this many heartbeats with no
            // pong, it is closed and the worker opens another.
            if (Volatile.Read(ref _unansweredPings) >= RelayProtocol.MissedPongs)
            {
                await EndHereAsync(() => logger.LogWarning(
                    "The relay answered none of the last {Count} heartbeats; closing the socket to open another",
                    RelayProtocol.MissedPongs));
                return;
            }

            var ping = ++_nextPing;
            var id = ping.ToString(System.Globalization.CultureInfo.InvariantCulture);
            lock (_pingsInFlight)
            {
                if (_pingsInFlight.Count > 8)
                    _pingsInFlight.Clear();
                _pingsInFlight[id] = (ping, time.GetTimestamp());
            }

            Interlocked.Increment(ref _unansweredPings);
            var limit = _heartbeat;
            var sending = Observed(SendBytesAsync(
                JsonSerializer.SerializeToUtf8Bytes(new Frame { Type = RelayProtocol.Frames.Ping, Id = id }),
                control: true,
                () => Volatile.Write(ref _lastPingSent, ping),
                ct));
            try
            {
                await sending.WaitAsync(limit, time, ct);
            }
            catch (TimeoutException)
            {
                await EndHereAsync(() => logger.LogWarning(
                    "A heartbeat could not be sent to the relay within {Limit}; closing the socket to open another", limit));
            }
        }
    }

    /// <summary>
    /// <paramref name="work"/>, for a caller that may stop waiting on it before it ends: a socket can
    /// hold a send or a close past its cancellation, and a fault after that has nobody else to observe it.
    /// </summary>
    private static Task Observed(Task work)
    {
        _ = work.ContinueWith(
            static ended => _ = ended.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return work;
    }

    /// <summary>
    /// Sends one frame. A send the socket fails ends the session, and so does one whose cancellation
    /// costs the socket, as <see cref="ClientWebSocket"/> aborts when a send in progress is cancelled.
    /// </summary>
    /// <remarks>
    /// <paramref name="starting"/> runs in the frame's turn, just before it goes to the socket, so in the
    /// order the relay reads. <paramref name="ct"/> must be cancelled when the session ends, so that a frame
    /// waiting its turn is not tried.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="ct"/> was cancelled, by its caller or by the end of the session.
    /// </exception>
    private async Task SendBytesAsync(byte[] bytes, bool control, Action starting, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            var wait = _budget.Take();
            if (control && _controlBudget.Take() is var controlWait && controlWait > wait)
                wait = controlWait;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, time, ct);
            ThrowIfOver(ct);

            starting();
            try
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
            catch (Exception ex) when (IsTransportEnd(ex))
            {
                if (!_ended.IsCancellationRequested && (!ct.IsCancellationRequested || !IsOpen))
                {
                    await EndHereAsync(() => logger.LogWarning(ex, "A frame could not be sent on the relay socket; it ends here"));
                }

                throw new OperationCanceledException(ct);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// For a frame whose wait ended: the send lock or the budget can let one through whose token was
    /// cancelled just before, or is about to be, as the end of the session cancels the tokens linked to it
    /// one after the other.
    /// </summary>
    private void ThrowIfOver(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || _ended.IsCancellationRequested)
            throw new OperationCanceledException(ct);
    }

    /// <summary>
    /// Sends a close frame. The session ends when the relay answers it; a socket already closing is
    /// left alone.
    /// </summary>
    /// <exception cref="OperationCanceledException">
    /// The close did not go out within <see cref="CloseWithin"/>, or the session ended first, so no
    /// answer will come.
    /// </exception>
    public Task CloseAsync()
    {
        _stopping = true;
        return BoundedCloseAsync(CloseInTurnAsync);
    }

    /// <summary>Holds the send lock until the socket's close ends, however long that is: no frame may start beside it.</summary>
    private async Task CloseInTurnAsync(CancellationToken timeout)
    {
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(timeout, _ended.Token);
        await _sendLock.WaitAsync(turn.Token);
        try
        {
            ThrowIfOver(turn.Token);

            if (socket.State == WebSocketState.Open)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task CloseQuietlyAsync(Func<CancellationToken, Task> close)
    {
        try
        {
            await BoundedCloseAsync(close);
        }
        catch (Exception ex) when (IsTransportEnd(ex))
        {
        }
    }

    /// <summary>Waits on <paramref name="close"/> for <see cref="CloseWithin"/>, even if the socket ignores its token.</summary>
    private async Task BoundedCloseAsync(Func<CancellationToken, Task> close)
    {
        using var timeout = new CancellationTokenSource(CloseWithin, time);
        await Observed(close(timeout.Token)).WaitAsync(timeout.Token);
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
/// A token bucket, by default over <see cref="RelayProtocol.FrameBudget"/>, so frames queue rather
/// than trip the relay's flood limit. Not safe for concurrent callers; the session takes it under its
/// send lock.
/// </summary>
internal sealed class RelayFrameBudget(
    TimeProvider time,
    int burst = RelayProtocol.FrameBudget.Burst,
    int perSecond = RelayProtocol.FrameBudget.PerSecond)
{
    private double _tokens = burst;
    private long _at = time.GetTimestamp();

    /// <summary>Takes one frame's share and returns how long the frame waits before it goes.</summary>
    public TimeSpan Take()
    {
        var now = time.GetTimestamp();
        _tokens = Math.Min(burst, _tokens + time.GetElapsedTime(_at, now).TotalSeconds * perSecond);
        _at = now;
        _tokens -= 1;
        return _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / perSecond);
    }
}

/// <summary>The relay socket closed before it answered a frame; the frame may be sent again on the next one.</summary>
public sealed class RelaySessionEndedException() : Exception("The relay socket closed before it answered");

/// <summary>A frame was sent with the id of one that still waits for its answer on the same socket.</summary>
public sealed class RelayFrameIdInUseException() : Exception("A frame with this id waits for the relay's answer");

/// <summary>What a socket session hands to the chat side of this process (<see cref="RelayChat"/>).</summary>
public interface IRelayChatSink
{
    void Opened(RelaySocketSession session);

    void Closed(RelaySocketSession session);

    /// <summary>The relay's hello: its <c>discord</c> block, or null when it offers no Discord.</summary>
    void Hello(RelaySocketSession session, RelayDiscordHello? discord);

    /// <summary>An <c>inbound</c> frame. Must not wait: the socket's reads wait on it.</summary>
    void Inbound(JsonElement frame);
}
