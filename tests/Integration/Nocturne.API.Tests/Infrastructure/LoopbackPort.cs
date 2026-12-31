using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// A port of localhost for a host that must know it before it starts, held until Kestrel takes over its sockets.
/// </summary>
/// <remarks>
/// A port that is found, released and bound again can go to another process in between. The sockets listen from the
/// start, because on Linux two .NET sockets can bind one port for as long as neither listens.
/// </remarks>
internal sealed class LoopbackPort : IDisposable
{
    private const int Attempts = 20;

    private readonly List<Socket> _sockets;

    private LoopbackPort(int number, List<Socket> sockets)
    {
        Number = number;
        _sockets = sockets;
    }

    public int Number { get; }

    /// <summary>Holds one port on every loopback address of the machine.</summary>
    public static LoopbackPort Reserve() =>
        Reserve(Socket.OSSupportsIPv6 ? [IPAddress.Loopback, IPAddress.IPv6Loopback] : [IPAddress.Loopback], () => 0);

    /// <param name="addresses">The addresses to hold the port on. All but the first may be missing on the machine.</param>
    /// <param name="candidate">The port to try next, or 0 for one that is free on the first address.</param>
    internal static LoopbackPort Reserve(IReadOnlyList<IPAddress> addresses, Func<int> candidate)
    {
        for (var attempt = 1; ; attempt++)
        {
            var sockets = new List<Socket>();
            var port = candidate();
            try
            {
                foreach (var address in addresses)
                {
                    try
                    {
                        sockets.Add(Listen(address, port));
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressNotAvailable && sockets.Count > 0)
                    {
                        continue;
                    }

                    port = ((IPEndPoint)sockets[0].LocalEndPoint!).Port;
                }

                return new LoopbackPort(port, sockets);
            }
            catch (SocketException ex)
            {
                sockets.ForEach(s => s.Dispose());
                if (ex.SocketErrorCode != SocketError.AddressAlreadyInUse || attempt == Attempts)
                    throw;
            }
        }
    }

    private static Socket Listen(IPAddress address, int port)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Bind(new IPEndPoint(address, port));
            socket.Listen();
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Makes Kestrel serve on the held sockets, with <see cref="ListenOn"/>.</summary>
    public void HandOver(IServiceCollection services) =>
        services.Configure<SocketTransportOptions>(options =>
            options.CreateBoundListenSocket = endpoint => _sockets.Single(s => endpoint.Equals(s.LocalEndPoint)));

    public void ListenOn(KestrelServerOptions options)
    {
        foreach (var socket in _sockets)
            options.Listen((IPEndPoint)socket.LocalEndPoint!);
    }

    public void Dispose() => _sockets.ForEach(s => s.Dispose());
}
