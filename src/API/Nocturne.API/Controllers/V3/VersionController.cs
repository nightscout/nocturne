using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Models;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V3;

/// <summary>
/// Nightscout V3 version: the server version information. A client can read it without signing in.
/// </summary>
/// <remarks>
/// Provides 1:1 compatibility with the Nightscout v3 version endpoint.
/// </remarks>
/// <seealso cref="IStatusService"/>
/// <seealso cref="V3VersionResult"/>
[ApiController]
[Tags("V3")]
[Route("api/v3/[controller]")]
[AllowAnonymous]
public class VersionController : ControllerBase
{
    private readonly IStatusService _statusService;
    private readonly ILogger<VersionController> _logger;

    public VersionController(IStatusService statusService, ILogger<VersionController> logger)
    {
        _statusService = statusService;
        _logger = logger;
    }

    /// <summary>
    /// Get the current system version information.
    /// </summary>
    /// <returns>A <see cref="V3Envelope{T}"/> wrapping a <see cref="V3VersionResult"/>.</returns>
    /// <response code="200">Version information.</response>
    /// <response code="500">The version could not be read.</response>
    [HttpGet]
    [RemoteQuery]
    [NightscoutEndpoint("/api/v3/version")]
    [ErrorEnvelope(Message = ApplicationConstants.NightscoutApi.StorageError)]
    [ProducesResponseType(typeof(V3Envelope<V3VersionResult>), 200)]
    [ProducesResponseType(500)]
    public async Task<ActionResult<V3Envelope<V3VersionResult>>> GetVersion()
    {
        var status = await _statusService.GetV3SystemStatusAsync();

        _logger.LogDebug("Successfully returned version {Version}", status.Version);

        return Ok(
            new V3Envelope<V3VersionResult>
            {
                Result = new V3VersionResult
                {
                    Version = status.Version,
                    ApiVersion = status.ApiVersion,
                    SrvDate = status.SrvDate,
                    Storage = status.Storage,
                },
            }
        );
    }
}
