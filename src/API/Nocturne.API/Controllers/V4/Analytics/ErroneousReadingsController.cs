using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models.Analytics;
using Nocturne.Core.Models.Authorization;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Readings the sensor itself flagged, grouped into episodes, for Data Quality.
/// </summary>
/// <remarks>
/// Admitted on any category the report merges; <see cref="ErroneousReadingsReadScopeGuard"/> names
/// the ones it is built from.
/// </remarks>
/// <seealso cref="IErroneousReadingsService"/>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/erroneous-readings")]
[Produces("application/json")]
[RequireScope(Scope.GlucoseRead, Scope.TreatmentsRead)]
public class ErroneousReadingsController(IErroneousReadingsService erroneousReadings) : ControllerBase
{
    /// <summary>
    /// List the sensor-error episodes that start in a UTC window.
    /// </summary>
    /// <param name="startDate">Inclusive UTC start of the window.</param>
    /// <param name="endDate">Exclusive UTC end of the window.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet]
    [RemoteQuery]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    public async Task<ActionResult<ErroneousReadingsReport>> GetErroneousReadings(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        CancellationToken cancellationToken = default)
    {
        if ((this.RejectEmptyDateRange(startDate, endDate) ?? this.RejectDateSpan(startDate, endDate)) is { } rejected)
            return rejected;

        var categories = ErroneousReadingsReadScopeGuard.Categories(HttpContext.GetGrantedScopes());
        return Ok(await erroneousReadings.GetAsync(startDate, endDate, categories, cancellationToken));
    }
}
