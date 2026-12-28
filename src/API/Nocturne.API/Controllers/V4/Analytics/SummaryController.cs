using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Widget;
using Nocturne.API.Services.Glucose;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Compact summary for widgets and small displays, such as watch faces and mobile widgets. Returns
/// current glucose, IOB, COB, active tracker states and alarm status in one response.
/// </summary>
/// <remarks>
/// Returns a compact <see cref="V4SummaryResponse"/> that aggregates current glucose,
/// insulin-on-board (IOB), carbs-on-board (COB), active tracker states, and alarm status
/// into a single low-latency response.
///
/// The optional <c>hours</c> query parameter controls how many hours of glucose history
/// are included in the response; set it to <c>0</c> (the default) to retrieve only the
/// most recent reading. Setting <c>includePredictions</c> to <c>true</c> appends the
/// configured prediction curve (see <see cref="IPredictionService"/>).
///
/// The alarm is the open alert of a warning or critical rule that sounds now, else one that is acknowledged or
/// silenced. It needs <c>alerts.read</c>. When <c>alarmKnown</c> is false, no alarm does not mean that none is active.
///
/// A public share link that shares glucose, treatments or device data reads it too, with fewer values: no
/// trackers, alarm or predictions, no names of devices, profiles or insulins, a basal only from a pump record,
/// and IOB and COB only as a device reported them. Any other caller without a credential receives
/// <c>401 Unauthorized</c>.
/// </remarks>
/// <seealso cref="IWidgetSummaryService"/>
/// <seealso cref="V4SummaryResponse"/>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/summary")]
[Produces("application/json")]
[ErrorEnvelope]
public class SummaryController : ControllerBase
{
    public const int MinHours = 0;
    public const int MaxHours = 7 * 24;

    private readonly IWidgetSummaryService _widgetSummaryService;
    private readonly ILogger<SummaryController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SummaryController"/> class.
    /// </summary>
    /// <param name="widgetSummaryService">The widget summary service</param>
    /// <param name="logger">The logger</param>
    public SummaryController(
        IWidgetSummaryService widgetSummaryService,
        ILogger<SummaryController> logger
    )
    {
        _widgetSummaryService = widgetSummaryService;
        _logger = logger;
    }

    /// <summary>
    /// Get widget-friendly summary data including current glucose, IOB, COB, trackers, and alarm state.
    /// </summary>
    /// <param name="hours">Number of hours of glucose history to include (default 0 for current reading only)</param>
    /// <param name="includePredictions">Whether to include predicted glucose values (default false)</param>
    /// <returns>Widget summary response with aggregated diabetes management data</returns>
    [HttpGet]
    [RemoteQuery]
    [RequireScope(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead, Scope.AlertsRead)]
    [ProducesResponseType(typeof(V4SummaryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<V4SummaryResponse>> GetSummary(
        [FromQuery, Range(MinHours, MaxHours)] int hours = 0,
        [FromQuery] bool includePredictions = false
    )
    {
        var scopes = HttpContext.GetGrantedScopes();
        var isShare = HttpContext.IsShareAccess();
        if (!WidgetSummaryReadScopeGuard.Admits(scopes, isShare))
        {
            return this.ForbiddenForAnyScope(WidgetSummaryReadScopeGuard.ShareAdmissionScopes);
        }

        _logger.LogDebug(
            "V4 Summary requested with hours={Hours}, includePredictions={IncludePredictions}",
            hours,
            includePredictions
        );

        var summary = await _widgetSummaryService.GetSummaryAsync(
            hours,
            includePredictions,
            WidgetSummaryReadScopeGuard.ReadsAlarm(scopes, isShare)
                ? new SummaryAlarmViewer(HttpContext.GetSubjectId())
                : null,
            Scope.Satisfies(scopes, Scope.TherapyRead),
            HttpContext.RequestAborted
        );

        if (isShare)
        {
            return Ok(WidgetSummaryReadScopeGuard.ShareView(summary, scopes));
        }

        var redacted = WidgetSummaryReadScopeGuard.Redact(summary, scopes);
        if (!TrackerReadAccess.Allows(HttpContext))
            redacted.Trackers = [];

        return Ok(redacted);
    }
}
