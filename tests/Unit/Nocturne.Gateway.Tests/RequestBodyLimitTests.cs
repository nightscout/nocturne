using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Nocturne.Gateway.Tests;

public sealed class RequestBodyLimitTests
{
    // Reads the whole body and answers with its length.
    private static void MapUpload(WebApplication destination) =>
        destination.MapPost("/upload", async (HttpRequest request) =>
        {
            using var buffer = new MemoryStream();
            await request.Body.CopyToAsync(buffer);
            return Results.Text(buffer.Length.ToString());
        });

    private static IReadOnlyDictionary<string, string?> CatchAll(Uri destination) =>
        new Dictionary<string, string?>
        {
            ["ReverseProxy:Routes:upload:ClusterId"] = "destination",
            ["ReverseProxy:Routes:upload:Match:Path"] = "/{**catch-all}",
            ["ReverseProxy:Clusters:destination:Destinations:d:Address"] = destination.ToString(),
        };

    [Fact]
    public async Task Kestrel_limits_are_the_relaxed_body_rate_and_the_default_body_size()
    {
        await using var fixture = await GatewayFixture.StartAsync(MapUpload, CatchAll);

        var limits = fixture.Gateway.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits;

        limits.MinRequestBodyDataRate.Should().NotBeNull();
        limits.MinRequestBodyDataRate!.BytesPerSecond.Should().Be(100);
        limits.MinRequestBodyDataRate.GracePeriod.Should().Be(TimeSpan.FromSeconds(60));
        limits.MaxRequestBodySize.Should().Be(30_000_000);
    }

    // A phone sends the start of an upload, then stalls. Under Kestrel's default (240 B/s after
    // 5 s) this 2 KB head and 10 s stall ends in a 408 about 8 s in.
    [Fact]
    public async Task Upload_that_stalls_for_10_seconds_after_2_KB_reaches_the_destination()
    {
        const int head = 2_000;
        const int total = 500_000;
        await using var fixture = await GatewayFixture.StartAsync(MapUpload, CatchAll);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        using var response = await client.PostAsync(
            new Uri(fixture.GatewayUri, "/upload"),
            new StallingContent(head, TimeSpan.FromSeconds(10), total));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be(total.ToString());
    }

    // The production grace period is 60 s, so this uses the same rate with a 2 s grace period:
    // after it 100 sent bytes allow no further silence.
    [Fact]
    public async Task Body_that_stops_arriving_is_ended()
    {
        await using var fixture = await GatewayFixture.StartAsync(
            MapUpload,
            CatchAll,
            new MinDataRate(bytesPerSecond: 100, gracePeriod: TimeSpan.FromSeconds(2)));
        using var socket = new TcpClient();
        await socket.ConnectAsync(fixture.GatewayUri.Host, fixture.GatewayUri.Port);
        var stream = socket.GetStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "POST /upload HTTP/1.1\r\n" +
            $"Host: {fixture.GatewayUri.Authority}\r\n" +
            "Content-Length: 500000\r\n\r\n"));
        await stream.WriteAsync(new byte[100]);
        var response = await ReadToEndAsync(stream, timeout.Token);

        response.Should().StartWith("HTTP/1.1 408 ");
    }

    // Refused on the declared length alone, before any of the body is read.
    [Fact]
    public async Task Body_larger_than_the_size_limit_is_refused()
    {
        await using var fixture = await GatewayFixture.StartAsync(MapUpload, CatchAll);
        using var socket = new TcpClient();
        await socket.ConnectAsync(fixture.GatewayUri.Host, fixture.GatewayUri.Port);
        var stream = socket.GetStream();

        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "POST /upload HTTP/1.1\r\n" +
            $"Host: {fixture.GatewayUri.Authority}\r\n" +
            $"Content-Length: {GatewayHost.MaxRequestBodySize + 1}\r\n\r\n"));
        var buffer = new byte[256];
        var read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        Encoding.ASCII.GetString(buffer, 0, read).Should().StartWith("HTTP/1.1 413 ");
    }

    private static async Task<string> ReadToEndAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var received = new StringBuilder();
        var buffer = new byte[1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            received.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        return received.ToString();
    }

    /// <summary>Sends <c>head</c> bytes, waits, then sends the rest.</summary>
    private sealed class StallingContent(int head, TimeSpan stall, int total) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(new byte[head]);
            await stream.FlushAsync();
            await Task.Delay(stall);
            await stream.WriteAsync(new byte[total - head]);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = total;
            return true;
        }
    }
}
