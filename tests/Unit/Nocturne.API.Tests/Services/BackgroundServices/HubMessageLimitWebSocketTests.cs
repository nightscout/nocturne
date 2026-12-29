using System.Net.WebSockets;
using Nocturne.API.Services.BackgroundServices;

namespace Nocturne.API.Tests.Services.BackgroundServices;

[Trait("Category", "Unit")]
public class HubMessageLimitWebSocketTests
{
    private const string End = "\u001e";

    [Theory]
    [InlineData(false, "12345", "67890" + End + "1234567890" + End)]
    [InlineData(true, "12345", "678901" + End)]
    [InlineData(true, "a" + End + "12345", "678901")]
    public async Task A_message_is_received_up_to_the_limit_however_it_is_split(bool refused, params string[] parts)
    {
        foreach (var throughMemory in new[] { true, false })
        {
            using var socket = new HubMessageLimitWebSocket(new Receiving(parts), maxMessageBytes: 10);
            var buffer = new byte[64];
            var receive = async () =>
            {
                foreach (var _ in parts)
                {
                    if (throughMemory)
                        await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
                    else
                        await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                }
            };

            if (refused)
                await receive.Should().ThrowAsync<WebSocketException>();
            else
                await receive.Should().NotThrowAsync();
        }
    }

    /// <summary>A socket that receives <paramref name="parts"/>, each as a whole WebSocket message.</summary>
    private sealed class Receiving(IReadOnlyList<string> parts) : WebSocket
    {
        private int _next;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromResult(new WebSocketReceiveResult(
                System.Text.Encoding.UTF8.GetBytes(parts[_next++], buffer), WebSocketMessageType.Text, endOfMessage: true));

        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
    }
}
