using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.SignalR;
using Nocturne.API.Extensions;

namespace Nocturne.API.Hubs;

/// <summary>
/// SignalR hub filter that bounds how many connections one address holds with nobody signed in on them.
/// A connection that proved a credential on its upgrade request is never counted, and one that signs in
/// with a hub method is counted only until that method returns.
/// </summary>
public sealed class HubWaitingConnections : IHubFilter
{
    /// <summary>
    /// How many such connections one address may hold. A household, a clinic or a camp behind one address
    /// opens a few at a time, each only until its sign-in is answered. The socket.io bridge holds its
    /// clients to the same number (<c>waiting-connections.ts</c>).
    /// </summary>
    public const int MaxPerAddress = 200;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, IPAddress> _addresses = [];
    private readonly Dictionary<IPAddress, int> _counts = [];

    /// <inheritdoc />
    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        var connection = context.Context;
        if (connection.GetHttpContext() is not { } request || HubAuthorizationState.FromRequest(request) is not null)
        {
            await next(context);
            return;
        }

        if (!TryAdd(connection.ConnectionId, GroupOf(request.GetClientIpAddress())))
            throw new HubException("Connection rejected: too many connections of this address wait for a sign-in.");

        var connected = false;
        try
        {
            await next(context);
            connected = true;
        }
        finally
        {
            // SignalR reports no disconnect for a connection that a hub refused here.
            if (!connected)
                Release(connection.ConnectionId);
        }
    }

    /// <inheritdoc />
    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        try
        {
            return await next(invocationContext);
        }
        finally
        {
            var connection = invocationContext.Context;
            if (HubAuthorizationState.Granted(connection) is not null
                || HubAuthorizationState.Overview(connection) is not null)
            {
                Release(connection.ConnectionId);
            }
        }
    }

    /// <inheritdoc />
    public Task OnDisconnectedAsync(
        HubLifetimeContext context,
        Exception? exception,
        Func<HubLifetimeContext, Exception?, Task> next)
    {
        Release(context.Context.ConnectionId);
        return next(context, exception);
    }

    private bool TryAdd(string connectionId, IPAddress address)
    {
        lock (_gate)
        {
            var held = _counts.GetValueOrDefault(address);
            if (held >= MaxPerAddress)
                return false;

            _addresses[connectionId] = address;
            _counts[address] = held + 1;
            return true;
        }
    }

    private void Release(string connectionId)
    {
        lock (_gate)
        {
            if (!_addresses.Remove(connectionId, out var address))
                return;

            if (--_counts[address] == 0)
                _counts.Remove(address);
        }
    }

    /// <summary>What counts as one address: an IPv4 address, or the /64 network one IPv6 customer holds.</summary>
    private static IPAddress GroupOf(IPAddress? address)
    {
        if (address is null)
            return IPAddress.None;
        if (address.IsIPv4MappedToIPv6)
            return address.MapToIPv4();
        if (address.AddressFamily is not AddressFamily.InterNetworkV6)
            return address;

        var bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes);
    }
}
