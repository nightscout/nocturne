using System.Net.WebSockets;
using Microsoft.Extensions.Time.Testing;

namespace Nocturne.API.Tests.Services.Relay;

[Trait("Category", "Unit")]
public class FakeRelayTests
{
    /// <summary>
    /// The relay closes an instance's earlier socket when the instance opens the next one, which can come before
    /// the relay has read that the instance dropped the earlier one. A close that threw there would take the
    /// next socket down with it.
    /// </summary>
    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(ObjectDisposedException))]
    public async Task ASocketTheInstanceHasDropped_IsSentToAndClosedWithoutAFault(Type fault)
    {
        await using var relay = new FakeRelay(new FakeTimeProvider());
        using var dropped = new DroppedSocket(
            fault == typeof(IOException) ? new IOException("The remote end closed the connection.") : new ObjectDisposedException("socket"));
        var peer = new RelaySocketPeer(dropped, "instance", relay);

        await peer.SendAsync("{}");
        await peer.CloseAsync(1000);

        dropped.Sends.Should().Be(2);
    }

    /// <summary>The test host's socket whose other end is gone and whose receive has not reported it yet.</summary>
    private sealed class DroppedSocket(Exception fault) : WebSocket
    {
        public int Sends { get; private set; }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;

        public override void Abort()
        {
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Gone();

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Gone();

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Gone();

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override void Dispose()
        {
        }

        private Task Gone()
        {
            Sends++;
            return Task.FromException(fault);
        }
    }
}
