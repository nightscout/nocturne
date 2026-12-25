using Microsoft.AspNetCore.SignalR;
using Nocturne.Core.Models;

namespace Nocturne.API.Hubs;

/// <summary>
/// The one way to send to hub clients, so every event has a <see cref="HubEvent"/> member and every
/// generated client knows its name.
/// </summary>
public static class HubEventExtensions
{
    public static Task SendEventAsync(
        this IClientProxy clients, HubEvent hubEvent, object?[] args, CancellationToken ct = default) =>
        clients.SendCoreAsync(EnumWireNames<HubEvent>.Of(hubEvent), args, ct);
}
