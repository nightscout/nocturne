using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Filters;
using Nocturne.API.Helpers;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Models;

namespace Nocturne.API.Controllers.V3;

/// <summary>
/// Nightscout treatments, with paging, field selection, sorting and filtering. A client can list, read, create,
/// update, patch and delete treatments, add them in bulk, and read changes since a given modified time.
/// </summary>
/// <remarks>
/// Provides full V3 API compatibility with Nightscout treatments endpoints, at /api/v3/treatments.
/// </remarks>
/// <seealso cref="ITreatmentService"/>
/// <seealso cref="Treatment"/>
/// <seealso cref="BaseV3Controller{T}"/>
[ApiController]
[Tags("V3")]
[Route("api/v3/[controller]")]
[Authorize(Policy = PolicyNames.HasPermissions)]
public class TreatmentsController : BaseV3Controller<Treatment>
{
    private readonly ITreatmentService _treatmentService;
    private readonly IRejectedUploadRecorder? _rejected;

    public TreatmentsController(
        IDocumentProcessingService documentProcessingService,
        ITreatmentService treatmentService,
        ILogger<TreatmentsController> logger,
        IRejectedUploadRecorder? rejected = null
    )
        : base(documentProcessingService, logger)
    {
        _rejected = rejected;
        _treatmentService = treatmentService;
    }

    /// <summary>
    /// Get treatments with V3 API features including pagination, field selection, and advanced filtering.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// A Nightscout V3-compatible response containing <see cref="Treatment"/> objects
    /// wrapped in <c>{"status": 200, "result": [...]}</c>.
    /// </returns>
    /// <remarks>
    /// Supports the full V3 query parameter set including <see cref="V3FilterCriteria"/>-based filtering.
    /// </remarks>
    /// <response code="200">V3 collection of treatments.</response>
    /// <response code="400">Invalid request parameters.</response>
    /// <response code="500">Internal server error.</response>
    [HttpGet]
    [NightscoutEndpoint("/api/v3/treatments")]
    [ProducesResponseType(typeof(V3CollectionResponse<object>), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.TreatmentsRead)]
    [ErrorEnvelope]
    public async Task<ActionResult> GetTreatments(CancellationToken cancellationToken = default)
    {
        var parameters = ParseV3QueryParameters();

        // Convert V3 filter criteria (field$op=value) to MongoDB-style JSON query
        var findQuery = FindOf(parameters);

        var treatments = await _treatmentService.QueryTreatmentsAsync(
            new TreatmentQuery
            {
                Find = findQuery,
                IncludesDeletedWhenNamed = false,
                Count = parameters.Limit,
                Skip = parameters.Offset,
                ReverseResults = !parameters.Sort.Descending,
                SortField = ReadSortFieldOf(parameters.Sort),
            },
            cancellationToken
        );

        var treatmentsList = treatments.ToList();

        _logger.LogDebug(
            "Successfully returned {Count} treatments with V3 format",
            treatmentsList.Count
        );

        // Return Nightscout V3-compatible response: {"status": 200, "result": [...]}
        return CreateV3SuccessResponse(ApplyFieldSelection(treatmentsList, parameters.Fields).ToList());
    }

    /// <summary>
    /// Get a specific treatment by ID with V3 format
    /// </summary>
    /// <param name="id">Treatment ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The treatment in V3 format, in the V3 envelope</returns>
    [HttpGet("{id}")]
    [NightscoutEndpoint("/api/v3/treatments/:id")]
    [ProducesResponseType(typeof(V3Envelope<Treatment>), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.TreatmentsRead)]
    [ErrorEnvelope]
    public async Task<ActionResult<V3Envelope<Treatment>>> GetTreatment(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("V3 treatment by ID requested: {Id}", id);

        var treatment = await _treatmentService.GetTreatmentByIdAsync(id, cancellationToken);

        if (treatment == null)
            return await TreatmentMissingAsync(id, cancellationToken);

        // Set appropriate headers
        Response.Headers["ETag"] = FormatCursorETag(treatment.SrvModified ?? treatment.Mills);
        Response.Headers["Cache-Control"] = "private, max-age=60";

        // No Last-Modified and no 304: see DocumentNotModified.
        return CreateV3SuccessResponse(ApplyFieldSelection([treatment], RequestedFields()).First());
    }

    /// <summary>
    /// Create a new treatment via V3 API, or replace the stored one it is of: the one its <c>identifier</c> names, or,
    /// when it has none, the one of the same device, time and event type. The response to a replace is 200 with <c>isDeduplication: true</c>.
    /// </summary>
    /// <param name="treatment">The <see cref="Treatment"/> to create.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The <see cref="V3CreateResponse"/> for the created or already stored treatment.</returns>
    /// <remarks>
    /// AAPS sends a treatment again when it got no answer, with what was changed since. One sent with
    /// <c>isValid: false</c> deletes the treatment its <c>identifier</c> names.
    /// Treatments are routed through <see cref="ITreatmentService"/> which handles
    /// StateSpan creation for temp basals and other event-type-specific processing.
    /// </remarks>
    /// <response code="201">Treatment created successfully.</response>
    /// <response code="200">Treatment replaced the stored one.</response>
    /// <response code="400">Invalid treatment data, or a value the store can never keep; the refusal is kept in the rejected uploads.</response>
    /// <response code="500">Internal server error.</response>
    [HttpPost]
    [V3UploadDate]
    [Authorize]
    [RequireScope(Scope.TreatmentsReadWrite)]
    [ScopeDecidedBy(typeof(ProfileSwitchWriteScopeGuard))]
    [NightscoutEndpoint("/api/v3/treatments")]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(typeof(V3CreateResponse), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    [BufferRequestBody]
    [KeepsUnreadDoses]
    public async Task<ActionResult> CreateTreatment(
        [FromBody] Treatment treatment,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("V3 treatment creation requested");

        if (treatment == null)
        {
            return CreateV3ErrorResponse(400, "Treatment data is required");
        }

        var sent = await SentBodyAsync(cancellationToken);
        UnreadDoseFields.KeepSent(treatment, sent);
        treatment.Id = NightscoutJsonBody.IdentifierOf(sent) ?? treatment.Id;
        var existingTreatment = await FindStoredAsync(treatment, cancellationToken);
        var processedTreatment = _documentProcessingService.ProcessTreatment(treatment);

        var missingScope = await ProfileSwitchWriteScopeGuard.FindMissingScopeAsync(
            HttpContext, _treatmentService, [processedTreatment], existingTreatment?.Id is { } found ? [found] : [],
            create: existingTreatment is null, cancellationToken);
        if (missingScope is not null)
            return this.ForbiddenForScope(missingScope);

        if (existingTreatment is null && treatment.Id is { Length: > 0 } named
            && (await IsErasedAsync(V3Collection.Treatments, named, cancellationToken)
                || (treatment.IsValid != false && await _treatmentService.IsTreatmentDeletedByUserAsync(named, cancellationToken))))
            return V3Deduplicated(treatment.Id, srvModified: null);

        // A create with isValid: false is not a duplicate of the treatment its id names: it deletes it
        // (InvalidUploads in Services/V4).
        var refused = existingTreatment is { Id: { } storedId } && treatment.IsValid != false
            ? UnwrittenUpdateAnswer(
                V3Collection.Treatments, sent, ToV3Document(existingTreatment, storedId), storedId,
                replace: true, deduplication: true)
            : null;
        if (refused is not null)
        {
            // One matched by its time to a treatment that names no uploader is a dose of its own, not a refused change.
            if (!string.IsNullOrEmpty(treatment.Id) || TreatmentFallbackKey.IsSameUploader(treatment, existingTreatment!))
                return refused;
            existingTreatment = null;
        }

        if (existingTreatment is { Id: { } existingId } && treatment.IsValid != false)
        {
            // By the id the client named, which may be one of a meal's carbs alone. A treatment found by its time is named
            // by its own row, as reads can serve it under the id of another source's copy.
            var target = string.IsNullOrEmpty(treatment.Id) ? existingTreatment.RecordId?.ToString() ?? existingId : treatment.Id;
            // The match does not compare the amounts of one uploader's documents.
            processedTreatment.LeavesCarbs = string.IsNullOrEmpty(treatment.Id)
                && TreatmentFallbackKey.LeavesCarbs(processedTreatment) && existingTreatment.Insulin == processedTreatment.Insulin;
            Treatment? replaced;
            try
            {
                replaced = await _treatmentService.ReplaceTreatmentAsync(
                    target, processedTreatment, cancellationToken);
            }
            catch (TreatmentRefusedException ex)
            {
                return TreatmentRefused(ex.Message);
            }

            if (replaced is not null)
            {
                // Of a meal's carbs, their own: the replace answers the meal, and a delete by its id takes the insulin too
                var written = await FindUploadAsync(target, treatment.EventType, cancellationToken);
                return V3Deduplicated(written?.Id ?? replaced.Id ?? existingId, written?.SrvModified ?? replaced.SrvModified);
            }

            treatment.Id = target;
        }

        // Route through TreatmentService which handles StateSpan creation for temp basals
        var created = await _treatmentService.CreateTreatmentsAsync(
            [processedTreatment],
            cancellationToken: cancellationToken
        );

        if (created.Rejected is [{ Reason: var reason }])
            return TreatmentRefused(reason);

        if (existingTreatment != null)
            return V3Deduplicated(existingTreatment.Id, srvModified: null);

        var createdTreatment = created[0];

        _logger.LogDebug("Successfully created V3 treatment {Id}", createdTreatment.Id);

        return V3Created(nameof(GetTreatment), createdTreatment.Id);
    }

    /// <summary>
    /// Create multiple treatments via V3 API (bulk operation)
    /// </summary>
    /// <param name="treatments">Treatments to create</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Created treatments</returns>
    [HttpPost("bulk")]
    [Authorize]
    [RequireScope(Scope.TreatmentsReadWrite)]
    [ScopeDecidedBy(typeof(ProfileSwitchWriteScopeGuard))]
    [NightscoutEndpoint("/api/v3/treatments/bulk")]
    [ProducesResponseType(typeof(Treatment[]), 201)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    [BufferRequestBody]
    [KeepsUnreadDoses]
    public async Task<ActionResult<Treatment[]>> CreateTreatments(
        [FromBody] Treatment[] treatments,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "V3 bulk treatment creation requested for {Count} treatments",
            treatments?.Length ?? 0
        );

        if (treatments == null || treatments.Length == 0)
        {
            return CreateV3ErrorResponse(
                400,
                "Treatments data is required",
                "Request body must contain at least one treatment"
            );
        }

        // Validate bulk limit
        if (treatments.Length > 1000)
        {
            return CreateV3ErrorResponse(
                400,
                "Too many treatments",
                "Bulk operations are limited to 1000 treatments per request"
            );
        }

        foreach (var (treatment, sent) in treatments.Zip((await SentBodyAsync(cancellationToken)).EnumerateArray()))
            UnreadDoseFields.KeepSent(treatment, sent);

        // Process all treatments
        var processedTreatments = treatments
            .Select(treatment => _documentProcessingService.ProcessTreatment(treatment))
            .ToList();

        var missingScope = await ProfileSwitchWriteScopeGuard.FindMissingScopeAsync(
            HttpContext, _treatmentService, processedTreatments, [], create: true, cancellationToken);
        IReadOnlySet<Treatment> refused = new HashSet<Treatment>();
        if (missingScope is not null)
        {
            refused = await ProfileSwitchWriteScopeGuard.RefusedAsync(_treatmentService, processedTreatments, cancellationToken);
            if (refused.Count == processedTreatments.Count)
                return this.ForbiddenForScope(missingScope);
        }

        // Save to database
        var createdTreatments = await _treatmentService.CreateTreatmentsAsync(
            processedTreatments.Where(t => !refused.Contains(t)).ToList(),
            cancellationToken: cancellationToken
        );

        await RefusedSwitches.KeepAsync(_rejected, _logger, processedTreatments, refused);
        var createdArray = RefusedSwitches.InSubmittedOrder(
            TreatmentEcho.InSubmittedOrder(createdTreatments), processedTreatments, refused);
        _logger.LogDebug(
            "Successfully created {Count} V3 treatments via bulk operation",
            createdTreatments.Count
        );

        return StatusCode(201, createdArray);
    }

    /// <summary>
    /// Update a treatment via V3 API
    /// </summary>
    /// <param name="id">Treatment ID</param>
    /// <param name="treatment">Updated treatment data</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200, "lastModified": ...}</c> on success</returns>
    /// <response code="200">Treatment replaced.</response>
    /// <response code="201">No treatment was stored under the ID, and this one now is.</response>
    /// <response code="400">The treatment changes a field the client may not modify, is invalid, or holds a value the store can never keep; the refusal is kept in the rejected uploads.</response>
    /// <response code="410">The treatment was deleted.</response>
    /// <response code="500">Internal server error.</response>
    [HttpPut("{id}")]
    [V3UploadDate]
    [Authorize]
    [BufferRequestBody]
    [KeepsUnreadDoses]
    [RequireScope(Scope.TreatmentsReadWrite)]
    [ScopeDecidedBy(typeof(ProfileSwitchWriteScopeGuard))]
    [NightscoutEndpoint("/api/v3/treatments/:id")]
    [ProducesResponseType(200)]
    [ProducesResponseType(412)]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(410)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> UpdateTreatment(
        string id,
        [FromBody] Treatment treatment,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("V3 treatment update requested for {Id}", id);

        try
        {
            if (treatment == null)
            {
                return CreateV3ErrorResponse(400, "Treatment data is required");
            }

            var sent = await SentBodyAsync(cancellationToken);
            if (EmptyBodyRefusal(sent) is { } empty)
                return empty;

            UnreadDoseFields.KeepSent(treatment, sent);
            var routeId = id;
            id = await ReplacedTreatmentId.OfAsync(
                _treatmentService, routeId, NightscoutJsonBody.IdentifierOf(sent) ?? treatment.Id, cancellationToken);
            treatment.Id = id;
            var processedTreatment = _documentProcessingService.ProcessTreatment(treatment);

            var missingScope = await ProfileSwitchWriteScopeGuard.FindMissingScopeAsync(
                HttpContext, _treatmentService, [processedTreatment], [routeId, id], create: false, cancellationToken);
            if (missingScope is not null)
                return this.ForbiddenForScope(missingScope);

            var stored = await _treatmentService.GetTreatmentToEditAsync(id, cancellationToken);
            if (stored is not null)
                stored = await UploadBesideDoseAsync(stored, treatment.EventType, cancellationToken) ?? stored;
            if (stored is null && treatment.IsValid == false)
                return ImmutableFieldRefusal("isValid");

            if (stored is not null
                && (UnwrittenUpdateAnswer(
                        V3Collection.Treatments, sent, ToV3Document(stored, stored.Id), id, replace: true)
                    ?? UndatedReplaceRefusal(sent)) is { } answer)
                return answer;

            // Update in database
            var updatedTreatment = await _treatmentService.UpdateTreatmentAsync(
                id,
                processedTreatment,
                cancellationToken
            );

            if (updatedTreatment == null)
                return await CreateMissingAsync(id, processedTreatment, sent, cancellationToken);

            _logger.LogDebug("Successfully updated V3 treatment {Id}", id);

            return V3Replaced();
        }
        catch (TreatmentRefusedException ex)
        {
            return TreatmentRefused(ex.Message);
        }
    }

    /// <summary>
    /// Delete a treatment via V3 API
    /// </summary>
    /// <param name="id">Treatment ID</param>
    /// <param name="permanent"><c>true</c> to erase the treatment rather than keep it as deleted.</param>
    /// <param name="tombstones">The tombstones of deleted documents.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200}</c> on success</returns>
    /// <response code="200">The treatment was deleted, deleted again, or erased.</response>
    /// <response code="404">No treatment was stored under the id, or it was erased.</response>
    [HttpDelete("{id}")]
    [Authorize]
    [RequireScope(Scope.TreatmentsReadWrite)]
    [ScopeDecidedBy(typeof(ProfileSwitchWriteScopeGuard))]
    [NightscoutEndpoint("/api/v3/treatments/:id")]
    [ProducesResponseType(200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> DeleteTreatment(
        string id,
        [FromQuery] string? permanent,
        [FromServices] ITombstoneStore tombstones,
        CancellationToken cancellationToken = default
    )
    {
        var missingScope = await ProfileSwitchWriteScopeGuard.FindMissingScopeAsync(
            HttpContext, _treatmentService, [], [id], create: false, cancellationToken);
        if (missingScope is not null)
            return this.ForbiddenForScope(missingScope);

        return await V3DeleteAsync(
            tombstones,
            V3Collection.Treatments,
            permanent,
            ct => _treatmentService.DeleteTreatmentAsync(id, ct),
            ct => _treatmentService.GetTreatmentTombstonesAsync(id, ct),
            "Treatment not found",
            $"No treatment found with ID: {id}",
            cancellationToken);
    }

    /// <summary>
    /// Get treatments modified since a given timestamp (for AAPS incremental sync).
    /// </summary>
    /// <param name="lastModified">Unix timestamp in milliseconds. Only treatments modified after this time are returned.</param>
    /// <param name="limit">Maximum number of treatments to return (1-1000, default 1000).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>V3 collection of <see cref="Treatment"/> objects modified since the given timestamp.</returns>
    /// <response code="200">Treatments modified since the given timestamp.</response>
    /// <response code="500">Internal server error.</response>
    [HttpGet("history/{lastModified:long}")]
    [NightscoutEndpoint("/api/v3/treatments/history/{lastModified}")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.TreatmentsRead)]
    [ErrorEnvelope]
    public Task<ActionResult> GetTreatmentHistory(
        long lastModified,
        [FromQuery] int limit = MaxLimit,
        CancellationToken cancellationToken = default
    ) => HistoryAsync(lastModified, limit, cancellationToken);

    /// <summary>
    /// Get treatments written or deleted at or after the time in the <c>Last-Modified</c> request header, cut to the
    /// whole second. The answer is that of the form with the time in the path.
    /// </summary>
    /// <param name="limit">Maximum number of treatments to return (1-1000, default 1000).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">Changes at or after the given time.</response>
    /// <response code="400">The header is missing or holds no time.</response>
    [HttpGet("history")]
    [NightscoutEndpoint("/api/v3/treatments/history")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.TreatmentsRead)]
    [ErrorEnvelope]
    public Task<ActionResult> GetTreatmentHistorySinceHeader(
        [FromQuery] int limit = MaxLimit,
        CancellationToken cancellationToken = default
    ) => HistoryAsync(lastModified: null, limit, cancellationToken);

    private Task<ActionResult> HistoryAsync(long? lastModified, int limit, CancellationToken cancellationToken) =>
        CreateV3ClockHistoryResponseAsync(
            "treatment",
            lastModified,
            limit,
            (since, take) =>
                _treatmentService.GetTreatmentsModifiedSinceAsync(since, take, cancellationToken),
            t => t.SrvModified ?? t.Mills,
            records => records
        );

    /// <summary>
    /// Partially update a treatment via V3 API (JSON merge-patch).
    /// Used by AAPS to update Temp Basal duration, endId, etc.
    /// </summary>
    /// <param name="id">The treatment ID to patch.</param>
    /// <param name="patchData">JSON merge-patch data to apply to the existing <see cref="Treatment"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>{"status": 200}</c> on success</returns>
    /// <remarks>
    /// Delegates to <see cref="ITreatmentService.PatchTreatmentAsync"/> which applies JSON merge-patch
    /// semantics. This is critical for AAPS which uses PATCH to update Temp Basal end times and durations.
    /// </remarks>
    /// <response code="200">Treatment patched successfully.</response>
    /// <response code="400">The patch changes a field the client may not modify, such as <c>date</c> or <c>isValid</c>; or it cannot be read, as when it names a <c>created_at</c> that gives no time; or it leaves a value the store can never keep, which is kept in the rejected uploads.</response>
    /// <response code="404">Treatment not found.</response>
    /// <response code="410">The treatment was deleted.</response>
    /// <response code="500">Internal server error.</response>
    [HttpPatch("{id}")]
    [Authorize]
    [RequireScope(Scope.TreatmentsReadWrite)]
    [ScopeDecidedBy(typeof(ProfileSwitchWriteScopeGuard))]
    [NightscoutEndpoint("/api/v3/treatments/:id")]
    [ProducesResponseType(200)]
    [ProducesResponseType(412)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> PatchTreatment(
        string id,
        [FromBody] JsonElement patchData,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("V3 treatment PATCH requested for {Id}", id);

        if (EmptyBodyRefusal(patchData) is { } empty)
            return empty;

        if (await _treatmentService.GetTreatmentToEditAsync(id, cancellationToken) is not { } stored)
        {
            await _treatmentService.EditHeldFoodLogAsync(id, treatment: null, patchData, cancellationToken);
            return await TreatmentMissingAsync(id, cancellationToken);
        }

        var missingScope = await ProfileSwitchWriteScopeGuard.FindMissingScopeAsync(
            HttpContext, _treatmentService, _treatmentService.Patched(stored, patchData) is { } patched ? [patched] : [], [id], create: false, cancellationToken);
        if (missingScope is not null)
            return this.ForbiddenForScope(missingScope);

        if (patchData.ValueKind == JsonValueKind.Object && patchData.TryGetProperty("eventType", out var sentType) && sentType.ValueKind == JsonValueKind.String)
            stored = await UploadBesideDoseAsync(stored, sentType.GetString(), cancellationToken) ?? stored;

        if (UnwrittenUpdateAnswer(
                V3Collection.Treatments, patchData, ToV3Document(stored, stored.Id), id, replace: false) is { } answer)
            return answer;

        Treatment? result;
        try
        {
            result = await _treatmentService.PatchTreatmentAsync(id, patchData, cancellationToken);
        }
        catch (TreatmentRefusedException ex)
        {
            return TreatmentRefused(ex.Message);
        }

        if (result == null)
            return await TreatmentMissingAsync(id, cancellationToken);

        _logger.LogDebug("Successfully patched V3 treatment {Id}", id);

        return V3Patched();
    }

    #region Helper Methods

    /// <summary><see cref="ITreatmentService.GetUploadBesideDoseAsync"/>, for a stored treatment and an event type sent.</summary>
    private async Task<Treatment?> UploadBesideDoseAsync(Treatment stored, string? eventType, CancellationToken ct) =>
        eventType is not null && stored.EventType != eventType && (stored.Insulin is > 0 || TreatmentFallbackKey.HoldsFood(stored))
            ? await _treatmentService.GetUploadBesideDoseAsync(stored, eventType, ct)
            : null;

    /// <summary>The upload <paramref name="id"/> names, as one of <paramref name="eventType"/> where it is.</summary>
    private async Task<Treatment?> FindUploadAsync(string id, string? eventType, CancellationToken ct) =>
        await _treatmentService.GetUploadedTreatmentAsync(id, ct) is { } upload
            ? await UploadBesideDoseAsync(upload, eventType, ct) ?? upload
            : null;

    /// <summary>The first upload of <paramref name="stored"/> that <paramref name="treatment"/> repeats with its dose, or null.</summary>
    private async Task<Treatment?> FindUploadBesideDoseAsync(
        Treatment treatment, IEnumerable<Treatment> stored, CancellationToken ct)
    {
        var asServed = treatment.ShallowCopy();
        foreach (var dose in stored)
        {
            asServed.EventType = dose.EventType;
            if (TreatmentFallbackKey.IsSameV3Document(asServed, dose)
                && await UploadBesideDoseAsync(dose, treatment.EventType, ct) is { } upload)
                return upload;
        }

        return null;
    }

    /// <summary>The stored treatment a create is of: the one its id names, else the one it is a repeat of.</summary>
    private async Task<Treatment?> FindStoredAsync(Treatment treatment, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(treatment.Id))
            return await FindUploadAsync(treatment.Id, treatment.EventType, ct);

        // A time and an event type name no treatment to delete (V1 TreatmentsController.ReplaceSameEventAsync).
        if (treatment.IsValid == false || treatment.Mills <= 0 || !RepresentableInstant.Holds(treatment.Mills))
            return null;

        var typed = treatment.ShallowCopy();
        typed.EventType = UntypedTreatment.TypeOf(treatment);
        var uploads = await _treatmentService.GetUploadsAtAsync(treatment.Mills, ct);
        if (uploads.Count == 0)
            return null;

        var ofTheApp = TreatmentFallbackKey.OfTheApp(typed, uploads);
        var own = await FindUploadBesideDoseAsync(typed, ofTheApp, ct)
            ?? ofTheApp.FirstOrDefault(stored => TreatmentFallbackKey.IsSameV3Document(typed, stored))
            ?? await FindUploadBesideDoseAsync(typed, uploads.OrderByDescending(stored => TreatmentFallbackKey.IsSameUploader(typed, stored)), ct);
        return own ?? (await _treatmentService.GetTreatmentsByRangeAsync(treatment.Mills, treatment.Mills, ct))
            .Where(stored => TreatmentFallbackKey.IsSameV3Document(typed, stored))
            .OrderByDescending(stored => TreatmentFallbackKey.IsSameUploader(typed, stored))
            .FirstOrDefault();
    }

    /// <summary>Stores a replace of a document that is not there under the id its path names, as Nightscout does.</summary>
    private async Task<ActionResult> CreateMissingAsync(string id, Treatment treatment, JsonElement sent, CancellationToken ct)
    {
        if (await IsErasedAsync(V3Collection.Treatments, id, ct)
            || (await _treatmentService.GetTreatmentTombstonesAsync(id, ct)).Count > 0)
        {
            if (UndatedReplaceRefusal(sent) is null)
                await _treatmentService.EditHeldFoodLogAsync(id, treatment, patchData: default, ct);
            return await TreatmentMissingAsync(id, ct);
        }

        if (UndatedReplaceRefusal(sent) is { } undated)
            return undated;

        treatment.Id = id;
        var created = await _treatmentService.CreateTreatmentsAsync([treatment], cancellationToken: ct);
        return created.Rejected is [{ Reason: var reason }]
            ? TreatmentRefused(reason)
            : V3Created(nameof(GetTreatment), created[0].Id);
    }

    private Task<ActionResult> TreatmentMissingAsync(string id, CancellationToken ct) =>
        V3MissingAsync(
            _treatmentService.GetTreatmentTombstonesAsync(id, ct),
            "Treatment not found",
            $"No treatment found with ID: {id}");

    private ActionResult TreatmentRefused(string reason) =>
        CreateV3ErrorResponse(400, reason);

    #endregion
}
