using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Models;
using Nocturne.API.Services.Connectors;
using Nocturne.Core.Models.Authorization;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4;

/// <summary>
/// Health and status of the data connectors. Read the state of each connector.
/// </summary>
/// <remarks>
/// Connector status is maintained by <see cref="IConnectorHealthService"/>, which tracks
/// the last-seen timestamp and error state for each connector (Dexcom, Glooko, Libre, etc.).
/// This endpoint backs the connector settings screen's health indicators; no patient-facing
/// dashboard reads it.
/// </remarks>
/// <seealso cref="IConnectorHealthService"/>
[Authorize]
// Reports the outcome of a fetch to a tenant-configured host — the readback half of the
// request-forgery shape gated on ConfigurationController.
[DenyDemoSubject]
[ApiController]
[Tags("Connectors")]
[Route("api/v4/connectors")]
public class ConnectorStatusController : ControllerBase
{
    private readonly IConnectorHealthService _healthService;
    private readonly IConnectorUnreadRecords _unreadRecords;
    private readonly ILogger<ConnectorStatusController> _logger;

    public ConnectorStatusController(
        IConnectorHealthService healthService,
        IConnectorUnreadRecords unreadRecords,
        ILogger<ConnectorStatusController> logger
    )
    {
        _healthService = healthService;
        _unreadRecords = unreadRecords;
        _logger = logger;
    }

    /// <summary>
    /// Gets the current status and metrics for all registered connectors
    /// </summary>
    [HttpGet("status")]
    [RequireScope(Scope.ConnectorsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(IEnumerable<ConnectorStatusDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<ConnectorStatusDto>>> GetStatus(
        CancellationToken cancellationToken
    )
    {
        _logger.LogDebug("Fetching connector statuses");
        var statuses = await _healthService.GetConnectorStatusesAsync(cancellationToken);
        return Ok(statuses.Select(status => ConnectorStateReadScopeGuard.Redact(status, HttpContext)).ToList());
    }

    /// <summary>
    /// Dismisses the note on what a connector could not read, for every member. A record that a later sync cannot read
    /// brings a new note; a dismissed one does not, however often the source sends it.
    /// </summary>
    /// <param name="connectorId">Connector ID (e.g., "glooko", "nightscout").</param>
    /// <param name="request">Names the note as it was read.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost("{connectorId}/unread/dismiss")]
    [RequireScope(Scope.ConnectorsReadWrite)]
    [RemoteCommand(Invalidates = ["GetStatus"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DismissUnread(
        string connectorId, [FromBody] DismissUnreadRecordsRequest request, CancellationToken cancellationToken)
    {
        await _unreadRecords.DismissAsync(connectorId, request.Through.UtcDateTime, cancellationToken);
        return NoContent();
    }
}
