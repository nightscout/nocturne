using Microsoft.AspNetCore.SignalR;
using Nocturne.API.Hubs;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Alerts.Providers;

/// <summary>
/// Delivers alert payloads to a specific Home Assistant instance via the
/// HomeAssistantHub's per-instance SignalR group.
/// </summary>
internal sealed class HomeAssistantProvider(
    IHubContext<HomeAssistantHub> hubContext,
    HomeAssistantConnections connections,
    ILogger<HomeAssistantProvider> logger)
{
    /// <summary>
    /// The reason a delivery records when no instance of its destination was connected. It and
    /// <see cref="SendFailedPrefix"/> are the transport failures <see cref="HomeAssistantHub"/> sends
    /// again when the instance connects. Every other failed row was not sent by design, such as a
    /// channel that stopped or a row a resend settled.
    /// </summary>
    internal const string NotConnected = "No Home Assistant instance connected";

    /// <summary>The start of the reason a delivery records when its send threw (<see cref="SendFailed"/>).</summary>
    internal const string SendFailedPrefix = "Home Assistant send failed: ";

    /// <summary>The reason a delivery records when its send threw, such as a connection that dropped mid-send.</summary>
    internal static string SendFailed(Exception ex) => SendFailedPrefix + ex.Message;

    /// <summary>
    /// Sends an alert payload to the HA instance identified by <paramref name="destination"/>
    /// (the OAuth client ID). Targets the SignalR group "ha:{destination}" within the tenant.
    /// Returns <c>true</c> if the instance is connected and the message was sent;
    /// <c>false</c> if no connection is registered for the instance, although one of a member who only reads alerts
    /// (<see cref="HomeAssistantHub.Subscribe"/>) still receives it.
    /// </summary>
    public async Task<bool> SendAsync(Guid tenantId, string destination, AlertPayload payload, CancellationToken ct)
    {
        var connected = connections.IsConnected(tenantId, destination);
        var group = TenantAwareHub.FormatTenantGroup(tenantId.ToString(), $"ha:{destination}");

        await hubContext.Clients.Group(group)
            .SendEventAsync(HubEvent.AlertDispatch, new object[] { payload }, ct);

        logger.LogDebug(
            "HA alert dispatched to instance {Destination} for alert instance {InstanceId}, connected: {Connected}",
            destination, payload.InstanceId, connected);

        return connected;
    }
}
