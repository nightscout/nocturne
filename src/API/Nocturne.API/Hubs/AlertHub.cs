using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Validators.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Hubs;

/// <summary>
/// SignalR hub for the new alert engine. Clients subscribe to receive alert events
/// (dispatch, resolved, acknowledged) and can acknowledge all active excursions.
/// Mounted at /hubs/alerts — the legacy AlarmHub remains at /hubs/alarms for compat.
/// </summary>
// The handshake is anonymous so it does not gate on the HTTP fallback authorization policy; this hub
// has no in-band handshake method, so callers must present a credential on the HTTP upgrade request.
// The hub endpoint is internet-reachable (the cloud gateway publishes /hubs/**), so authorization
// happens per method in HubAuthorizationFilter.
[AllowAnonymous]
public class AlertHub : TenantAwareHub
{
    /// <summary>
    /// Subscribe the calling connection to alert events for the current tenant.
    /// </summary>
    // alert-subscribers carries every rule's dispatches, resolutions and acknowledgements for the
    // whole tenant, including the alert text and who acknowledged it, so it is not one data category
    // and a share-style credential is refused it.
    [HubScope(Scope.AlertsRead)]
    [HubTenantGroup]
    public async Task Subscribe()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, TenantGroup("alert-subscribers"));
    }

    /// <summary>
    /// Acknowledge ALL active excursions for the current tenant.
    /// This halts escalation but does not close excursions.
    /// </summary>
    /// <param name="acknowledgedBy">
    /// Recorded only when the connection's principal names no one; see
    /// <see cref="AcknowledgerExtensions.ResolveAcknowledger"/>.
    /// </param>
    [HubScope(Scope.AlertsReadWrite)]
    public Task Acknowledge(string acknowledgedBy) => AnswerAllAsync(acknowledgedBy, origin: null);

    /// <summary>
    /// As <see cref="Acknowledge"/>, for a client that also says which app sent it and when the person gave
    /// it. It takes the body of the HTTP endpoint and refuses what that endpoint refuses.
    /// </summary>
    // SignalR refuses a call with fewer arguments than the method has, and a hub method cannot be
    // overloaded, so a second argument on Acknowledge would break the clients that send only a name.
    [HubScope(Scope.AlertsReadWrite)]
    public Task AcknowledgeAll(AcknowledgeRequest? request)
    {
        if (request is null)
            throw new HubException("AcknowledgeAll needs a request.");

        var validation = new AcknowledgeRequestValidator().Validate(request);
        if (!validation.IsValid)
            throw new HubException(validation.ToString(" "));

        return AnswerAllAsync(request.AcknowledgedBy, request.Origin());
    }

    private async Task AnswerAllAsync(string? acknowledgedBy, AcknowledgementOrigin? origin)
    {
        var ackService = Context.GetHttpContext()!.RequestServices
            .GetRequiredService<IAlertAcknowledgementService>();

        var tenantId = TenantContext?.TenantId
            ?? throw new HubException("No tenant context resolved.");

        await ackService.AcknowledgeAllAsync(
            tenantId,
            (Context.User ?? new ClaimsPrincipal()).ResolveAcknowledger(acknowledgedBy),
            CancellationToken.None,
            origin);
    }
}
