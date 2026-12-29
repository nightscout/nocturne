using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models.Analytics;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Finds clusters of implausible CGM readings and the hypoglycemia events they may have caused,
/// over a time window.
/// </summary>
/// <remarks>
/// Read-only, post-hoc analysis: it computes on the existing deduplicated glucose and insulin
/// streams and persists nothing. See <see cref="ISensorIntegrityService"/> and
/// <see cref="SensorIntegrityDetector"/>.
/// </remarks>
/// <seealso cref="ISensorIntegrityService"/>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/sensor-integrity")]
[Produces("application/json")]
[RequireScope(Scope.ReportsRead)]
public class SensorIntegrityController : ControllerBase
{
    /// <summary>A low more than a day after a cluster does not come from the insulin given in it.</summary>
    private const double MaxWindowHours = 24;

    private readonly ISensorIntegrityService _sensorIntegrityService;

    public SensorIntegrityController(ISensorIntegrityService sensorIntegrityService)
    {
        _sensorIntegrityService = sensorIntegrityService;
    }

    /// <summary>
    /// Analyze a UTC window for sensor-integrity clusters and cluster-linked hypo events.
    /// </summary>
    /// <param name="startDate">Inclusive UTC start of the window.</param>
    /// <param name="endDate">Exclusive UTC end of the window.</param>
    /// <param name="source">Optional data source filter; omitted analyzes the combined stream.</param>
    /// <param name="bySource">When <c>true</c>, also return a per-data-source breakdown.</param>
    /// <param name="minConfidence">Minimum cluster confidence for a hypo event to be reported.</param>
    /// <param name="requireInsulin">When <c>true</c>, only report hypo events with insulin dosed during the cluster. Needs treatments.read.</param>
    /// <param name="hypoThresholdMgdl">Glucose level (mg/dL) below which a reading counts as hypo.</param>
    /// <param name="windowHours">Hours after a cluster to search for a hypo nadir.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The sensor-integrity report for the window.</returns>
    [HttpGet]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    public async Task<ActionResult<SensorIntegrityReport>> Analyze(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] string? source = null,
        [FromQuery] bool bySource = false,
        [FromQuery] ClusterConfidence minConfidence = ClusterConfidence.Medium,
        [FromQuery] bool requireInsulin = false,
        [FromQuery] double hypoThresholdMgdl = 70.0,
        [FromQuery] double windowHours = 3.0,
        CancellationToken cancellationToken = default)
    {
        if (this.RejectEmptyDateRange(startDate, endDate) is { } empty)
            return empty;

        if (this.RejectDateSpan(startDate, endDate) is { } overlong)
            return overlong;

        if (windowHours is not (>= 0 and <= MaxWindowHours))
            return this.BadRequestProblem($"windowHours must be between 0 and {MaxWindowHours}.");

        // Which events remain says when insulin was given.
        var grantedScopes = HttpContext.GetGrantedScopes();
        if (requireInsulin && !Scope.Satisfies(grantedScopes, Scope.TreatmentsRead))
            return this.ForbiddenForScope(Scope.TreatmentsRead);

        var hypoOptions = new HypoEventOptions
        {
            MinConfidence = minConfidence,
            RequireInsulin = requireInsulin,
            HypoThresholdMgdl = hypoThresholdMgdl,
            WindowHours = windowHours,
        };

        var report = await _sensorIntegrityService.AnalyzeAsync(
            startDate, endDate, source, bySource, hypoOptions, config: null, cancellationToken);

        return Ok(ReportRecordsReadScopeGuard.Redact(report, grantedScopes));
    }

    /// <summary>
    /// The glucose readings of a UTC window that <see cref="Analyze"/> looks for clusters in, oldest first, for the
    /// chart the clusters are drawn on. Each reading says whether readings are missing before it.
    /// </summary>
    /// <param name="startDate">Inclusive UTC start of the window.</param>
    /// <param name="endDate">Exclusive UTC end of the window.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The readings of the window.</returns>
    [HttpGet("trace")]
    [RequireScope(Scope.GlucoseRead)]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    public async Task<ActionResult<IReadOnlyList<SensorIntegrityReading>>> GetTrace(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        CancellationToken cancellationToken = default)
    {
        if (this.RejectEmptyDateRange(startDate, endDate) is { } empty)
            return empty;

        if (this.RejectDateSpan(startDate, endDate) is { } overlong)
            return overlong;

        return Ok(await _sensorIntegrityService.ReadTraceAsync(startDate, endDate, cancellationToken));
    }
}
