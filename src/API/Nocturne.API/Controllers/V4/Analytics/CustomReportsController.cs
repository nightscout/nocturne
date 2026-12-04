using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Reports;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Custom reports: report specs a member composes in the web app's report builder from a closed
/// catalogue of datasets and chart primitives, run and saved. Reads need
/// <see cref="Scope.ReportsRead"/>; a run reads each panel's dataset under the dataset's own scope.
/// </summary>
/// <remarks>
/// A spec is a definition, not a patient record, and the taxonomy has no <c>reports.readwrite</c>.
/// Every write needs the member's own sign-in (<see cref="RequireInteractiveSessionAttribute"/>), so
/// an app's token, a direct grant or an api-secret that may read reports cannot change them. Saving
/// and changing are refused to a history-clamped member, who is limited to a day of the record and
/// would otherwise set what every member's copy of the report reads; changing and deleting are for the report's creator, or a member who edits every report (an owner or a holder
/// of <see cref="Scope.TenantSettings"/>, <see cref="MemberScopeResolver.IsExemptFromHistoryClamp"/>).
/// Share and guest links are refused everything (<see cref="DenyNoAccountViewerAttribute"/>); the
/// table is hidden from shares too. Nothing here is cached: a saved spec is the tenant's, and a run
/// is per caller.
/// </remarks>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/reports/custom")]
[RequireScope(Scope.ReportsRead)]
[DenyNoAccountViewer]
[Produces("application/json")]
[ClientPropertyName("customReports")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class CustomReportsController(
    IReportSpecStore store,
    ICustomReportRunner runner,
    ICustomReportCatalogue catalogue,
    ICustomReportSignalAvailability availability) : ControllerBase
{
    /// <summary>The largest request body: a spec and its builder state at their limits, a name and the JSON around them.</summary>
    private const long MaxBodyBytes = ReportSpec.MaxSpecBytes + ReportSpec.MaxBuilderBytes + 4 * 1024;

    /// <summary>
    /// What a report may hold: every dataset with its parameters as JSON Schema, its fields, the
    /// primitives that draw it with their bindings and range limits, and whether the caller may read
    /// it. Reads no data.
    /// </summary>
    [HttpGet("catalogue")]
    [RemoteQuery]
    [ProducesResponseType(typeof(CustomReportCatalogue), StatusCodes.Status200OK)]
    public async Task<ActionResult<CustomReportCatalogue>> GetCustomReportCatalogue(CancellationToken cancellationToken) =>
        Ok(await catalogue.CatalogueAsync(cancellationToken));

    /// <summary>
    /// Whether each signal of the workspace has data in the last <paramref name="hours"/> hours (up to the longest
    /// range a signal covers): one existence read for each source of data the signals draw, not the data itself.
    /// </summary>
    [HttpGet("catalogue/availability")]
    [RemoteQuery]
    [ProducesResponseType(typeof(CustomReportSignalAvailability), StatusCodes.Status200OK)]
    public async Task<ActionResult<CustomReportSignalAvailability>> GetCustomReportSignalAvailability(
        [FromQuery] int hours, CancellationToken cancellationToken) =>
        Ok(await availability.ForRangeAsync(hours, HttpContext.GetGrantedScopes(), HttpContext.IsCallerHistoryClamped(), cancellationToken));

    /// <summary>The specs the report builder offers as a start, normalised.</summary>
    [HttpGet("templates")]
    [RemoteQuery]
    [ProducesResponseType(typeof(IReadOnlyList<CustomReportTemplate>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<CustomReportTemplate>>> GetCustomReportTemplates(CancellationToken cancellationToken) =>
        Ok(await catalogue.TemplatesAsync(cancellationToken));

    /// <summary>The tenant's saved custom reports, by name.</summary>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(IReadOnlyList<CustomReportSummary>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<CustomReportSummary>>> GetCustomReports(CancellationToken cancellationToken) =>
        Ok(await store.ListAsync(Caller(), cancellationToken));

    /// <summary>
    /// One saved custom report, its spec rewritten to the current version and normalised; or, when
    /// it is no longer valid, as stored with the errors.
    /// </summary>
    [HttpGet("{id:guid}")]
    [RemoteQuery]
    [ProducesResponseType(typeof(CustomReport), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CustomReport>> GetCustomReport(Guid id, CancellationToken cancellationToken) =>
        await store.GetAsync(id, Caller(), cancellationToken) is { } report ? Ok(report) : NotFound();

    /// <summary>
    /// Runs a spec for the caller. An invalid spec is not an error status: the response lists what
    /// to change, so a page can show it. A command, so the spec travels in the body: a spec up to
    /// its 16 kB limit would not fit in a request line. A run past the tenant's limit of runs in flight waits its turn, and one past the wait is refused with a 429.
    /// </summary>
    [HttpPost("run")]
    [EnableRateLimiting(ServiceRegistrationExtensions.CustomReportRunRateLimitPolicy)]
    [RemoteCommand]
    [RequestSizeLimit(MaxBodyBytes)]
    [ProducesResponseType(typeof(CustomReportRunResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<CustomReportRunResponse>> RunCustomReport(
        [FromBody] CustomReportRunRequest request, CancellationToken cancellationToken) =>
        Ok(await runner.RunAsync(request, cancellationToken));

    /// <summary>
    /// Normalises a spec as a run would, or says what to change, without running it: it reads no data and writes
    /// no read-audit row. For a page that compares a spec it rebuilt with a saved one.
    /// </summary>
    [HttpPost("validate")]
    [RemoteCommand]
    [RequestSizeLimit(MaxBodyBytes)]
    [ProducesResponseType(typeof(CustomReportValidateResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<CustomReportValidateResponse>> ValidateCustomReport(
        [FromBody] CustomReportValidateRequest request, CancellationToken cancellationToken) =>
        Ok(await runner.ValidateAsync(request, cancellationToken));

    /// <summary>
    /// Saves a spec under a name unique among the tenant's custom reports. Refused to a
    /// history-clamped member, and once the tenant keeps <see cref="ReportSpecStore.MaxReports"/>.
    /// </summary>
    [HttpPost]
    [RequireInteractiveSession]
    [RemoteCommand(Invalidates = ["GetCustomReports"])]
    [RequestSizeLimit(MaxBodyBytes)]
    [ProducesResponseType(typeof(CustomReport), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CustomReport>> CreateCustomReport(
        [FromBody] CustomReportCreateRequest request, CancellationToken cancellationToken)
    {
        if (HttpContext.IsCallerHistoryClamped())
            return Forbid();
        return Result(await store.CreateAsync(request.Name, request.Spec, Caller(), cancellationToken));
    }

    /// <summary>
    /// Renames a custom report, replaces its spec, or both: its creator, or a member who edits every
    /// report. Refused to a history-clamped member, as saving is. A request that sends the
    /// <c>expectedUpdatedAt</c> it read is refused with a 409 coded <see cref="CustomReportProblemCodes.Changed"/>
    /// when the report has changed since.
    /// </summary>
    [HttpPut("{id:guid}")]
    [RequireInteractiveSession]
    [RemoteCommand(Invalidates = ["GetCustomReports", "GetCustomReport"])]
    [RequestSizeLimit(MaxBodyBytes)]
    [ProducesResponseType(typeof(CustomReport), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CustomReport>> UpdateCustomReport(
        Guid id, [FromBody] CustomReportUpdateRequest request, CancellationToken cancellationToken)
    {
        if (HttpContext.IsCallerHistoryClamped())
            return Forbid();
        return Result(await store.UpdateAsync(id, request.Name, request.Spec, request.ExpectedUpdatedAt, Caller(), cancellationToken));
    }

    /// <summary>Deletes a custom report: its creator, or a member who edits every report.</summary>
    [HttpDelete("{id:guid}")]
    [RequireInteractiveSession]
    [RemoteCommand(Invalidates = ["GetCustomReports"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> DeleteCustomReport(Guid id, CancellationToken cancellationToken) =>
        await store.DeleteAsync(id, Caller(), cancellationToken) switch
        {
            CustomReportWriteStatus.Saved => NoContent(),
            CustomReportWriteStatus.Forbidden => Forbid(),
            _ => NotFound(),
        };

    /// <summary>The caller's subject, and whether it edits every report: an owner or a holder of tenant.settings.</summary>
    private CustomReportEditor Caller() => new(
        HttpContext.GetAuthContext()?.SubjectId,
        MemberScopeResolver.IsExemptFromHistoryClamp(HttpContext.GetGrantedScopes()));

    private ActionResult<CustomReport> Result(CustomReportWrite write) => write.Status switch
    {
        CustomReportWriteStatus.Saved => Ok(write.Report),
        CustomReportWriteStatus.NotFound => NotFound(),
        CustomReportWriteStatus.Forbidden => Forbid(),
        CustomReportWriteStatus.Invalid => this.BadRequestValidationProblem(ErrorsByPath(write.Errors), "Bad Request"),
        CustomReportWriteStatus.NameTaken => NameTaken(write.Errors),
        CustomReportWriteStatus.Changed => this.ProblemWithCode(CustomReportProblemCodes.Changed,
            "The report was changed after you opened it. Open it again to see the changes.", StatusCodes.Status409Conflict),
        _ => throw new ArgumentOutOfRangeException(nameof(write), write.Status, null),
    };

    private static ObjectResult NameTaken(IReadOnlyList<CustomReportSpecError> errors) =>
        new(new ValidationProblemDetails(ErrorsByPath(errors)) { Status = StatusCodes.Status409Conflict, Title = "Conflict" })
        {
            StatusCode = StatusCodes.Status409Conflict,
        };

    private static Dictionary<string, string[]> ErrorsByPath(IReadOnlyList<CustomReportSpecError> errors) =>
        errors.GroupBy(e => e.Path).ToDictionary(g => g.Key, g => g.Select(e => e.Message).ToArray());
}
