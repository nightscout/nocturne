using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Connectors.Glooko;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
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
[ErrorEnvelope]
public class GlookoModeController(IGlookoModeChange mode) : ControllerBase
{
    /// <summary>
    /// Get the mode in use and what a change to the mode of the saved settings does.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpGet]
    [RemoteQuery]
    [RequireScope(Scope.ConnectorsRead)]
    [ProducesResponseType(typeof(GlookoModeStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<GlookoModeStatus>> GetGlookoMode(CancellationToken cancellationToken = default) =>
        Ok(await mode.DescribeAsync(unsaved: null, cancellationToken));

    /// <summary>
    /// Get what a change to settings does before they are saved. A read: a POST only so the settings travel in the body.
    /// </summary>
    /// <param name="settings">The settings as the connector form sends them. One that is left out is the saved one.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpPost("describe")]
    [RemoteQuery]
    [RequireScope(Scope.ConnectorsRead)]
    [ProducesResponseType(typeof(GlookoModeStatus), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<GlookoModeStatus>> DescribeGlookoMode(
        [FromBody] JsonDocument settings, CancellationToken cancellationToken = default) =>
        settings.RootElement.ValueKind is JsonValueKind.Object
            ? Ok(await mode.DescribeAsync(settings, cancellationToken))
            : Problem(detail: "The settings must be an object.", statusCode: StatusCodes.Status400BadRequest);

    /// <summary>
    /// Confirm the mode of the saved settings: delete the records it reads again, so that the next sync reads them in it.
    /// Nothing is deleted when Glooko refuses the sign-in, the connector is off or the settings ask for another mode or
    /// other types than the request.
    /// </summary>
    /// <param name="request">The mode and the types the person was asked about.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpPost("confirm")]
    [RemoteCommand(Invalidates = ["GetGlookoMode", "Services_GetServicesOverview", "Services_GetConnectorDataSummary"])]
    [RequireScope(Scope.TenantSettings)]
    [EnableRateLimiting(ServiceRegistrationExtensions.ConnectorVerifyRateLimitPolicy)]
    [ProducesResponseType(typeof(GlookoModeConfirmation), StatusCodes.Status200OK)]
    public async Task<ActionResult<GlookoModeConfirmation>> ConfirmGlookoMode(
        [FromBody] ConfirmGlookoModeRequest request, CancellationToken cancellationToken = default) =>
        Ok(new GlookoModeConfirmation(await mode.ConfirmAsync(request.Mode, request.Types, cancellationToken)));
}

/// <param name="Mode">The mode the person was asked about, <see cref="GlookoModeStatus.Asked"/>.</param>
/// <param name="Types">The types the person was asked about, <see cref="GlookoModeStatus.DeletesTypes"/>.</param>
public sealed record ConfirmGlookoModeRequest(
    [property: JsonConverter(typeof(JsonStringEnumConverter<GlookoReadMode>)), JsonRequired] GlookoReadMode Mode,
    [property: JsonRequired] IReadOnlyList<SyncDataType> Types);

/// <param name="Outcome">What became of the change.</param>
public sealed record GlookoModeConfirmation(GlookoModeChangeOutcome Outcome);
