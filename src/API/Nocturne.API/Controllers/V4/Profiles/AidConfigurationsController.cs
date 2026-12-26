using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.AidConfigurations;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Profiles;

/// <summary>
/// What the AID app of a person was running, and when: version, plugins, pump driver and the settings that change
/// dosing. Filled from what AAPS uploads.
/// </summary>
/// <remarks>Never response-cached, as <see cref="ProfileActivationsController"/> is not.</remarks>
[ApiController]
[Tags("Profiles")]
[Route("api/v4/profile/aid-configurations")]
[Authorize]
[Produces("application/json")]
[ErrorEnvelope]
public class AidConfigurationsController : ControllerBase
{
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromDays(30);

    /// <summary>
    /// The configurations that ran during the window, and the parts of it in which none is known, such as when AAPS 4.0
    /// uploads to a Nightscout site that Nocturne reads.
    /// </summary>
    /// <param name="history">The history.</param>
    /// <param name="time">The clock.</param>
    /// <param name="from">Window start; 30 days before <paramref name="to"/> when omitted.</param>
    /// <param name="to">Window end; now when omitted.</param>
    /// <param name="limit">
    /// The most periods to read, 1 to 1000. A configuration has one, and another after each silence of more than a day.
    /// With more, the newest are read and the answer's <c>from</c> says where they start.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    [HttpGet]
    [RequireScope(Scope.TherapyRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(AidConfigurationHistory), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AidConfigurationHistory>> GetAidConfigurations(
        [FromServices] AidConfigurationHistoryReader history,
        [FromServices] TimeProvider time,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = 1000,
        CancellationToken ct = default)
    {
        var end = to?.AsUtc() ?? time.GetUtcNow().UtcDateTime;
        if (from is null && end < DateTime.MinValue + DefaultWindow)
            return this.BadRequestProblem("to is out of range");
        var start = from?.AsUtc() ?? end - DefaultWindow;
        if (start > end)
            return this.BadRequestProblem("from must not be after to");

        return Ok(await history.GetAsync(
            start, end, Math.Clamp(V4ReadLimits.ClampLimit(limit), 1, 1000), HttpContext.IsCallerHistoryClamped(), ct));
    }
}
