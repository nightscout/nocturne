using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.ChartData;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Chart data for the dashboard glucose chart, returned in one response: glucose readings,
/// IOB and COB series, basal delivery, treatment markers, state spans, system events and tracker markers.
/// </summary>
/// <remarks>
/// Responses are cached for 60 seconds in the caller's own client cache, so a browser that
/// reconnects does not force a recalculation. The cache is deliberately private:
/// <see cref="ChartDataReadScopeGuard"/> makes the body depend on the caller's scopes, and the
/// shared response cache keys only on host, query and <c>Cookie</c>, so a credential that presents
/// neither a cookie nor an <c>Authorization</c> header — the legacy <c>api-secret</c> header —
/// would otherwise be served another credential's unredacted body.
/// </remarks>
/// <seealso cref="IChartDataService"/>
/// <seealso cref="DashboardChartData"/>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/[controller]")]
[Produces("application/json")]
public class ChartDataController : ControllerBase
{
    private readonly IChartDataService _chartDataService;
    private readonly IChartNotes _notes;

    public ChartDataController(IChartDataService chartDataService, IChartNotes notes)
    {
        _chartDataService = chartDataService;
        _notes = notes;
    }

    /// <summary>
    /// Gets complete dashboard chart data in a single call.
    /// Returns pre-calculated IOB, COB, basal series, categorized treatment markers,
    /// state spans, system events, tracker markers, and glucose readings.
    /// </summary>
    /// <param name="startTime">Start of the requested window as a Unix timestamp in milliseconds.</param>
    /// <param name="endTime">End of the requested window as a Unix timestamp in milliseconds.
    /// Must be greater than <paramref name="startTime"/>.</param>
    /// <param name="intervalMinutes">Granularity of the returned series in minutes (1–60, default 5).</param>
    /// <param name="includeHealthSeries">Whether to return the raw heart-rate and step series (default true).
    /// Pass false when they are not drawn; both series are then empty.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A fully populated <see cref="DashboardChartData"/> object.</returns>
    /// <exception cref="Exception">Returns HTTP 500 if chart data calculation fails.</exception>
    [HttpGet("dashboard")]
    [RemoteQuery]
    [RequireScope(
        Scope.GlucoseRead,
        Scope.TreatmentsRead,
        Scope.DevicesRead,
        Scope.TherapyRead,
        Scope.HeartRateRead,
        Scope.StepCountRead,
        Scope.SleepRead,
        Scope.FoodRead)]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    [ProducesResponseType(typeof(DashboardChartData), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ErrorEnvelope]
    public async Task<ActionResult<DashboardChartData>> GetDashboardChartData(
        [FromQuery] long startTime,
        [FromQuery] long endTime,
        [FromQuery, Range(AnalyticsIntervalBounds.MinMinutes, AnalyticsIntervalBounds.MaxMinutes)] int intervalMinutes = 5,
        [FromQuery] bool includeHealthSeries = true,
        CancellationToken cancellationToken = default
    )
    {
        if (this.RejectEmptyWindow(startTime, endTime) is { } empty)
            return empty;

        if (this.RejectDateSpan(startTime, endTime) is { } overlong)
            return overlong;

        if ((endTime - startTime) / (intervalMinutes * TimeSpan.MillisecondsPerMinute) > AnalyticsIntervalBounds.MaxSteps)
            return this.BadRequestProblem(
                $"The range must not have more than {AnalyticsIntervalBounds.MaxSteps} steps; use a longer interval.");

        var result = await _chartDataService.GetDashboardChartDataAsync(
            startTime,
            endTime,
            intervalMinutes,
            includeHealthSeries,
            cancellationToken
        );

        var grantedScopes = HttpContext.GetGrantedScopes();
        if (!DenyNoAccountViewerAttribute.Refuses(HttpContext) && Scope.Satisfies(grantedScopes, Scope.TreatmentsRead))
            result.Notes = await _notes.ReadAsync(startTime, endTime, cancellationToken);

        var redacted = ChartDataReadScopeGuard.Redact(result, grantedScopes);
        if (!TrackerReadAccess.Allows(HttpContext))
            redacted.TrackerMarkers = [];

        return Ok(redacted);
    }

    /// <summary>
    /// Gets the basal delivery series for a time window without running the
    /// full IOB/COB compute pipeline. Fetches only temp basals and profile
    /// data, making it significantly cheaper than the dashboard endpoint.
    /// </summary>
    /// <param name="startTime">Start of the requested window as a Unix timestamp in milliseconds.</param>
    /// <param name="endTime">End of the requested window as a Unix timestamp in milliseconds.
    /// Must be greater than <paramref name="startTime"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The <see cref="BasalPoint"/>s of basal delivery over time and the upper limit of their axis.</returns>
    [HttpGet("basal-series")]
    [RemoteQuery]
    [RequireScope(Scope.TreatmentsRead)]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    [ProducesResponseType(typeof(BasalSeriesResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ErrorEnvelope]
    public async Task<ActionResult<BasalSeriesResponse>> GetBasalSeries(
        [FromQuery] long startTime,
        [FromQuery] long endTime,
        CancellationToken cancellationToken = default
    )
    {
        if (this.RejectEmptyWindow(startTime, endTime) is { } empty)
            return empty;

        if (this.RejectDateSpan(startTime, endTime) is { } overlong)
            return overlong;

        var response = await _chartDataService.GetBasalSeriesWithAxisAsync(startTime, endTime, cancellationToken);
        response.Points = ChartDataReadScopeGuard.NarrowBasalSeries(response.Points, HttpContext.GetGrantedScopes());
        return Ok(response);
    }

    /// <summary>
    /// Gets the basal delivery spans overlapping a time window, as the dashboard chart draws them.
    /// </summary>
    /// <param name="startTime">Start of the requested window as a Unix timestamp in milliseconds.</param>
    /// <param name="endTime">End of the requested window as a Unix timestamp in milliseconds.
    /// Must be greater than <paramref name="startTime"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Spans that overlap the window, unclipped: one that began before it is returned whole.</returns>
    [HttpGet("basal-delivery-spans")]
    [RequireScope(Scope.TreatmentsRead)]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    [ProducesResponseType(typeof(List<BasalDeliverySpanDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ErrorEnvelope]
    public async Task<ActionResult<List<BasalDeliverySpanDto>>> GetBasalDeliverySpans(
        [FromQuery] long startTime,
        [FromQuery] long endTime,
        CancellationToken cancellationToken = default
    )
    {
        if (this.RejectEmptyWindow(startTime, endTime) is { } empty)
            return empty;

        if (this.RejectDateSpan(startTime, endTime) is { } overlong)
            return overlong;

        return Ok(await _chartDataService.GetBasalDeliverySpansAsync(startTime, endTime, cancellationToken));
    }
}
