using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// <see cref="ApiIntegrationTestFixture.IsPortTaken"/> on what Kestrel itself throws for a port another process holds on
/// every loopback address of the machine.
/// </summary>
public class PortTakenTests
{
    [Fact]
    public async Task A_port_that_is_taken_before_the_bind_counts_as_taken()
    {
        var (port, holders) = Hold();
        try
        {
            holders.ForEach(h => h.Listen());

            ApiIntegrationTestFixture.IsPortTaken(await FailureOfStartAsync(port)).Should().BeTrue();
        }
        finally
        {
            holders.ForEach(h => h.Dispose());
        }
    }

    [Fact]
    public async Task A_port_that_is_taken_between_the_bind_and_the_listen_counts_as_taken()
    {
        var (port, holders) = Hold();
        try
        {
            var failure = await FailureOfStartAsync(port, endpoint =>
            {
                var bound = SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
                holders.Single(h => endpoint.Equals(h.LocalEndPoint)).Listen();
                return bound;
            });

            failure.InnerException.Should().BeOfType<AggregateException>();
            ApiIntegrationTestFixture.IsPortTaken(failure).Should().BeTrue();
        }
        finally
        {
            holders.ForEach(h => h.Dispose());
        }
    }

    /// <summary>One port bound on 127.0.0.1, and on ::1 where the machine has it, that nothing listens on yet.</summary>
    private static (int Port, List<Socket> Holders) Hold()
    {
        for (var attempt = 1; ; attempt++)
        {
            var holders = new List<Socket> { Bind(IPAddress.Loopback, 0) };
            var port = ((IPEndPoint)holders[0].LocalEndPoint!).Port;
            try
            {
                holders.Add(Bind(IPAddress.IPv6Loopback, port));
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < 20)
            {
                holders[0].Dispose();
                continue;
            }
            catch (SocketException ex) when (ex.SocketErrorCode != SocketError.AddressAlreadyInUse)
            {
                // The machine has no IPv6 loopback address.
            }

            return (port, holders);
        }
    }

    private static Socket Bind(IPAddress address, int port)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Bind(new IPEndPoint(address, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<IOException> FailureOfStartAsync(int port, Func<EndPoint, Socket>? bind = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(port));
        if (bind is not null)
            builder.Services.Configure<SocketTransportOptions>(options => options.CreateBoundListenSocket = bind);
        await using var app = builder.Build();
        return (await app.Awaiting(a => a.StartAsync()).Should().ThrowAsync<IOException>()).Which;
    }
}
