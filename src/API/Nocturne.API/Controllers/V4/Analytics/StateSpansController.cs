using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Time-ranged states, such as pump modes, connectivity, temporary targets, overrides and activity
/// periods (exercise, illness and travel). Callers can list, read, add, update, delete and restore them.
/// </summary>
/// <remarks>
/// <see cref="StateSpan"/> records are created automatically by connector-based ingest pipelines
/// but can also be created and updated manually via this API.
///
/// Convenience sub-routes (<c>/pump-modes</c>, <c>/connectivity</c>, <c>/overrides</c>,
/// <c>/temporary-targets</c>, <c>/profiles</c>, <c>/exercise</c>,
/// <c>/illness</c>, <c>/travel</c>, <c>/activities</c>) are thin wrappers that pre-filter
/// <see cref="IStateSpanService.GetStateSpansAsync"/> by <see cref="StateSpanCategory"/>.
///
/// Every read shares the caching posture argued at <see cref="GetStateSpans"/>.
/// </remarks>
/// <seealso cref="IStateSpanService"/>
/// <seealso cref="StateSpan"/>
/// <seealso cref="StateSpanCategory"/>
[ApiController]
[Tags("Treatments")]
[Route("api/v4/state-spans")]
[Authorize]
[SendsTreatmentsUpstream]
public class StateSpansController : ControllerBase
{
    // Writes are gated per record by StateSpanWriteScopeGuard rather than by a single declared
    // controller scope. state_spans holds four different data categories behind one table, so no
    // scope governs it in ShareDataCategories (a share reads only its DataExclusion rows, and the
    // class-level [Authorize] keeps it off these endpoints): the caller picks which by setting
    // StateSpan.Category in the body, so the required scope is not known until the body is read.
    // A flat treatments.readwrite would let a treatments-only credential write PumpMode and
    // PumpConnectivity spans (devices), Profile switches (therapy), and DataExclusion windows —
    // which decide whether glucose readings count towards analytics and reports, so excluding one
    // can hide a hypo. The class-level [Authorize] alone is satisfied by read-only credentials
    // such as a guest-link session, which is what this closes.

    private readonly IStateSpanService _stateSpanService;

    public StateSpansController(IStateSpanService stateSpanService)
    {
        _stateSpanService = stateSpanService;
    }

    /// <summary>
    /// Query all state spans with optional filtering. Returns only categories the caller may read:
    /// asking for one it may not read is refused, and omitting the category returns every one it may
    /// read, and names the rest in `omittedCategories`. The response is never cached.
    /// </summary>
    /// <remarks>
    /// <para>
    /// No span of a category in `omittedCategories` means "not permitted to know", not "not active". Show
    /// it as unknown.
    /// </para>
    /// <para>
    /// Narrowed to the categories the caller may read (<see cref="StateSpanReadScopeGuard"/>):
    /// asking for one it may not read is refused, and leaving the category out reads every one it
    /// may. <see cref="GetStateSpan"/> answers 404 for a span of a category the caller may not read.
    /// </para>
    /// <para>
    /// Never cached, per <see cref="Profiles.ProfileController.GetProfileSummary"/>: a temporary
    /// target, override, or data-exclusion window the caller just set must not be invisible until a
    /// cached list body expires — and an exclusion window decides whether readings count towards
    /// analytics, so a stale one silently changes reported statistics.
    /// </para>
    /// </remarks>
    [HttpGet]
    [ScopeDecidedBy(typeof(StateSpanReadScopeGuard))]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(StateSpanPage), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<StateSpanPage>> GetStateSpans(
        [FromQuery] StateSpanCategory? category = null,
        [FromQuery] string? state = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? source = null,
        [FromQuery] bool? active = null,
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        CancellationToken cancellationToken = default)
    {
        if (this.PrepareListPage(sort, ref limit, ref offset, out var descending) is { } invalid)
            return invalid;
        if (this.RejectDateSpan(from, to) is { } overlong)
            return overlong;

        var granted = HttpContext.GetGrantedScopes();
        if (category is { } requested && !StateSpanReadScopeGuard.CanRead(granted, requested))
            return this.ForbiddenForScope(StateSpanReadScopeGuard.RequiredReadScope(requested));

        IReadOnlyCollection<StateSpanCategory> categories = category is { } only
            ? [only]
            : StateSpanReadScopeGuard.ReadableCategories(granted);

        var data = await _stateSpanService.GetStateSpansInCategoriesAsync(
            categories, state, from, to, source, active, limit, offset, descending, cancellationToken);
        var total = await _stateSpanService.CountStateSpansInCategoriesAsync(
            categories, state, from, to, source, active, cancellationToken);
        return Ok(new StateSpanPage
        {
            Data = data,
            Pagination = new PaginationInfo(limit, offset, total),
            OmittedCategories = category is null ? [.. Enum.GetValues<StateSpanCategory>().Except(categories)] : [],
        });
    }

    /// <summary>
    /// The exercises and pump connection problems with no recorded end that alert rules act on now, newest
    /// first. Only the categories the caller may read are returned.
    /// </summary>
    /// <remarks>
    /// Rules take such a state as active for 24 hours after its start. After that, `endUnknown` is true and
    /// rules do not know whether it is active, until it gets an end or a later state of its category starts.
    /// Give it an end with `PUT /api/v4/state-spans/{id}`.
    /// </remarks>
    [HttpGet("open")]
    [RemoteQuery]
    [ScopeDecidedBy(typeof(StateSpanReadScopeGuard))]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(OpenStateSpan[]), StatusCodes.Status200OK)]
    public async Task<ActionResult<OpenStateSpan[]>> GetOpenStateSpans(
        [FromServices] TimeProvider time, CancellationToken cancellationToken = default)
    {
        var granted = HttpContext.GetGrantedScopes();
        var now = time.GetUtcNow().UtcDateTime;
        var open = new List<OpenStateSpan>();
        foreach (var category in StateSpanReadScopeGuard.ReadableCategories(granted))
        {
            if (StateSpanLongestRun.Of(category) is not { } longest)
                continue;
            var canEnd = StateSpanWriteScopeGuard.FindMissingScope(granted, category) is null;
            open.AddRange((await _stateSpanService.GetOpenAtAsync(category, now, cancellationToken))
                .Select(span => new OpenStateSpan
                {
                    Id = span.Id,
                    Category = category,
                    State = span.State,
                    StartMills = span.StartMills,
                    EndUnknown = span.StartTimestamp < now - longest,
                    CanEnd = canEnd,
                }));
        }
        return Ok(open.OrderByDescending(s => s.StartMills).ToArray());
    }

    /// <summary>
    /// Get pump mode state spans
    /// </summary>
    [HttpGet("pump-modes")]
    [RequireScope(Scope.DevicesRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(PaginatedResponse<StateSpan>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public Task<ActionResult<PaginatedResponse<StateSpan>>> GetPumpModes(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        CancellationToken cancellationToken = default)
        => CategoryPage(StateSpanCategory.PumpMode, from, to, limit, offset, sort, cancellationToken);

    /// <summary>
    /// Get connectivity state spans
    /// </summary>
    [HttpGet("connectivity")]
    [RequireScope(Scope.DevicesRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(PaginatedResponse<StateSpan>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public Task<ActionResult<PaginatedResponse<StateSpan>>> GetConnectivity(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        CancellationToken cancellationToken = default)
        => CategoryPage(StateSpanCategory.PumpConnectivity, from, to, limit, offset, sort, cancellationToken);

    /// <summary>
    /// Get override state spans
    /// </summary>
    [HttpGet("overrides")]
    [RequireScope(Scope.TreatmentsRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(PaginatedResponse<StateSpan>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public Task<ActionResult<PaginatedResponse<StateSpan>>> GetOverrides(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        CancellationToken cancellationToken = default)
        => CategoryPage(StateSpanCategory.Override, from, to, limit, offset, sort, cancellationToken);

    /// <summary>
    /// Get temporary target state spans (AAPS temporary glucose targets)
    /// </summary>
    [HttpGet("temporary-targets")]
    [RequireScope(Scope.TreatmentsRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(PaginatedResponse<StateSpan>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public Task<ActionResult<PaginatedResponse<StateSpan>>> GetTemporaryTargets(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        CancellationToken cancellationToken = default)
        => CategoryPage(StateSpanCategory.TemporaryTarget, from, to, limit, offset, sort, cancellationToken);

    /// <summary>
    /// Get the temporary targets that ran in a range, latest first, each with the end it ran to. A target ends at the
    /// next target or cancel when that is earlier than its planned end. Cancels are left out.
    /// </summary>
    [HttpGet("temporary-targets/ran")]
    [RequireScope(Scope.TreatmentsRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(IReadOnlyList<StateSpan>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IReadOnlyList<StateSpan>>> GetTemporaryTargetRuns(
        [FromQuery] DateTime from,
        [FromQuery] DateTime to,
        [FromQuery] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (this.RejectDateSpan(from, to) is { } overlong)
            return overlong;

        return Ok(await _stateSpanService.GetTemporaryTargetRunsAsync(from, to, V4ReadLimits.ClampLimit(limit), cancellationToken));
    }

    /// <summary>
    /// Get exercise state spans (user-annotated activity periods)
    /// </summary>
    [HttpGet("exercise")]
    [RequireScope(Scope.TreatmentsRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(PaginatedResponse<StateSpan>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public Task<ActionResult<PaginatedResponse<StateSpan>>> GetExercise(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        CancellationToken cancellationToken = default)
        => CategoryPage(StateSpanCategory.Exercise, from, to, limit, offset, sort, cancellationToken);

    /// <summary>
    /// Get illness state spans (user-annotated illness periods)
    /// </summary>
    [HttpGet("illness")]
    [RequireScope(Scope.TreatmentsRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(PaginatedResponse<StateSpan>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public Task<ActionResult<PaginatedResponse<StateSpan>>> GetIllness(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        CancellationToken cancellationToken = default)
        => CategoryPage(StateSpanCategory.Illness, from, to, limit, offset, sort, cancellationToken);

    /// <summary>
    /// Get travel state spans (user-annotated travel/timezone change periods)
    /// </summary>
    [HttpGet("travel")]
    [RequireScope(Scope.TreatmentsRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(PaginatedResponse<StateSpan>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public Task<ActionResult<PaginatedResponse<StateSpan>>> GetTravel(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        CancellationToken cancellationToken = default)
        => CategoryPage(StateSpanCategory.Travel, from, to, limit, offset, sort, cancellationToken);

    /// <summary>
    /// One category's page, as every category sub-route returns it.
    /// </summary>
    private async Task<ActionResult<PaginatedResponse<StateSpan>>> CategoryPage(
        StateSpanCategory category,
        DateTime? from,
        DateTime? to,
        int limit,
        int offset,
        string sort,
        CancellationToken cancellationToken)
    {
        if (this.PrepareListPage(sort, ref limit, ref offset, out var descending) is { } invalid)
            return invalid;
        if (this.RejectDateSpan(from, to) is { } overlong)
            return overlong;

        var data = await _stateSpanService.GetStateSpansAsync(category, from: from, to: to, count: limit, skip: offset, descending: descending, cancellationToken: cancellationToken);
        var total = await _stateSpanService.CountStateSpansAsync(category, from: from, to: to, cancellationToken: cancellationToken);
        return Ok(new PaginatedResponse<StateSpan> { Data = data, Pagination = new PaginationInfo(limit, offset, total) });
    }

    /// <summary>
    /// Get all activity state spans (exercise, illness, travel). The three categories are merged
    /// before paging, so <c>offset</c> plus <c>limit</c> is capped at a lower ceiling than on other
    /// lists, and a page near it can hold fewer spans than asked for.
    /// </summary>
    /// <remarks>
    /// This read merges three categories in memory before it paginates, so the page is bounded by
    /// <see cref="V4ReadLimits.ClampMergedPage"/> rather than the plain page-size ceiling, and each
    /// category is fetched only as deep as the requested page reaches.
    /// </remarks>
    [HttpGet("activities")]
    [RequireScope(Scope.TreatmentsRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(PaginatedResponse<StateSpan>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PaginatedResponse<StateSpan>>> GetActivities(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        CancellationToken cancellationToken = default)
    {
        if (this.RejectInvalidSort(sort, out var descending) is { } invalid)
            return invalid;
        if (this.RejectDateSpan(from, to) is { } overlong)
            return overlong;

        offset = V4ReadLimits.ClampOffset(offset);
        limit = V4ReadLimits.ClampMergedPage(limit, offset);

        var allSpans = new List<StateSpan>();
        var total = 0;

        // Every span on the requested page is within the first offset + limit of its own category,
        // a sum ClampMergedPage has already held inside the merged window — or driven to a zero
        // limit, a page no category has to be read for at all.
        var perCategoryWindow = limit == 0 ? 0 : offset + limit;

        foreach (var category in StateSpanCategories.DrawnActivities)
        {
            var spans = await _stateSpanService.GetStateSpansAsync(category, from: from, to: to, count: perCategoryWindow, descending: descending, cancellationToken: cancellationToken);
            allSpans.AddRange(spans);
            total += await _stateSpanService.CountStateSpansAsync(category, from: from, to: to, cancellationToken: cancellationToken);
        }

        var ordered = descending
            ? allSpans.OrderByDescending(s => s.StartMills)
            : allSpans.OrderBy(s => s.StartMills);

        var paged = ordered.Skip(offset).Take(limit).ToList();
        return Ok(new PaginatedResponse<StateSpan> { Data = paged, Pagination = new PaginationInfo(limit, offset, total) });
    }

    /// <summary>
    /// Get a specific state span by ID
    /// </summary>
    [HttpGet("{id}")]
    [ScopeDecidedBy(typeof(StateSpanReadScopeGuard))]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(StateSpan), StatusCodes.Status200OK)]
    public async Task<ActionResult<StateSpan>> GetStateSpan(string id, CancellationToken cancellationToken = default)
    {
        var span = await _stateSpanService.GetStateSpanByIdAsync(id, cancellationToken);
        if (span == null || !StateSpanReadScopeGuard.CanRead(HttpContext.GetGrantedScopes(), span.Category))
            return NotFound();
        return Ok(span);
    }

    /// <summary>
    /// Create a new state span (manual entry)
    /// </summary>
    /// <remarks>
    /// A span carrying an `originalId` that a stored span already holds updates it. Over a span of the same
    /// `source` that a person moved to another category, only the start, end and state are written. Over a span
    /// of another source, nothing is written and the request is refused with `409 Conflict`. Over a span of a
    /// category the caller may not write, nothing is written and the request is refused with `403 Forbidden`. A span with no
    /// `startMills` is refused with `400 Bad Request`. A span that ends before it starts is refused with
    /// `400 Bad Request` and the code `state_span_ends_before_start`. A `DataExclusion` span with no `endMills`, or
    /// a span with none that updates one stored as a `DataExclusion`, is refused with `400 Bad Request` and the code
    /// `state_span_data_exclusion_without_end`.
    /// </remarks>
    [HttpPost]
    [ScopeDecidedBy(typeof(StateSpanWriteScopeGuard))]
    [ProducesResponseType(typeof(StateSpan), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<StateSpan>> CreateStateSpan(
        [FromBody] CreateStateSpanRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Category == StateSpanCategory.Profile)
            return ProfileSpanRefused();

        var missingScope = StateSpanWriteScopeGuard.FindMissingScope(
            HttpContext.GetGrantedScopes(), request.Category);
        if (missingScope is not null)
            return this.ForbiddenForScope(missingScope);

        var stored = request.Category == StateSpanCategory.PumpMode && !string.IsNullOrEmpty(request.OriginalId)
            ? await _stateSpanService.GetStateSpanByIdAsync(request.OriginalId, cancellationToken)
            : null;
        var stateSpan = new StateSpan
        {
            Category = request.Category,
            State = request.State,
            StartTimestamp = request.StartMills!.Value.ToUtcDateTime(),
            EndTimestamp = request.EndMills.HasValue ? request.EndMills.Value.ToUtcDateTime() : null,
            Source = request.Source ?? "manual",
            Metadata = request.Metadata.WithExpiredEndOf(stored?.Metadata),
            OriginalId = request.OriginalId,
        };

        if (stateSpan.EndTimestamp is { } end && end < stateSpan.StartTimestamp)
            return EndsBeforeStart(stateSpan.StartTimestamp, end);
        if (stateSpan.LeavesOutEveryLaterReading())
            return DataExclusionWithoutEnd();

        try
        {
            var created = await _stateSpanService.UpsertStateSpanAsync(
                stateSpan, StateSpanWriteScopeGuard.WritableCategories(HttpContext.GetGrantedScopes()), WriteOrigin.Live, cancellationToken);
            return CreatedAtAction(nameof(GetStateSpan), new { id = created.Id }, created);
        }
        catch (StateSpanCategoryRefusedException refused)
        {
            return this.ForbiddenForScope(StateSpanWriteScopeGuard.RequiredWriteScope(refused.Category));
        }
        catch (DataExclusionWithoutEndException)
        {
            return DataExclusionWithoutEnd();
        }
    }

    /// <summary>
    /// Update an existing state span
    /// </summary>
    /// <remarks>
    /// A field left out keeps its stored value. When the span would then end before it starts, nothing is written and
    /// the request is refused with `400 Bad Request` and the code `state_span_ends_before_start`. An end the span has
    /// only because a later span started is not a reason to refuse in the categories where a later span ends an open
    /// one (`Override`, `TemporaryTarget`, `PumpMode`, `Motion` and `LoopSuspension`): the span opens, and ends again
    /// at the next span that follows it, for a `LoopSuspension` the next one with the state `Running`. In any other
    /// category, send an end. Sending such a stored end back counts as leaving it out. An edit that would leave a
    /// `DataExclusion` span with no end is refused with `400 Bad Request` and the code
    /// `state_span_data_exclusion_without_end`.
    /// </remarks>
    [HttpPut("{id}")]
    [RemoteCommand(Invalidates = ["GetOpenStateSpans"])]
    [ScopeDecidedBy(typeof(StateSpanWriteScopeGuard))]
    [ProducesResponseType(typeof(StateSpan), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<StateSpan>> UpdateStateSpan(
        string id,
        [FromBody] UpdateStateSpanRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Category == StateSpanCategory.Profile)
            return ProfileSpanRefused();

        var existing = await _stateSpanService.GetStateSpanByIdAsync(id, cancellationToken);
        if (existing == null)
            return NotFound();

        // Both categories: moving a span out of one category and into another needs write access to
        // each, or a caller could relocate a record into a category it may not write.
        var missingScope = StateSpanWriteScopeGuard.FindMissingScope(
            HttpContext.GetGrantedScopes(), existing.Category, request.Category ?? existing.Category);
        if (missingScope is not null)
            return this.ForbiddenForScope(missingScope);

        var updated = new StateSpan
        {
            Id = existing.Id,
            Category = request.Category ?? existing.Category,
            State = request.State ?? existing.State,
            StartTimestamp = request.StartMills.HasValue
                ? request.StartMills.Value.ToUtcDateTime()
                : existing.StartTimestamp,
            EndTimestamp = request.EndMills.HasValue
                ? request.EndMills.Value.ToUtcDateTime()
                : existing.EndTimestamp,
            Metadata = request.Metadata is { } sent ? sent.WithExpiredEndOf(existing.Metadata) : existing.Metadata,
            OriginalId = existing.OriginalId,
        };
        DropUploadedDurationOf(updated, existing);

        try
        {
            var result = await this.AnnouncingRowsAsync(
                typeof(StateSpan), existing.RecordId is { } rowId ? [rowId] : [],
                () => _stateSpanService.UpdateStateSpanAsync(
                    id, updated, StateSpanWriteScopeGuard.WritableCategories(HttpContext.GetGrantedScopes()), WriteOrigin.Live, cancellationToken),
                cancellationToken);
            return result is null ? NotFound() : Ok(result);
        }
        catch (StateSpanCategoryRefusedException refused)
        {
            return this.ForbiddenForScope(StateSpanWriteScopeGuard.RequiredWriteScope(refused.Category));
        }
        catch (StateSpanEndsBeforeStartException refused)
        {
            return EndsBeforeStart(refused.Start, refused.End);
        }
        catch (DataExclusionWithoutEndException)
        {
            return DataExclusionWithoutEnd();
        }
    }

    /// <summary>
    /// Leaves out the length <paramref name="updated"/> was uploaded with when the edit gave it another end or start.
    /// </summary>
    private static void DropUploadedDurationOf(StateSpan updated, StateSpan existing)
    {
        if (updated.EndTimestamp is not { } end || end - updated.StartTimestamp == existing.EndTimestamp - existing.StartTimestamp)
            return;

        updated.Metadata = updated.Metadata.WithoutUploadedLength();
    }

    /// <summary>
    /// Delete a state span
    /// </summary>
    [HttpDelete("{id}")]
    [ScopeDecidedBy(typeof(StateSpanWriteScopeGuard))]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> DeleteStateSpan(string id, CancellationToken cancellationToken = default)
    {
        // The stored record's own category decides the scope, so the span has to be read first.
        var existing = await _stateSpanService.GetStateSpanByIdAsync(id, cancellationToken);
        if (existing == null)
            return NotFound();

        var missingScope = StateSpanWriteScopeGuard.FindMissingScope(
            HttpContext.GetGrantedScopes(), existing.Category);
        if (missingScope is not null)
            return this.ForbiddenForScope(missingScope);

        try
        {
            var deleted = await this.AnnouncingRowsAsync(
                typeof(StateSpan), existing.RecordId is { } row ? [row] : [],
                () => _stateSpanService.DeleteStateSpanAsync(
                    id, StateSpanWriteScopeGuard.WritableCategories(HttpContext.GetGrantedScopes()), WriteOrigin.Live, cancellationToken),
                cancellationToken);
            return deleted.Count == 0 ? NotFound() : NoContent();
        }
        catch (StateSpanCategoryRefusedException refused)
        {
            return this.ForbiddenForScope(StateSpanWriteScopeGuard.RequiredWriteScope(refused.Category));
        }
    }

    /// <summary>
    /// Restore a soft-deleted state span by the ID reads return for it. Returns <c>404 Not Found</c>
    /// when no soft-deleted span has the ID, and <c>409 Conflict</c> (the span stays deleted) when a
    /// live span holds its original id.
    /// </summary>
    /// <remarks>
    /// Returns <c>404 Not Found</c> when no soft-deleted span has the ID. A span is refused with
    /// <c>409 Conflict</c>, and stays deleted, when a live span holds its original id at the time of
    /// the restore. A span that another span superseded before the delete is not re-pointed at.
    /// </remarks>
    [HttpPost("{id}/restore")]
    [RemoteCommand]
    [ScopeDecidedBy(typeof(StateSpanWriteScopeGuard))]
    [ProducesResponseType(typeof(StateSpan), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<StateSpan>> RestoreStateSpan(string id, CancellationToken cancellationToken = default)
    {
        var deleted = await _stateSpanService.ResolveDeletedAsync([id], cancellationToken);
        if (deleted.Count == 0)
            return NotFound();

        var (rowId, (_, category)) = deleted.Single();
        var missingScope = StateSpanWriteScopeGuard.FindMissingScope(HttpContext.GetGrantedScopes(), category);
        if (missingScope is not null)
            return this.ForbiddenForScope(missingScope);

        try
        {
            var restored = await this.AnnouncingRowsAsync(
                typeof(StateSpan), [rowId],
                () => _stateSpanService.RestoreStateSpanAsync(rowId, WriteOrigin.Live, cancellationToken), cancellationToken);
            return Ok(restored);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Restore soft-deleted state spans by the IDs reads return for them. IDs that match no
    /// soft-deleted span are ignored. A span left deleted because a live span holds its original id
    /// is listed in <c>conflicts</c> by the ID sent; the rest of the batch is still restored. A restored
    /// span that lists do not show, because they already show another copy of it, is listed in
    /// <c>hidden</c> by the ID sent. Needs write access to the category of every span restored.
    /// </summary>
    /// <remarks>
    /// IDs that match no soft-deleted span are ignored. A span left deleted because a live span holds
    /// its original id is listed in <c>conflicts</c> by the ID sent; the rest of the batch is still
    /// restored. A restored span that lists do not show, because they already show another copy of
    /// it, is listed in <c>hidden</c> by the ID sent. The caller needs write access to the category of
    /// every span restored.
    /// </remarks>
    [HttpPost("restore")]
    [RemoteCommand]
    [ScopeDecidedBy(typeof(StateSpanWriteScopeGuard))]
    [ProducesResponseType(typeof(StateSpanBulkRestoreResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<StateSpanBulkRestoreResult>> BulkRestoreStateSpans(
        [FromBody] string[] ids, CancellationToken cancellationToken = default)
    {
        if (await this.ValidateEachAsync(ids, "State span id", cancellationToken) is { } rejected)
            return rejected;

        var deleted = await _stateSpanService.ResolveDeletedAsync(ids, cancellationToken);
        var missingScope = StateSpanWriteScopeGuard.FindMissingScope(
            HttpContext.GetGrantedScopes(), deleted.Values.Select(d => d.Category).Distinct().ToArray());
        if (missingScope is not null)
            return this.ForbiddenForScope(missingScope);

        var result = await this.AnnouncingRowsAsync(
            typeof(StateSpan), [.. deleted.Keys],
            () => _stateSpanService.BulkRestoreStateSpansAsync(deleted.Keys, WriteOrigin.Live, cancellationToken), cancellationToken);
        return Ok(new StateSpanBulkRestoreResult
        {
            Restored = result.Restored,
            Conflicts = result.Conflicts.Select(rowId => deleted[rowId].SentId).ToList(),
            Hidden = result.Hidden.Select(rowId => deleted[rowId].SentId).ToList(),
        });
    }

    private ObjectResult EndsBeforeStart(DateTime start, DateTime end) => this.ProblemWithCode(
        StateSpanProblemCodes.EndsBeforeStart,
        $"The end, {end:O}, is before the start, {start:O}.",
        StatusCodes.Status400BadRequest,
        "Bad Request");

    private ObjectResult DataExclusionWithoutEnd() => this.ProblemWithCode(
        StateSpanProblemCodes.DataExclusionWithoutEnd,
        "A span that is, or is stored as, a DataExclusion needs an end. Without one, statistics leave out every later reading.",
        StatusCodes.Status400BadRequest,
        "Bad Request");

    /// <summary>
    /// No <see cref="StateSpanCategory.Profile"/> span is written: a profile switch is a
    /// <see cref="Core.Models.V4.ProfileActivation"/>, written as a Profile Switch treatment.
    /// </summary>
    private ObjectResult ProfileSpanRefused() => this.BadRequestProblem("Profile switches are profile activations, read at /api/v4/profile/activations and written as Profile Switch treatments.");
}

/// <summary>The problem codes the state span endpoints answer with.</summary>
public static class StateSpanProblemCodes
{
    /// <summary>The span would end before it starts, so nothing was written.</summary>
    public const string EndsBeforeStart = "state_span_ends_before_start";

    /// <summary>A data exclusion would have no end, so nothing was written.</summary>
    public const string DataExclusionWithoutEnd = "state_span_data_exclusion_without_end";
}

#region Request Models

public class CreateStateSpanRequest
{
    public StateSpanCategory Category { get; set; }
    public string? State { get; set; }

    /// <summary>When the span starts, in Unix milliseconds. Required.</summary>
    public long? StartMills { get; set; }
    public long? EndMills { get; set; }
    public string? Source { get; set; }
    public Dictionary<string, object>? Metadata { get; set; }
    public string? OriginalId { get; set; }
}

/// <summary>A page of <see cref="StateSpan"/>s, with the categories the caller may not read.</summary>
public class StateSpanPage : PaginatedResponse<StateSpan>
{
    /// <summary>
    /// The categories left out of this page and its total because the caller may not read them. No span of
    /// one of them does not mean that none is active. Empty when nothing was left out.
    /// </summary>
    public IReadOnlyList<StateSpanCategory> OmittedCategories { get; set; } = [];
}

/// <summary>An exercise or a pump connection problem with no recorded end, as alert rules read it.</summary>
public class OpenStateSpan
{
    public string? Id { get; set; }
    public StateSpanCategory Category { get; set; }
    public string? State { get; set; }

    /// <summary>When the state started, in Unix milliseconds.</summary>
    public long StartMills { get; set; }

    /// <summary>True when the state is past its longest run, so that rules do not know whether it is active.</summary>
    public bool EndUnknown { get; set; }

    /// <summary>Whether the caller may give the state an end.</summary>
    public bool CanEnd { get; set; }
}

public class UpdateStateSpanRequest
{
    public StateSpanCategory? Category { get; set; }
    public string? State { get; set; }
    public long? StartMills { get; set; }
    public long? EndMills { get; set; }
    public Dictionary<string, object>? Metadata { get; set; }
}

#endregion
