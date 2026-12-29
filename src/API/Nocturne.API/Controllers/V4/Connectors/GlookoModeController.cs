using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Connectors.Glooko;
using Nocturne.Core.Models.Authorization;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Connectors;

/// <summary>
/// The sync mode of the Glooko connector. A change of it deletes the records that the new mode reads again, so a mode that
/// the settings ask for waits here until a person confirms it.
/// </summary>
[ApiController]
[System.ComponentModel.DisplayName("Glooko Sync Mode")]
[Tags("Connectors")]
[Route("api/v4/connectors/glooko/mode")]
[Produces("application/json")]
[Authorize]
[DenyDemoSubject]
public class GlookoModeController(IGlookoModeChange mode) : ControllerBase
{
    /// <summary>
    /// Get the mode in use and what a change to the mode of the settings does. Give the two settings to describe a change
    /// before they are saved.
    /// </summary>
    /// <param name="useV3Api">The setting "use V3 API" to describe, or none for the stored one.</param>
    /// <param name="useSsv2Sync">The setting "use granular sync" to describe, or none for the stored one.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpGet]
    [RemoteQuery]
    [RequireScope(Scope.ConnectorsRead)]
    [ProducesResponseType(typeof(GlookoModeStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<GlookoModeStatus>> GetGlookoMode(
        [FromQuery] bool? useV3Api = null, [FromQuery] bool? useSsv2Sync = null, CancellationToken cancellationToken = default) =>
        Ok(await mode.DescribeAsync(useV3Api, useSsv2Sync, cancellationToken));

    /// <summary>
    /// Confirm the mode of the saved settings: delete the records it reads again, and read them in it. Nothing is deleted
    /// when Glooko refuses the sign-in or the connector is off.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpPost("confirm")]
    [RemoteCommand(Invalidates = ["GetGlookoMode", "GetServicesOverview", "GetConnections", "GetActiveDataSources", "ConnectorStatus_GetStatus", "GetConnectorDataSummary"])]
    [RequireScope(Scope.TenantSettings)]
    [EnableRateLimiting(ServiceRegistrationExtensions.ConnectorVerifyRateLimitPolicy)]
    [ProducesResponseType(typeof(GlookoModeConfirmation), StatusCodes.Status200OK)]
    public async Task<ActionResult<GlookoModeConfirmation>> ConfirmGlookoMode(CancellationToken cancellationToken = default) =>
        Ok(new GlookoModeConfirmation(await mode.ConfirmAsync(cancellationToken)));
}

/// <param name="Outcome">What became of the change.</param>
public sealed record GlookoModeConfirmation(GlookoModeChangeOutcome Outcome);
