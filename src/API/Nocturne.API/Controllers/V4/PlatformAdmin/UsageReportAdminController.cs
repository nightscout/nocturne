using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Services.Telemetry;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.PlatformAdmin;

/// <summary>
/// The usage report this server sends to the Nocturne project once a day: the last one sent, and the
/// switch that opts out of usage tracking.
/// </summary>
[ApiController]
[ErrorEnvelope]
[Tags("PlatformAdmin")]
[Route("api/v4/admin/telemetry/usage-report")]
[Produces("application/json")]
[Authorize(Roles = "platform_admin")]
public class UsageReportAdminController(UsageReportStore store) : ControllerBase
{
    /// <summary>The switch, and the text of the last report that was sent, with its time.</summary>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(UsageReportStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<UsageReportStatus>> GetUsageReport(CancellationToken ct)
    {
        var state = await store.FindAsync(ct);
        return Ok(new UsageReportStatus(
            !await store.IsTrackingOnAsync(ct),
            state?.LastSentAt is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null,
            state?.LastReport));
    }

    /// <summary>
    /// Opts out of usage tracking or back in, from the next report on. Opted out, the report holds the
    /// fields that are always sent, and page views are counted only where the settings turn that on.
    /// </summary>
    [HttpPut("opt-out")]
    [RemoteCommand(Invalidates = ["GetUsageReport"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> SetUsageTrackingOptOut([FromBody] UsageTrackingOptOutRequest request, CancellationToken ct)
    {
        await store.SetTrackingAsync(!request.OptedOut, ct);
        return NoContent();
    }
}

/// <param name="OptedOut">Whether usage tracking is opted out of.</param>
/// <param name="LastSentAt">When the last report was delivered, or null when none was.</param>
/// <param name="LastReport">The body of that report, exactly as it was sent.</param>
public sealed record UsageReportStatus(bool OptedOut, DateTimeOffset? LastSentAt, string? LastReport);

public sealed class UsageTrackingOptOutRequest
{
    /// <summary>Whether to opt out.</summary>
    public required bool OptedOut { get; init; }
}
