using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Analytics;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Glucose coverage at the time and now, and the gaps, for Data Quality.
/// </summary>
/// <remarks>
/// It says when the readings of each source arrived, which a share is not shown, so <c>[Authorize]</c> refuses one.
/// </remarks>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/glucose-gaps")]
[Produces("application/json")]
[Authorize]
[RequireScope(Scope.GlucoseRead)]
public class GlucoseGapsController(GlucoseGapsService gaps, TimeProvider time) : ControllerBase
{
    /// <summary>
    /// The share of a UTC window that glucose readings cover now and covered at the time, and the gaps that are still
    /// open or that late readings filled.
    /// </summary>
    /// <remarks>
    /// A caller limited to the last 24 hours gets the part of the window inside them: the readings before are hidden
    /// from it, not missing.
    /// </remarks>
    /// <param name="startDate">Inclusive UTC start of the window.</param>
    /// <param name="endDate">Exclusive UTC end of the window.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    [ErrorEnvelope]
    public async Task<ActionResult<GlucoseGapsReport>> GetGlucoseGaps(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        CancellationToken cancellationToken = default)
    {
        if ((this.RejectEmptyDateRange(startDate, endDate) ?? this.RejectDateSpan(startDate, endDate)) is { } rejected)
            return rejected;

        var from = startDate.AsUtc();
        if (HttpContext.IsCallerHistoryClamped())
            from = TimeBounds.Later(from, time.GetUtcNow().UtcDateTime - HistoryClamp.Window);
        return Ok(await gaps.GetAsync(from, endDate.AsUtc(), cancellationToken));
    }
}
