using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Models;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Platform;

/// <summary>
/// System status as JSON, plus a health check. The Nightscout-compatible status is at
/// <c>/api/v1/status</c>.
/// </summary>
/// <seealso cref="IStatusService"/>
[ApiController]
[Tags("Platform")]
[Route("api/v4/[controller]")]
[Produces("application/json")]
[AllowAnonymous]
public class StatusController : ControllerBase
{
    private readonly IStatusService _statusService;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly ILogger<StatusController> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="StatusController"/>.
    /// </summary>
    /// <param name="statusService">Service providing system status information.</param>
    /// <param name="tenantAccessor">Accessor for the tenant this request resolved to, if any.</param>
    /// <param name="logger">Logger instance.</param>
    public StatusController(
        IStatusService statusService,
        ITenantAccessor tenantAccessor,
        ILogger<StatusController> logger)
    {
        _statusService = statusService;
        _tenantAccessor = tenantAccessor;
        _logger = logger;
    }

    /// <summary>
    /// Get detailed system status information
    /// </summary>
    /// <returns>Comprehensive system status including settings, api status, and server information</returns>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(StatusResponse), 200)]
    public async Task<ActionResult<StatusResponse>> GetStatus()
    {
        _logger.LogDebug(
            "V4 Status endpoint requested from {RemoteIpAddress}",
            HttpContext.GetClientAddress()
        );

        try
        {
            var status = await _statusService.GetSystemStatusAsync();

            // Mutating the service's cached document is safe only because that cache is keyed per
            // tenant, so every request stamps the same value. The web app reads this field to tell
            // an apex that auto-resolved its sole tenant from one that resolved nothing; both come
            // back as a normal response (the tenantless case is a "setup_required" document, not a
            // throw), so the field has to be right here and on the error path below.
            status.TenantSlug = _tenantAccessor.Context?.Slug;

            _logger.LogDebug("Successfully generated V4 status response");

            return Ok(status);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating V4 status response");

            // Return minimal status response even on error to maintain compatibility
            return Ok(
                new StatusResponse
                {
                    Status = "error",
                    Name = "Nocturne",
                    Version = ApplicationConstants.NightscoutApi.CompatibleVersion,
                    NocturneVersion = AppVersion.Current,
                    ServerTime = DateTime.UtcNow,
                    TenantSlug = _tenantAccessor.Context?.Slug,
                }
            );
        }
    }

    /// <summary>
    /// Whether this server answers, readable from any origin
    /// </summary>
    /// <remarks>
    /// The documentation site calls it from the reader's browser to test the reader's own server.
    /// See <see cref="StatusProbeCorsPolicy"/>.
    /// </remarks>
    [HttpGet("probe")]
    [AllowDuringSetup]
    [ProducesResponseType(typeof(StatusProbeResponse), 200)]
    public ActionResult<StatusProbeResponse> GetProbe() =>
        Ok(new StatusProbeResponse
        {
            Name = "Nocturne",
            Version = AppVersion.Current,
        });

    /// <summary>
    /// Get a simple health check status
    /// </summary>
    /// <returns>Simple ok/error status</returns>
    [HttpGet("health")]
    [ProducesResponseType(typeof(object), 200)]
    public IActionResult GetHealthStatus()
    {
        return Ok(new { status = "ok", timestamp = DateTimeOffset.UtcNow });
    }
}
