using Nocturne.API.Services.Health;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Controllers.V4.Health;

/// <summary>
/// Exercise, heart rate, step count and sleep activity records. Callers can list, read, add, update
/// and delete them.
/// </summary>
/// <remarks>
/// This endpoint merges several data categories: writes are routed by record content to the
/// heart-rate, step-count, sleep, or state-span tables. Writes are gated in two layers — a baseline
/// <c>RequireScope</c> admits the caller, and the destination's own category scope is then enforced
/// per record via <see cref="ActivityWriteScopeGuard"/>, because the destination is not known until
/// the body has been read.
/// <para>
/// Create and update admit a caller holding <c>treatments.readwrite</c>, the category a
/// StateSpan-backed activity writes under, or <c>sleep.readwrite</c>, the category a sleep-typed
/// activity writes under; <see cref="IActivityDecomposer.RequiredWriteScope"/> then names the
/// scope of each record. Update and delete also check every record the id already names
/// (<see cref="IActivityService.GetStoredActivitiesAsync"/>). Delete admits
/// <c>treatments.readwrite</c> only.
/// </para>
/// </remarks>
[ApiController]
[Tags("Health")]
[Route("api/v4/[controller]")]
[Authorize]
[Produces("application/json")]
public class ActivityController : ControllerBase
{
    private readonly IActivityService _activityService;
    private readonly IActivityDecomposer _activityDecomposer;

    public ActivityController(IActivityService activityService, IActivityDecomposer activityDecomposer)
    {
        _activityService = activityService;
        _activityDecomposer = activityDecomposer;
    }

    /// <summary>
    /// Get activity records with pagination, newest first, optionally within a window of start times.
    /// A window wider than the V4 date span limit is refused. The page size is clamped. Records in categories the caller cannot read are left out after paging, so a page can hold fewer than <c>limit</c> records; the total counts only categories the caller can read.
    /// </summary>
    /// <param name="limit">
    /// The most records to return, 100 by default. Lowered so that it and <paramref name="offset"/> reach no more than the
    /// first 10,000 records.
    /// </param>
    /// <param name="offset">How many of the newest records to skip. A negative value counts as 0, and a page at or past 10,000 is empty.</param>
    /// <param name="from">Earliest start time to include, inclusive. Applies to every source.</param>
    /// <param name="to">Latest start time to include, inclusive. Applies to every source.</param>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <remarks>
    /// The window bounds each record by its start, in all four sources, and the total counts only
    /// records inside it. This read merges four sources in memory, so the page is bounded by
    /// <see cref="V4ReadLimits.ClampMergedPage"/> rather than the plain page-size ceiling.
    /// The scope requirement is an OR over the four storages, and
    /// <see cref="ActivityReadScopeGuard"/> then drops the records whose category the caller does
    /// not hold — pagination happens in the service before that filter, so a caller holding a
    /// subset of the categories can receive fewer than <paramref name="limit"/> records. The total
    /// is counted over only those same categories, both so it stays consistent with what the page
    /// can contain and so it cannot disclose how many records exist in a category the caller may
    /// not read.
    /// </remarks>
    [HttpGet]
    [ProducesResponseType(typeof(PaginatedResponse<Activity>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [RequireScope(
        Scope.TreatmentsRead,
        Scope.HeartRateRead,
        Scope.StepCountRead,
        Scope.SleepRead)]
    public async Task<ActionResult<PaginatedResponse<Activity>>> GetActivities(
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        CancellationToken cancellationToken = default)
    {
        if (this.RejectDateSpan(from, to) is { } overlong)
            return overlong;

        offset = V4ReadLimits.ClampOffset(offset);
        limit = V4ReadLimits.ClampMergedPage(limit, offset);

        var records = await _activityService.GetShownActivitiesAsync(
            ActivityReadScopeGuard.GrantedCategories(HttpContext), limit, offset, from, to, cancellationToken);
        var visible = ActivityReadScopeGuard.Filter(
            records, _activityDecomposer, HttpContext.GetGrantedScopes());

        var counts = await _activityService.CountActivitiesByCategoryAsync(
            ActivityReadScopeGuard.GrantedCategories(HttpContext),
            from: from,
            to: to,
            cancellationToken: cancellationToken);
        var total = (int)counts.Values.Sum();

        return Ok(new PaginatedResponse<Activity>
        {
            Data = visible,
            Pagination = new PaginationInfo(limit, offset, total),
        });
    }

    /// <summary>
    /// Get a specific activity record by ID.
    /// A record in a category the caller cannot read returns 404, not 403.
    /// </summary>
    /// <remarks>
    /// A record in a category the caller does not hold answers 404 rather than 403, so the
    /// response does not disclose that the record exists.
    /// </remarks>
    [HttpGet("{id}")]
    [ProducesResponseType(typeof(Activity), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [RequireScope(
        Scope.TreatmentsRead,
        Scope.HeartRateRead,
        Scope.StepCountRead,
        Scope.SleepRead)]
    public async Task<ActionResult<Activity>> GetActivity(
        string id,
        CancellationToken cancellationToken = default)
    {
        var record = ActivityReadScopeGuard.FirstReadable(
            await _activityService.GetStoredActivitiesAsync(id, cancellationToken),
            _activityDecomposer,
            HttpContext.GetGrantedScopes());
        if (record == null)
            return NotFound();

        return Ok(record);
    }

    /// <summary>
    /// Create one or more activity records
    /// </summary>
    [HttpPost]
    [RequireScope(Scope.TreatmentsReadWrite, Scope.SleepReadWrite)]
    [ScopeDecidedBy(typeof(ActivityWriteScopeGuard))]
    [ProducesResponseType(typeof(IEnumerable<Activity>), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<IEnumerable<Activity>>> CreateActivities(
        [FromBody] UpsertActivityRequest[] requests,
        CancellationToken cancellationToken = default)
    {
        if (this.ValidateBulkSize(requests, "Activity", "activity records") is { } invalid)
            return invalid;

        if (await this.ValidateEachAsync(requests, "Activity", cancellationToken) is { } rejected)
            return rejected;

        var activityList = requests.Select(MapToActivity).ToList();

        var missingScope = ActivityWriteScopeGuard.FindMissingScope(
            activityList, _activityDecomposer, HttpContext.GetGrantedScopes());
        if (missingScope is not null)
            return this.ForbiddenForScope(missingScope);

        var result = await _activityService.CreateActivitiesAsync(activityList, WriteOrigin.Live, cancellationToken);
        return StatusCode(StatusCodes.Status201Created, result);
    }

    /// <summary>
    /// Update an existing activity record. An update with no time keeps the stored time. From a caller
    /// limited to the last 24 hours, a sleep update with no time is refused when no record it can read has the ID.
    /// </summary>
    [HttpPut("{id}")]
    [RequireScope(Scope.TreatmentsReadWrite, Scope.SleepReadWrite)]
    [ScopeDecidedBy(typeof(ActivityWriteScopeGuard))]
    [ProducesResponseType(typeof(Activity), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<Activity>> UpdateActivity(
        string id,
        [FromBody] UpsertActivityRequest request,
        CancellationToken cancellationToken = default)
    {
        var activity = MapToActivity(request);

        // Gate on both what is being written (the payload's destination) and what is being
        // modified (the existing record's destination) — updating an exercise record into a
        // sleep one, or editing a sleep session addressed by its id, both need sleep.readwrite.
        var stored = await _activityService.GetStoredActivitiesAsync(id, cancellationToken);
        var missingScope = ActivityWriteScopeGuard.FindMissingScope(
            [activity, .. stored], _activityDecomposer, HttpContext.GetGrantedScopes());
        if (missingScope is not null)
            return this.ForbiddenForScope(missingScope);

        // The upsert of a sleep session also replaces one the clamp hides, whose time is not known here. An id
        // that names nothing gets the same answer, so it does not tell the caller that a hidden session exists.
        if (stored.Count == 0
            && ActivityTime.IsUndated(activity)
            && ActivityRouting.Classify(activity) == ActivityDestination.SleepSession
            && HttpContext.IsCallerHistoryClamped())
            return this.TimestampRequiredProblem();

        KeepStoredTime(id, activity, stored);

        var updated = await _activityService.UpdateActivityAsync(id, activity, WriteOrigin.Live, cancellationToken);
        if (updated == null)
            return NotFound();

        return Ok(updated);
    }

    /// <summary>
    /// Delete an activity record by ID
    /// </summary>
    [HttpDelete("{id}")]
    [RequireScope(Scope.TreatmentsReadWrite)]
    [ScopeDecidedBy(typeof(ActivityWriteScopeGuard))]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DeleteActivity(
        string id,
        CancellationToken cancellationToken = default)
    {
        var missingScope = ActivityWriteScopeGuard.FindMissingScope(
            await _activityService.GetStoredActivitiesAsync(id, cancellationToken),
            _activityDecomposer,
            HttpContext.GetGrantedScopes());
        if (missingScope is not null)
            return this.ForbiddenForScope(missingScope);

        var deleted = await _activityService.DeleteActivityAsync(id, WriteOrigin.Live, cancellationToken);
        if (!deleted)
            return NotFound();

        return NoContent();
    }

    /// <summary>
    /// Gives an update that carries no time the time of the record it changes. Without one,
    /// <see cref="IActivityService.UpdateActivityAsync"/> dates it by receipt, as the v1 save wants.
    /// </summary>
    /// <remarks>
    /// One id can name a state span and a sleep session. The update goes to the session when the id is the
    /// session's own Guid, whatever type it carries, and otherwise to the one its type is stored as.
    /// </remarks>
    private static void KeepStoredTime(string id, Activity activity, IReadOnlyList<Activity> stored)
    {
        if (!ActivityTime.IsUndated(activity))
            return;

        var destination = ActivityRouting.Classify(activity);
        var kept = stored.FirstOrDefault(IsSessionNamedByItsKey)
            ?? stored.FirstOrDefault(s => ActivityRouting.Classify(s) == destination)
            ?? stored.FirstOrDefault();
        if (kept is null)
            return;

        activity.Mills = kept.Mills;
        activity.UtcOffset ??= kept.UtcOffset;

        bool IsSessionNamedByItsKey(Activity record) =>
            ActivityRouting.Classify(record) == ActivityDestination.SleepSession
            && Guid.TryParse(id, out var named)
            && Guid.TryParse(record.Id, out var key)
            && key == named;
    }

    private static Activity MapToActivity(UpsertActivityRequest request) => new()
    {
        Mills = request.Mills,
        UtcOffset = request.UtcOffset,
        Type = request.Type,
        Description = request.Description,
        Duration = request.Duration,
        Intensity = request.Intensity,
        Notes = request.Notes,
        EnteredBy = request.EnteredBy,
        Distance = request.Distance,
        DistanceUnits = request.DistanceUnits,
        Energy = request.Energy,
        EnergyUnits = request.EnergyUnits,
        Name = request.Name,
    };
}
