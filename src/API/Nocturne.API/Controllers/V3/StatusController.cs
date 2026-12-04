using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Models;

namespace Nocturne.API.Controllers.V3;

/// <summary>
/// Nightscout V3 status: the system status, including authorization details, permissions, available collections
/// and supported API versions.
/// </summary>
/// <seealso cref="IStatusService"/>
/// <seealso cref="V3StatusResponse"/>
[ApiController]
[Tags("V3")]
[Route("api/v3/[controller]")]
public class StatusController : ControllerBase
{
    private readonly IStatusService _statusService;
    private readonly ILogger<StatusController> _logger;

    public StatusController(IStatusService statusService, ILogger<StatusController> logger)
    {
        _statusService = statusService;
        _logger = logger;
    }

    /// <summary>
    /// Get the current system status with extended V3 information.
    /// </summary>
    /// <returns>A <see cref="V3StatusResponse"/> containing authorization, permissions, and API version details.</returns>
    /// <response code="200">System status.</response>
    /// <response code="401">No credential, or one that was rejected.</response>
    /// <response code="500">The status could not be read.</response>
    [HttpGet]
    [NightscoutEndpoint("/api/v3/status")]
    [ErrorEnvelope(Message = ApplicationConstants.NightscoutApi.StorageError)]
    [ProducesResponseType(typeof(V3Envelope<V3StatusResponse>), 200)]
    [ProducesResponseType(500)]
    public async Task<ActionResult<V3Envelope<V3StatusResponse>>> GetStatus()
    {
        var status = await _statusService.GetV3SystemStatusAsync();

        _logger.LogDebug("Successfully generated V3 status response");

        return Ok(new V3Envelope<V3StatusResponse> { Result = status });
    }
}
