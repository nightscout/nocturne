using System.Net.Sockets;
using FluentAssertions;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Outbound.Tests;

public class WireRecordingServerTests
{
    /// <summary>
    /// The loop takes a connection and goes back to accept at the moment of the stop. Nothing outside the server can
    /// hold it there, so the test makes that moment many times.
    /// </summary>
    [Fact]
    public async Task Stops_WhileItTakesAConnection()
    {
        for (var i = 0; i < 200; i++)
        {
            var server = new WireRecordingServer();
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", new Uri(server.Url).Port);

            var stopping = async () => await server.DisposeAsync().AsTask().WaitAsync(Eventually.DefaultPatience);

            await stopping.Should().NotThrowAsync($"round {i} stops as any other");
        }
    }
}
