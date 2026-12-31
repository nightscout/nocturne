using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Analytics;
using Nocturne.Core.Models.Authorization;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Readings the sensor itself flagged, and periods a person marked as inaccurate, grouped into episodes, for Data
/// Quality.
/// </summary>
/// <remarks>
/// Reads are admitted on any category the report merges; <see cref="ErroneousReadingsReadScopeGuard"/> names the ones
/// it is built from. A mark is a <see cref="StateSpanCategory.DataExclusion"/> span, which decides whether glucose
/// readings count, so its writes need <see cref="Scope.GlucoseReadWrite"/>, as <c>StateSpanWriteScopeGuard</c> gives.
/// The report names who or what made each mark, so <c>[Authorize]</c> refuses a share, which knows only when a period
/// was and its kind.
/// </remarks>
/// <seealso cref="IErroneousReadingsService"/>
/// <seealso cref="IDataExclusionService"/>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/erroneous-readings")]
[Produces("application/json")]
[Authorize]
[RequireScope(Scope.GlucoseRead, Scope.TreatmentsRead)]
public class ErroneousReadingsController(
    IErroneousReadingsService erroneousReadings, IDataExclusionService dataExclusions, TimeProvider time) : ControllerBase
{
    private const string MarkSource = "erroneous-readings";

    /// <summary>
    /// How far past now a mark may end, for a browser clock a little ahead. Readings that arrive later inside a mark
    /// would be left out of statistics without anyone having seen them.
    /// </summary>
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How far inside the clamped window a clamped caller's end must be, so the row is still readable to it when
    /// the database checks the update.
    /// </summary>
    private static readonly TimeSpan ClampMargin = TimeSpan.FromMinutes(1);

    private const string EndNotAfterStart = "The end of the period must be after its start.";

    /// <summary>
    /// List the sensor-error episodes that start in a UTC window.
    /// </summary>
    /// <param name="startDate">Inclusive UTC start of the window.</param>
    /// <param name="endDate">Exclusive UTC end of the window.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    [ErrorEnvelope]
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

    /// <summary>
    /// One local day on the patient's calendar, with what starts in it: the day a person opens to mark a period, which
    /// may have nothing flagged.
    /// </summary>
    /// <param name="date">The local date, <c>yyyy-MM-dd</c>; today when absent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("day")]
    [RemoteQuery]
    [ErrorEnvelope]
    [ProducesResponseType(typeof(ErroneousReadingsDay), StatusCodes.Status200OK)]
    public async Task<ActionResult<ErroneousReadingsDay>> GetErroneousReadingsDay(
        [FromQuery] DateOnly? date, CancellationToken cancellationToken = default)
    {
        var categories = ErroneousReadingsReadScopeGuard.Categories(HttpContext.GetGrantedScopes());
        return Ok(await erroneousReadings.GetDayAsync(date, categories, cancellationToken));
    }

    /// <summary>
    /// Mark a period as inaccurate. Statistics leave out the readings in it; the readings are kept.
    /// </summary>
    /// <param name="request">The period, start inclusive and end exclusive.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost("marks")]
    [RequireScope(Scope.GlucoseReadWrite)]
    [RemoteCommand(Invalidates = [nameof(GetErroneousReadingsDay)])]
    [ErrorEnvelope]
    [ProducesResponseType(typeof(StateSpan), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<StateSpan>> CreateMark(
        [FromBody] DataExclusionMarkRequest request, CancellationToken cancellationToken = default)
    {
        if (Refusal(request) is { } refusal)
            return this.BadRequestProblem(refusal);

        var mark = await dataExclusions.MarkAsync(
            DataExclusionState.UserMarked, request.StartMills, request.EndMills, MarkSource,
            WriteOrigin.Live, cancellationToken: cancellationToken);
        return StatusCode(StatusCodes.Status201Created, mark);
    }

    /// <summary>
    /// Move a period marked as inaccurate. Only a mark made here can be moved; a sensor error or an accepted
    /// compression low is not found.
    /// </summary>
    /// <param name="id">The mark's id.</param>
    /// <param name="request">The new period, start inclusive and end exclusive.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPut("marks/{id}")]
    [RequireScope(Scope.GlucoseReadWrite)]
    [RemoteCommand(Invalidates = [nameof(GetErroneousReadingsDay)])]
    [ErrorEnvelope]
    [ProducesResponseType(typeof(StateSpan), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<StateSpan>> UpdateMark(
        string id, [FromBody] DataExclusionMarkRequest request, CancellationToken cancellationToken = default)
    {
        if ((Refusal(request) ?? EndRefusal(request.EndMills)) is { } refusal)
            return this.BadRequestProblem(refusal);

        var mark = await dataExclusions.UpdateMarkAsync(id, request.StartMills, request.EndMills, WriteOrigin.Live, cancellationToken);
        return mark is null ? NotFound() : Ok(mark);
    }

    /// <summary>
    /// Remove a mark, so statistics count the readings in its period again. Only a mark made here can be removed.
    /// </summary>
    /// <param name="id">The mark's id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpDelete("marks/{id}")]
    [RequireScope(Scope.GlucoseReadWrite)]
    [RemoteCommand(Invalidates = [nameof(GetErroneousReadingsDay)])]
    [ErrorEnvelope]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteMark(string id, CancellationToken cancellationToken = default) =>
        await dataExclusions.DeleteMarkAsync(id, WriteOrigin.Live, cancellationToken) ? NoContent() : NotFound();

    /// <summary>
    /// Give a data exclusion that has no end an end, so statistics count the readings after it again. Unlike a mark's
    /// edit, this takes a period of any kind, a sensor error or a compression low included.
    /// </summary>
    /// <param name="id">The period's id, from <c>openExclusions</c> of the report.</param>
    /// <param name="request">The end, after the start and not after the current time.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPut("open/{id}/end")]
    [RequireScope(Scope.GlucoseReadWrite)]
    [RemoteCommand(Invalidates = [nameof(GetErroneousReadingsDay)])]
    [ErrorEnvelope]
    [ProducesResponseType(typeof(StateSpan), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<StateSpan>> EndOpenExclusion(
        string id, [FromBody] EndDataExclusionRequest request, CancellationToken cancellationToken = default)
    {
        if ((request.EndMills <= 0 ? EndNotAfterStart : EndRefusal(request.EndMills)) is { } refusal)
            return this.BadRequestProblem(refusal);

        try
        {
            var ended = await dataExclusions.EndOpenAsync(id, request.EndMills, WriteOrigin.Live, cancellationToken);
            return ended is null ? NotFound() : Ok(ended);
        }
        catch (StateSpanEndsBeforeStartException)
        {
            return this.BadRequestProblem(EndNotAfterStart);
        }
    }

    /// <summary>
    /// Remove a data exclusion that has no end, so statistics count its readings again. It takes a period of any kind.
    /// The state span restore brings the same period back.
    /// </summary>
    /// <param name="id">The period's id, from <c>openExclusions</c> of the report.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpDelete("open/{id}")]
    [RequireScope(Scope.GlucoseReadWrite)]
    [RemoteCommand(Invalidates = [nameof(GetErroneousReadingsDay)])]
    [ErrorEnvelope]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteOpenExclusion(string id, CancellationToken cancellationToken = default) =>
        await dataExclusions.DeleteOpenAsync(id, WriteOrigin.Live, cancellationToken) ? NoContent() : NotFound();

    private string? Refusal(DataExclusionMarkRequest request) =>
        !TimestampRule.IsInCalendar(request.StartMills) || !TimestampRule.IsInCalendar(request.EndMills)
            ? $"The start and the end of the period {TimestampRule.CalendarMessage}."
            : request.EndMills <= request.StartMills ? EndNotAfterStart : FutureRefusal(request.EndMills);

    /// <summary>
    /// Why a stored period may not take this end. The clamp hides a period that ends before its window, and the
    /// database refuses an update that hides the row from its writer.
    /// </summary>
    private string? EndRefusal(long endMills) =>
        FutureRefusal(endMills)
        ?? (HttpContext.IsCallerHistoryClamped()
            && endMills < (time.GetUtcNow() - HistoryClamp.Window + ClampMargin).ToUnixTimeMilliseconds()
                ? "You can see the last 24 hours only. The end of the period must be in the last 24 hours."
                : null);

    private string? FutureRefusal(long endMills) =>
        endMills > (time.GetUtcNow() + ClockSkew).ToUnixTimeMilliseconds()
            ? "The period must not end after the current time."
            : null;
}
