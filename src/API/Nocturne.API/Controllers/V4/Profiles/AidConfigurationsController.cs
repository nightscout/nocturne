using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.AidConfigurations;
using OpenApi.Remote.Attributes;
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
    private const int MaxPeriods = 1000;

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
    [RemoteQuery]
    [RequireScope(Scope.TherapyRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(AidConfigurationHistory), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AidConfigurationHistory>> GetAidConfigurations(
        [FromServices] AidConfigurationHistoryReader history,
        [FromServices] TimeProvider time,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = MaxPeriods,
        CancellationToken ct = default)
    {
        var end = to?.AsUtc() ?? time.GetUtcNow().UtcDateTime;
        if (from is null && end < DateTime.MinValue + DefaultWindow)
            return this.BadRequestProblem("to is out of range");
        var start = from?.AsUtc() ?? end - DefaultWindow;
        if (start > end)
            return this.BadRequestProblem("from must not be after to");

        return Ok(await history.GetAsync(
            start, end, Math.Clamp(V4ReadLimits.ClampLimit(limit), 1, MaxPeriods), HttpContext.IsCallerHistoryClamped(), ct));
    }

    /// <summary>
    /// The configurations that ran in each of two windows, and what the last one known in the second has other than the
    /// last one known in the first.
    /// </summary>
    /// <param name="history">The history.</param>
    /// <param name="aFrom">Start of the first window.</param>
    /// <param name="aTo">End of the first window.</param>
    /// <param name="bFrom">Start of the second window.</param>
    /// <param name="bTo">End of the second window.</param>
    /// <param name="ct">Cancels the operation.</param>
    [HttpGet("comparison")]
    [RemoteQuery]
    [RequireScope(Scope.TherapyRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(AidConfigurationComparison), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AidConfigurationComparison>> CompareAidConfigurations(
        [FromServices] AidConfigurationHistoryReader history,
        [FromQuery, BindRequired] DateTime aFrom,
        [FromQuery, BindRequired] DateTime aTo,
        [FromQuery, BindRequired] DateTime bFrom,
        [FromQuery, BindRequired] DateTime bTo,
        CancellationToken ct = default)
    {
        var a = (From: aFrom.AsUtc(), To: aTo.AsUtc());
        var b = (From: bFrom.AsUtc(), To: bTo.AsUtc());
        if (a.From > a.To || b.From > b.To)
            return this.BadRequestProblem("from must not be after to");

        return Ok(await history.CompareAsync(a, b, MaxPeriods, HttpContext.IsCallerHistoryClamped(), ct));
    }
}
