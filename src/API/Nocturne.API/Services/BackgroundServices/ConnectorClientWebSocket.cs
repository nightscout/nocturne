using System.Net.Http.Headers;
using System.Net.WebSockets;
using SocketIOClient.Protocol.WebSocket;
using WebSocketMessageType = System.Net.WebSockets.WebSocketMessageType;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// A WebSocket SocketIOClient opens, through the handlers of a named <see cref="IHttpClientFactory"/>
/// client in place of a bare <see cref="ClientWebSocket"/>, with the client's default headers
/// (<see cref="ConnectorClientHandler"/>).
/// </summary>
internal sealed class ConnectorClientWebSocket : IWebSocketClient
{
    private readonly ClientWebSocket _ws = new();
    private readonly IHttpMessageHandlerFactory _handlers;
    private readonly string _clientName;

    public ConnectorClientWebSocket(
        IHttpMessageHandlerFactory handlers,
        string clientName,
        HttpRequestHeaders defaultHeaders)
    {
        _handlers = handlers;
        _clientName = clientName;
        ConnectorClientHandler.CarryDefaultHeaders(_ws.Options, defaultHeaders);
    }

    public WebSocketState State => _ws.State;

    public Task ConnectAsync(Uri uri, CancellationToken cancellationToken) =>
        ConnectorClientHandler.ConnectAsync(
            _ws, uri, ConnectorClientHandler.Guarded(_handlers, _clientName), cancellationToken);

    public Task SendAsync(
        ArraySegment<byte> buffer,
        WebSocketMessageType messageType,
        bool endOfMessage,
        CancellationToken cancellationToken) =>
        _ws.SendAsync(buffer, messageType, endOfMessage, cancellationToken);

    public Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
        _ws.ReceiveAsync(buffer, cancellationToken);

    public Task CloseAsync(WebSocketCloseStatus closeStatus, string desc, CancellationToken cancellationToken) =>
        _ws.CloseAsync(closeStatus, desc, cancellationToken);

    public void SetDefaultHeader(string name, string value) => _ws.Options.SetRequestHeader(name, value);

    public void Dispose() => _ws.Dispose();
}
