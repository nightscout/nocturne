using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Services.Telemetry;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Platform;

/// <summary>
/// Whether usage tracking is on for this server, for its privacy page, which is open to everybody.
/// </summary>
[ApiController]
[ErrorEnvelope]
[Tags("Platform")]
[Route("api/v4/telemetry")]
[Produces("application/json")]
[AllowAnonymous]
[AllowDuringSetup]
public class UsageTrackingController(UsageReportStore store) : ControllerBase
{
    /// <summary>Whether usage tracking is on. An administrator opts out on the platform admin page.</summary>
    [HttpGet("usage-tracking")]
    [RemoteQuery]
    [ProducesResponseType(typeof(UsageTrackingStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<UsageTrackingStatus>> GetUsageTracking(CancellationToken ct) =>
        Ok(new UsageTrackingStatus(await store.IsTrackingOnAsync(ct)));
}

public sealed record UsageTrackingStatus(bool On);
