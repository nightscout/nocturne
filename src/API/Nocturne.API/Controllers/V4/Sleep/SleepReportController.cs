using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Sleep.Report;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Sleep;

/// <summary>
/// Sleep reports for a single night or as a trend across nights. Each report joins glucose readings
/// with the sleep session window, so callers need both <c>glucose.read</c> and <c>sleep.read</c>.
/// Heart rate, HRV, blood oxygen and breathing rate are empty for a caller without the heart rate scope.
/// </summary>
/// <seealso cref="ISleepReportService"/>
[ApiController]
[Tags("Health")]
[Route("api/v4/sleep/report")]
[Authorize]
[RequireScope(requireAll: true, Scope.SleepRead, Scope.GlucoseRead)]
public class SleepReportController : ControllerBase
{
    private readonly ISleepReportService _service;
    private readonly TenantClockResolver _tenantClock;

    public SleepReportController(ISleepReportService service, TenantClockResolver tenantClock)
    {
        _service = service;
        _tenantClock = tenantClock;
    }

    /// <summary>
    /// Get the full single-night report for a sleep session, including stage breakdown,
    /// overnight TIR, hypo events, dawn phenomenon, and wake events.
    /// </summary>
    /// <param name="sessionId">The sleep session identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("single-night/{sessionId:guid}")]
    [ProducesResponseType(typeof(SleepSingleNightReport), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SleepSingleNightReport>> GetSingleNight(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        var report = await _service.GetSingleNightReportAsync(sessionId, cancellationToken);
        if (report is null) return NotFound();
        return Ok(Shown(report));
    }

    /// <summary>
    /// Get the single-night report for the night that falls on a calendar date, resolving
    /// the date to a session via the same noon-rule bucketing and one-per-night deduplication
    /// the trends report uses. Lets reports deep-link a night by date rather than session id.
    /// </summary>
    /// <param name="date">The display-night date (YYYY-MM-DD).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("single-night/by-date/{date}")]
    [RemoteQuery]
    [ProducesResponseType(typeof(SleepSingleNightReport), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SleepSingleNightReport>> GetSingleNightByDate(
        // Bound as a string rather than DateOnly: the generated TS client serializes
        // DateOnly route params via Date.toISOString(), which the string-typed remote
        // wrapper can't satisfy. A parsed string keeps the whole chain YYYY-MM-DD.
        string date,
        CancellationToken cancellationToken = default)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var displayDate))
            return this.BadRequestProblem("Date must be in YYYY-MM-DD format.");

        var report = await _service.GetSingleNightReportByDateAsync(displayDate, cancellationToken);
        if (report is null) return NotFound();
        return Ok(Shown(report));
    }

    /// <summary>
    /// Get a multi-night trends report, over at most <see cref="V4ReadLimits.MaxAnalyticsSpanDays"/> local days.
    /// When <paramref name="source"/> is omitted, sessions are deduplicated to one per
    /// calendar night (longest sleep wins; source priority as tie-breaker).
    /// </summary>
    /// <param name="from">Start of the date range (inclusive).</param>
    /// <param name="to">End of the date range (inclusive).</param>
    /// <param name="source">Optional source filter. When provided, deduplication is skipped.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("trends")]
    [RemoteQuery]
    [ProducesResponseType(typeof(SleepTrendsReport), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SleepTrendsReport>> GetTrends(
        [FromQuery] DateTime from,
        [FromQuery] DateTime to,
        [FromQuery] SleepSource? source = null,
        CancellationToken cancellationToken = default)
    {
        if (await this.RejectAnalyticsSpanAsync(from, to, _tenantClock, cancellationToken) is { } overlong)
            return overlong;

        // Query-bound dates arrive Kind=Unspecified when the client omits an offset;
        // Npgsql rejects those against timestamptz. Same normalization as StatisticsController.
        var fromUtc = DateTime.SpecifyKind(from, DateTimeKind.Utc);
        var toUtc   = DateTime.SpecifyKind(to, DateTimeKind.Utc);

        var clock = await _tenantClock.ResolveAsync(cancellationToken);
        var report = await _service.GetTrendsReportAsync(fromUtc, toUtc, source, clock.Zone, cancellationToken);
        report.TimeZoneUnavailableReason = clock.Reason;
        if (!SleepBodyFigures.MayRead(HttpContext))
        {
            report.Summary.MeanHrvMs = null;
            foreach (var night in report.Nights)
                night.HrvMeanMs = null;
        }

        return Ok(report);
    }

    private SleepSingleNightReport Shown(SleepSingleNightReport report)
    {
        report.Session = SleepBodyFigures.Shown(HttpContext, report.Session);
        return report;
    }
}
