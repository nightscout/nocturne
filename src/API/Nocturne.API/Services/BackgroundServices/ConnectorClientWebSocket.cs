using System.Net.Http.Headers;
using System.Net.WebSockets;
using Nocturne.Connectors.Core.Extensions;
using SocketIOClient.Protocol.WebSocket;
using WebSocketMessageType = System.Net.WebSockets.WebSocketMessageType;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// A WebSocket SocketIOClient opens, through the handlers of a named <see cref="IHttpClientFactory"/>
/// client in place of a bare <see cref="ClientWebSocket"/>, with the client's default headers
/// (<see cref="ConnectorClientHandler"/>).
/// </summary>
/// <remarks>
/// SocketIOClient ends its receive loop on a Close frame without reporting a disconnect, and has no
/// Engine.IO ping timeout of its own, so a Close frame the peer sent throws from <see cref="ReceiveAsync"/>
/// and a peer that goes silent fails the receive through the WebSocket's own keep-alive. Either makes the
/// client report a transport error, which the listener reconnects. A Close frame that arrives once this
/// side has started its own close (the echo, or the site's Close crossing it) is returned, not thrown,
/// so a disconnect this service starts is not reported as a lost connection. That is decided by this
/// side's own close, not by <see cref="ClientWebSocket.State"/>: the socket marks its Close as sent only after
/// the send completes, so an echo read before then finds the state <see cref="WebSocketState.CloseReceived"/>.
/// </remarks>
internal sealed class ConnectorClientWebSocket : IWebSocketClient
{
    /// <summary>
    /// How often a ping is sent and how long its pong may take: the Engine.IO ping interval and timeout
    /// Nightscout advertises, so a peer silent for as long as the site itself would wait is dead.
    /// </summary>
    internal static readonly WebSocketKeepAlive DefaultKeepAlive =
        new(TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(20));

    private readonly ClientWebSocket _ws = new();
    private readonly IHttpMessageHandlerFactory _handlers;
    private readonly string _clientName;
    private readonly long _maxMessageBytes;
    private long _messageBytes;
    private volatile bool _closing;

    public ConnectorClientWebSocket(
        IHttpMessageHandlerFactory handlers,
        string clientName,
        HttpRequestHeaders defaultHeaders,
        WebSocketKeepAlive? keepAlive = null,
        long maxMessageBytes = HttpClientExtensions.DefaultMaxResponseBytes)
    {
        _maxMessageBytes = maxMessageBytes;
        _handlers = handlers;
        _clientName = clientName;
        var (interval, timeout) = keepAlive ?? DefaultKeepAlive;
        _ws.Options.KeepAliveInterval = interval;
        _ws.Options.KeepAliveTimeout = timeout;
        ConnectorClientHandler.CarryDefaultHeaders(_ws.Options, defaultHeaders);
    }

    public WebSocketState State => _ws.State;

    internal WebSocketKeepAlive KeepAlive => new(_ws.Options.KeepAliveInterval, _ws.Options.KeepAliveTimeout);

    public Task ConnectAsync(Uri uri, CancellationToken cancellationToken) =>
        ConnectorClientHandler.ConnectAsync(
            _ws, uri, ConnectorClientHandler.Guarded(_handlers, _clientName), cancellationToken);

    public Task SendAsync(
        ArraySegment<byte> buffer,
        WebSocketMessageType messageType,
        bool endOfMessage,
        CancellationToken cancellationToken) =>
        _ws.SendAsync(buffer, messageType, endOfMessage, cancellationToken);

    public async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        var result = await _ws.ReceiveAsync(buffer, cancellationToken);

        // SocketIOClient joins the parts of a message without a limit of its own.
        _messageBytes += result.Count;
        if (_messageBytes > _maxMessageBytes)
            throw new WebSocketException(
                WebSocketError.Faulted, $"The site sent a message longer than {_maxMessageBytes} bytes.");
        if (result.EndOfMessage)
            _messageBytes = 0;

        return result.MessageType == WebSocketMessageType.Close && !_closing
            ? throw new WebSocketException(
                WebSocketError.ConnectionClosedPrematurely,
                $"The site closed the WebSocket ({result.CloseStatus}).")
            : result;
    }

    public Task CloseAsync(WebSocketCloseStatus closeStatus, string desc, CancellationToken cancellationToken)
    {
        _closing = true;
        return _ws.CloseAsync(closeStatus, desc, cancellationToken);
    }

    public void SetDefaultHeader(string name, string value) => _ws.Options.SetRequestHeader(name, value);

    public void Dispose() => _ws.Dispose();
}

/// <param name="Interval">How often the socket sends a ping.</param>
/// <param name="Timeout">How long a ping may go unanswered before the socket fails.</param>
internal readonly record struct WebSocketKeepAlive(TimeSpan Interval, TimeSpan Timeout);
