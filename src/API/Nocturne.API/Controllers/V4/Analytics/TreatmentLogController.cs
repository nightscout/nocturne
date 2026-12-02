using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Figures for the Treatment Log report: record counts and a treatment summary.
/// </summary>
/// <remarks>
/// Every response is an aggregate (record counts and a treatment summary), so the controller sits
/// behind <see cref="Scope.ReportsRead"/> like <see cref="DataOverviewController"/>. The counts and
/// the search still expose the records themselves, so each kind is read only when the caller also
/// holds the category scope its list route requires (<see cref="TreatmentRecordsReader.ScopeOf"/>).
/// </remarks>
/// <seealso cref="TreatmentLogFilter"/>
/// <seealso cref="TreatmentRecordsReader"/>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/treatment-log")]
[Produces("application/json")]
[RequireScope(Scope.ReportsRead)]
[ClientPropertyName("treatmentLog")]
public class TreatmentLogController(
    TreatmentRecordsReader reader,
    IStatisticsService statisticsService) : ControllerBase
{
    /// <summary>Records read per kind: <see cref="TreatmentRecordsReader.RecordLimit"/>.</summary>
    public const int RecordLimit = TreatmentRecordsReader.RecordLimit;

    /// <summary>The kinds the log lists.</summary>
    private static readonly TreatmentRecordKind[] LogKinds =
    [
        TreatmentRecordKind.Bolus, TreatmentRecordKind.Carbs, TreatmentRecordKind.BgCheck, TreatmentRecordKind.Note,
        TreatmentRecordKind.DeviceEvent, TreatmentRecordKind.BasalInjection,
    ];

    /// <summary>
    /// Record counts per kind and the treatment summary over the records the log's filter keeps.
    /// The response is never cached, so a just-entered record counts at once.
    /// </summary>
    /// <param name="from">Inclusive start of the range.</param>
    /// <param name="to">End of the range.</param>
    /// <param name="dayCount">Calendar days the range covers, for the summary's per-day averages.</param>
    /// <param name="category">Record kind to keep, or <see cref="TreatmentLogCategory.All"/>.</param>
    /// <param name="search">Free-text search; see <see cref="TreatmentLogFilter"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Never cached, per <see cref="Profiles.ProfileController.GetProfileSummary"/>: a just-entered
    /// record must count as soon as the table lists it.
    /// </remarks>
    [HttpGet("stats")]
    [RemoteQuery]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(TreatmentLogStats), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TreatmentLogStats>> GetStats(
        [FromQuery] DateTime from,
        [FromQuery] DateTime to,
        [FromQuery] int dayCount = 1,
        [FromQuery] TreatmentLogCategory category = TreatmentLogCategory.All,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        if (to <= from)
            return this.BadRequestProblem("to must be after from.");
        if (this.RejectDateSpan(from, to) is { } overlong)
            return overlong;
        if (dayCount < 1)
            return this.BadRequestProblem("dayCount must be at least 1.");

        var read = await reader.ReadAsync(LogKinds, HttpContext.GetGrantedScopes(), from, to, ct);
        var records = TreatmentLogFilter.Apply(
            new TreatmentLogRecords(read.Boluses, read.CarbIntakes, read.BgChecks, read.Notes, read.DeviceEvents, read.BasalInjections),
            category, search);

        return Ok(new TreatmentLogStats
        {
            Counts = TreatmentLogFilter.Count(records),
            TreatmentSummary = records.Boluses.Count > 0 || records.CarbIntakes.Count > 0
                ? statisticsService.CalculateTreatmentSummary(records.Boluses, records.CarbIntakes, dayCount: dayCount)
                : null,
        });
    }
}
