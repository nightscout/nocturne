using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Nocturne.API.Tests.Integration.Infrastructure;

public class LoopbackPortTests
{
    /// <summary>IPv6 loopback, or a second IPv4 loopback address on a machine that lacks it.</summary>
    private static readonly IPAddress SecondAddress = HasIPv6Loopback() ? IPAddress.IPv6Loopback : IPAddress.Parse("127.0.0.2");

    private static readonly IPAddress[] Both = [IPAddress.Loopback, SecondAddress];

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_host_starts_on_another_port_when_its_port_is_taken(bool onFirst, bool onSecond)
    {
        using var taken = LoopbackPort.Reserve(
            [.. Both.Where((_, i) => i == 0 ? onFirst : onSecond)], () => 0);
        var candidates = new Queue<int>([taken.Number]);
        using var port = LoopbackPort.Reserve(Both, () => candidates.TryDequeue(out var next) ? next : 0);

        await using var app = await ServeAsync(port);

        port.Number.Should().NotBe(taken.Number);
        foreach (var address in Both)
            (await GetAsync(address, port.Number)).Should().Be("ours");
    }

    [Fact]
    public void A_held_port_cannot_be_bound_before_the_host_starts()
    {
        using var port = LoopbackPort.Reserve(Both, () => 0);

        foreach (var address in Both)
        {
            using var other = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            other.Invoking(s => s.Bind(new IPEndPoint(address, port.Number))).Should().Throw<SocketException>()
                .Which.SocketErrorCode.Should().Be(SocketError.AddressAlreadyInUse);
        }
    }

    [Fact]
    public void An_address_the_machine_lacks_is_left_out()
    {
        using var port = LoopbackPort.Reserve([IPAddress.Loopback, IPAddress.Parse("192.0.2.1")], () => 0);

        port.Number.Should().BePositive();
    }

    [Fact]
    public void A_port_that_stays_taken_is_given_up()
    {
        using var taken = LoopbackPort.Reserve([IPAddress.Loopback], () => 0);

        FluentActions.Invoking(() => LoopbackPort.Reserve([IPAddress.Loopback], () => taken.Number))
            .Should().Throw<SocketException>().Which.SocketErrorCode.Should().Be(SocketError.AddressAlreadyInUse);
    }

    /// <remarks>A container can support IPv6 and still have no ::1.</remarks>
    private static bool HasIPv6Loopback()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static async Task<WebApplication> ServeAsync(LoopbackPort port)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        port.HandOver(builder.Services);
        builder.WebHost.ConfigureKestrel(port.ListenOn);
        var app = builder.Build();
        app.MapGet("/", () => "ours");
        await app.StartAsync();
        return app;
    }

    private static async Task<string> GetAsync(IPAddress address, int port)
    {
        using var client = new HttpClient();
        return await client.GetStringAsync($"http://{new IPEndPoint(address, port)}/");
    }
}
