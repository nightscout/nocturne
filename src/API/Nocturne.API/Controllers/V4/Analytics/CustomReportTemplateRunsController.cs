using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Reports;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Runs of the server's own report templates (<see cref="ReportTemplates"/>): the specs a built-in report page draws
/// its charts from, over the page's range and in its viewer's glucose unit.
/// </summary>
/// <remarks>
/// Unlike <see cref="CustomReportsController"/>, a share or guest link may run them: a template is the server's, not a
/// spec the caller wrote, so it reads no more than the built-in report it stands for, and each dataset still reads
/// under its own scope with the share's categories and the caller's history clamp underneath. The gate admits a
/// caller holding glucose or reports, as the built-in reports' own endpoints do (<see cref="StatisticsController"/>).
/// A run is audited and counts against the tenant's runs in flight as any run does.
/// </remarks>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/reports/custom/templates")]
[RequireScope(Scope.GlucoseRead, Scope.ReportsRead)]
[Produces("application/json")]
[ClientPropertyName("customReportTemplates")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class CustomReportTemplateRunsController(ICustomReportRunner runner) : ControllerBase
{
    /// <summary>
    /// Runs the template <paramref name="id"/> over the last <paramref name="hours"/>, or <paramref name="from"/> to
    /// <paramref name="to"/> (neither keeps the template's own range), with glucose in <paramref name="units"/>
    /// (<c>mg/dl</c> or <c>mmol</c>; the tenant's when absent). A range or unit the run cannot take is refused in the
    /// response's errors, as a spec's are.
    /// </summary>
    [HttpGet("{id}/run")]
    [EnableRateLimiting(ServiceRegistrationExtensions.CustomReportRunRateLimitPolicy)]
    [RemoteQuery]
    [ProducesResponseType(typeof(CustomReportRunResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ErrorEnvelope]
    public async Task<ActionResult<CustomReportRunResponse>> RunCustomReportTemplate(
        string id,
        [FromQuery] int? hours,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] DateTimeOffset? to,
        [FromQuery] string? units,
        CancellationToken cancellationToken) =>
        await runner.RunTemplateAsync(id, new CustomReportTemplateRun(hours, from, to, units), cancellationToken) is { } response
            ? Ok(response)
            : NotFound();
}
