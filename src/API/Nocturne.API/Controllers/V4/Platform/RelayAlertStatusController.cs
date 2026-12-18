using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Platform;

/// <summary>
/// Whether to show the caller that Nocturne Relay does not deliver alerts now, and where alerts go
/// instead. Shown to members who can read alerts, while a rule of the site has a channel on the relay.
/// </summary>
[ApiController]
[ErrorEnvelope]
[Tags("Platform")]
[Route("api/v4/relay/alert-status")]
[Authorize]
[DenyNoAccountViewer]
[Produces("application/json")]
public class RelayAlertStatusController(
    IRelayChannelGate relay,
    IAlertRepository alerts,
    IRelayFallbackChannels fallbackChannels,
    ITenantAccessor tenant) : ControllerBase
{
    [HttpGet]
    [RequireScope(Scope.AlertsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(RelayAlertStatusResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<RelayAlertStatusResponse>> GetRelayAlertStatus(CancellationToken ct)
    {
        if (tenant.TenantId == Guid.Empty)
            return Ok(new RelayAlertStatusResponse());

        var current = await relay.HealthAsync(ct);
        if (!current.AnyRelayed || current.Delivers || current.State == RelayHealthState.NotConnected)
            return Ok(new RelayAlertStatusResponse());

        var rules = await alerts.GetRulesAsync(ct);
        if (!rules.Any(r => r.IsEnabled && r.Channels.Any(c => current.IsRelayed(c.ChannelType))))
            return Ok(new RelayAlertStatusResponse());

        var fallback = await fallbackChannels.ChannelsAsync(tenant.TenantId, ct);
        return Ok(new RelayAlertStatusResponse
        {
            Show = true,
            Hold = current.Hold,
            Since = current.DownSince,
            FallbackChannels = [.. fallback.Select(c => c.ChannelType).Where(t => !current.IsRelayed(t)).Distinct()],
        });
    }
}

/// <summary>Whether Nocturne Relay does not deliver the site's alerts now, and where they go instead.</summary>
public sealed class RelayAlertStatusResponse
{
    public bool Show { get; init; }

    /// <summary>Why the relay does not deliver.</summary>
    public RelayHold Hold { get; init; }

    /// <summary>Since when the relay is not reachable, when that is why.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>The kinds of channel alerts go to instead.</summary>
    public List<ChannelType> FallbackChannels { get; init; } = [];
}
