using System.Net.WebSockets;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Fails the receive of a hub message longer than <paramref name="maxMessageBytes"/>. The SignalR client joins
/// what it receives until the byte that ends a message, however many WebSocket messages that takes, without a
/// limit of its own.
/// </summary>
internal sealed class HubMessageLimitWebSocket(
    WebSocket inner, int maxMessageBytes = HubMessageLimitWebSocket.DefaultMaxMessageBytes) : WebSocket
{
    /// <summary>A hub message names the records that changed, or carries a few of them.</summary>
    internal const int DefaultMaxMessageBytes = 16 * 1024 * 1024;

    /// <summary>The byte that ends a message of SignalR's JSON protocol, which the listener speaks.</summary>
    private const byte MessageEnd = 0x1E;

    private long _messageBytes;

    public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
    public override string? CloseStatusDescription => inner.CloseStatusDescription;
    public override WebSocketState State => inner.State;
    public override string? SubProtocol => inner.SubProtocol;

    public override void Abort() => inner.Abort();

    public override Task CloseAsync(
        WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

    public override Task CloseOutputAsync(
        WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

    public override async Task<WebSocketReceiveResult> ReceiveAsync(
        ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        var result = await inner.ReceiveAsync(buffer, cancellationToken);
        Count(buffer.AsSpan(0, result.Count));
        return result;
    }

    public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(
        Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var result = await inner.ReceiveAsync(buffer, cancellationToken);
        Count(buffer.Span[..result.Count]);
        return result;
    }

    public override Task SendAsync(
        ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
        inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);

    public override ValueTask SendAsync(
        ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
        inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);

    public override ValueTask SendAsync(
        ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, WebSocketMessageFlags messageFlags,
        CancellationToken cancellationToken) =>
        inner.SendAsync(buffer, messageType, messageFlags, cancellationToken);

    public override void Dispose() => inner.Dispose();

    private void Count(ReadOnlySpan<byte> received)
    {
        var firstEnd = received.IndexOf(MessageEnd);
        var longest = _messageBytes + (firstEnd < 0 ? received.Length : firstEnd);
        _messageBytes = firstEnd < 0 ? longest : received.Length - received.LastIndexOf(MessageEnd) - 1;
        if (longest > maxMessageBytes || _messageBytes > maxMessageBytes)
            throw new WebSocketException(
                WebSocketError.Faulted, $"The remote sent a message longer than {maxMessageBytes} bytes.");
    }
}
