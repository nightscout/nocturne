using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Filters;
using Nocturne.API.Helpers;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Controllers.V1;

/// <summary>
/// Nightscout treatments: treatment records. A client can list, read, create, update and delete treatments.
/// </summary>
/// <remarks>
/// Implements the /api/v1/treatments/* endpoints from the legacy JavaScript implementation.
/// </remarks>
/// <seealso cref="ITreatmentService"/>
/// <seealso cref="IDocumentProcessingService"/>
[ApiController]
[Tags("V1")]
[Route("api/v1/[controller]")]
[Authorize(Policy = PolicyNames.HasPermissions)]
[ErrorEnvelope]
public class TreatmentsController : ControllerBase
{
    private readonly ITreatmentService _treatmentService;
    private readonly IDocumentProcessingService _documentProcessingService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TreatmentsController> _logger;
    private readonly IRejectedUploadRecorder? _rejected;

    /// <summary>
    /// Initializes a new instance of <see cref="TreatmentsController"/>.
    /// </summary>
    /// <param name="treatmentService">Service handling treatment CRUD operations.</param>
    /// <param name="treatmentProcessingService">Service for async document ingestion and processing.</param>
    /// <param name="timeProvider">Clock for the legacy default find window.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="rejected">Keeps the treatments an upload may not write.</param>
    public TreatmentsController(
        ITreatmentService treatmentService,
        IDocumentProcessingService treatmentProcessingService,
        TimeProvider timeProvider,
        ILogger<TreatmentsController> logger,
        IRejectedUploadRecorder? rejected = null
    )
    {
        _rejected = rejected;
        _treatmentService = treatmentService;
        _documentProcessingService = treatmentProcessingService;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Get treatments with optional filtering and pagination
    /// </summary>
    /// <param name="find">MongoDB-style query filter for date range filtering</param>
    /// <param name="count">Maximum number of treatments to return (default: 100, or 1000 when a find is given)</param>
    /// <param name="skip">Number of treatments to skip for pagination (default: 0)</param>
    /// <param name="format">Output format (json, csv, tsv, txt)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Array of treatments ordered by most recent first, or as <c>sort</c> asks</returns>
    [HttpGet]
    [LegacyQuery("treatments", Sorts = true)]
    [NightscoutEndpoint("/api/v1/treatments")]
    [ProducesResponseType(typeof(Treatment[]), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.TreatmentsRead)]
    public async Task<ActionResult> GetTreatments(
        [FromQuery] string? find = null,
        [FromQuery] int? count = null,
        [FromQuery] int skip = 0,
        [FromQuery] string? format = null,
        CancellationToken cancellationToken = default
    )
    {
        var findQuery = LegacyFindQueryString.Resolve(HttpContext?.Request, find);

        _logger.LogDebug(
            "Treatments endpoint requested with count: {Count}, skip: {Skip}, findQuery: {FindQuery} from {RemoteIpAddress}",
            count,
            skip,
            LogText.Sanitize(findQuery),
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        // Validate skip parameter (negative is not valid)
        if (skip < 0)
        {
            skip = 0; // Normalize to 0 for Nightscout compatibility
        }

        var windowed = LegacyFindDateWindow.Apply(findQuery, _timeProvider.GetUtcNow());
        int? limit = count is { } requested ? LegacyReadLimits.ClampCount(requested) : null;
        var treatments = LegacyReadSort.Of(HttpContext?.Request, "treatments").Descending
            ? await _treatmentService.GetTreatmentsAsync(windowed, limit, skip, cancellationToken)
            : await _treatmentService.QueryTreatmentsAsync(
                new TreatmentQuery
                {
                    Find = windowed,
                    Count = limit ?? LegacyReadLimits.DefaultTreatmentCount(windowed),
                    Skip = skip,
                    ReverseResults = true,
                },
                cancellationToken);
        var treatmentArray = treatments.ToArray();

        _logger.LogDebug("Successfully retrieved {Count} treatments", treatmentArray.Length);

        // Set response headers for caching
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["Last-Modified"] = DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture);

        return Ok(treatmentArray);
    }

    /// <summary>
    /// Get a specific treatment by ID
    /// </summary>
    /// <param name="id">Treatment ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The treatment with the specified ID</returns>
    [HttpGet("{id}")]
    [NightscoutEndpoint("/api/v1/treatments/:id")]
    [ProducesResponseType(typeof(Treatment), 200)]
    [ProducesResponseType(404)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.TreatmentsRead)]
    public async Task<ActionResult<Treatment>> GetTreatmentById(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Treatment by ID endpoint requested for ID: {Id} from {RemoteIpAddress}",
            LogText.Sanitize(id),
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        if (string.IsNullOrWhiteSpace(id))
        {
            _logger.LogWarning("Invalid treatment ID: {Id}", LogText.Sanitize(id));
            return BadRequest("Treatment ID cannot be null or empty");
        }

        var treatment = await _treatmentService.GetTreatmentByIdAsync(id, cancellationToken);

        if (treatment == null)
        {
            _logger.LogDebug("Treatment not found with ID: {Id}", LogText.Sanitize(id));
            return NotFound($"Treatment with ID '{id}' not found");
        }

        _logger.LogDebug("Successfully retrieved treatment with ID: {Id}", LogText.Sanitize(id));

        // Set response headers for caching
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["Last-Modified"] = DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture);

        return Ok(treatment);
    }

    /// <summary>
    /// Create new treatments
    /// </summary>
    /// <param name="treatments">Treatments to create (can be single object or array)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Created treatments with assigned IDs</returns>
    [HttpPost]
    [AcceptsFormBody]
    [Authorize]
    [RequireScope(Scope.TreatmentsReadWrite)]
    [ScopeDecidedBy(typeof(ProfileSwitchWriteScopeGuard))]
    [NightscoutEndpoint("/api/v1/treatments")]
    [ProducesResponseType(typeof(Treatment[]), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    public async Task<ActionResult<Treatment[]>> CreateTreatments(
        [FromBody] JsonElement treatments,
        CancellationToken cancellationToken = default
    )
    {
        List<Treatment>? treatmentsToCreate;
        try
        {
            treatmentsToCreate = NightscoutUploadBody.ReadObjects(treatments, ByIdentifier);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Invalid JSON in create treatments request");
            return BadRequest("Invalid JSON format");
        }

        try
        {
            if (treatmentsToCreate is null)
            {
                _logger.LogWarning("Invalid JSON format for treatments");
                return BadRequest("Invalid JSON format. Expected object or array of treatments.");
            }
            if (treatmentsToCreate.Count == 0)
            {
                return NightscoutJsonBody.IsEmptyUpload(treatments)
                    ? Ok(Array.Empty<Treatment>())
                    : BadRequest("No treatments provided");
            }

            var prepared = PrepareTreatments(treatmentsToCreate);
            IReadOnlySet<Treatment> refused = new HashSet<Treatment>();
            if (await MissingScopeAsync(prepared, create: true, cancellationToken) is { } missingScope)
            {
                refused = await ProfileSwitchWriteScopeGuard.RefusedAsync(_treatmentService, prepared, cancellationToken);
                if (refused.Count == prepared.Count)
                    return this.ForbiddenForScope(missingScope);
            }

            var resultArray = await CreateOrReplaceAsync(prepared, refused, cancellationToken);

            _logger.LogDebug("Successfully created {Count} treatments", resultArray.Length);

            // Return 200 OK to match Nightscout behavior (not 201 Created)
            return Ok(resultArray);
        }
        catch (TreatmentBatchFailedException ex)
        {
            _logger.LogError(ex, "Failed to store a batch of treatments");
            // cgm-remote-monitor answers a failed insert with sendJSONStatus(res, 500, 'Mongo Error', err).
            return StatusCode(500, new { status = 500, message = "Mongo Error", description = ex.Message });
        }
    }

    /// <summary>
    /// Save the treatment identified by the <c>identifier</c> or <c>_id</c> in the body, inserting it
    /// when that id is not already stored. A treatment the user deleted is not restored: the response is 200 with an empty array.
    /// </summary>
    /// <remarks>
    /// Nightscout's save takes one document and matches on <c>identifier</c> before <c>_id</c>; see
    /// <see cref="SaveAsync"/> for the full match order.
    /// </remarks>
    /// <param name="treatment">Treatment to save, as a single object</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The saved treatment</returns>
    [HttpPut]
    [AcceptsFormBody]
    [Authorize]
    [RequireScope(Scope.TreatmentsReadWrite)]
    [ScopeDecidedBy(typeof(ProfileSwitchWriteScopeGuard))]
    [NightscoutEndpoint("/api/v1/treatments")]
    [ProducesResponseType(typeof(Treatment), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    public async Task<ActionResult<Treatment>> SaveTreatments(
        [FromBody] JsonElement treatment,
        CancellationToken cancellationToken = default
    )
    {
        if (treatment.ValueKind != JsonValueKind.Object)
            return BadRequest("Invalid treatment payload. Expected an object.");

        try
        {
            return await SaveAsync(NightscoutUploadBody.ReadObject(treatment, ByIdentifier)!, cancellationToken);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Invalid JSON in save treatment request");
            return BadRequest("Invalid JSON format");
        }
    }

    /// <summary>
    /// Save a treatment by ID, inserting it when the ID is not already stored
    /// </summary>
    /// <param name="id">Treatment ID to save</param>
    /// <param name="treatment">Treatment data</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Saved treatment</returns>
    [HttpPut("{id}")]
    [AcceptsFormBody]
    [Authorize]
    [RequireScope(Scope.TreatmentsReadWrite)]
    [ScopeDecidedBy(typeof(ProfileSwitchWriteScopeGuard))]
    [NightscoutEndpoint("/api/v1/treatments/:id")]
    [ProducesResponseType(typeof(Treatment), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    public async Task<ActionResult<Treatment>> UpdateTreatment(
        string id,
        [FromBody] Treatment treatment,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Update treatment endpoint requested for ID: {Id} from {RemoteIpAddress}",
            LogText.Sanitize(id),
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        if (string.IsNullOrWhiteSpace(id))
        {
            _logger.LogWarning("Invalid treatment ID: {Id}", LogText.Sanitize(id));
            return BadRequest("Treatment ID cannot be null or empty");
        }

        if (treatment == null)
        {
            _logger.LogWarning("Treatment data is null for update");
            return BadRequest("Treatment data cannot be null");
        }

        treatment.Id = await ReplacedTreatmentId.OfAsync(_treatmentService, id, treatment.Id, cancellationToken);
        return await SaveAsync(treatment, cancellationToken);
    }

    /// <summary>
    /// Delete a treatment by ID
    /// </summary>
    /// <param name="id">Treatment ID to delete</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Success status</returns>
    [HttpDelete("{id}")]
    [LegacyQuery("treatments")]
    [Authorize]
    [RequireScope(Scope.TreatmentsReadWrite)]
    [ScopeDecidedBy(typeof(ProfileSwitchWriteScopeGuard))]
    [ScopeDecidedBy(typeof(LegacyDeleteStatus), nameof(LegacyDeleteStatus.AnyId))]
    [NightscoutEndpoint("/api/v1/treatments/:id")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(403)]
    [ProducesResponseType(500)]
    public async Task<ActionResult> DeleteTreatment(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Delete treatment endpoint requested for ID: {Id} from {RemoteIpAddress}",
            LogText.Sanitize(id),
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        if (string.IsNullOrWhiteSpace(id))
        {
            _logger.LogWarning("Invalid treatment ID: {Id}", LogText.Sanitize(id));
            return BadRequest("Treatment ID cannot be null or empty");
        }

        if (id == LegacyDeleteStatus.AnyId)
        {
            return HttpContext?.HasScope(Scope.FullAccess) == true
                ? await BulkDeleteTreatments(cancellationToken)
                : Forbid();
        }

        if (await ProfileSwitchWriteScopeGuard.FindMissingScopeAsync(
                HttpContext!, _treatmentService, [], [id], create: false, cancellationToken) is { } missingScope)
            return this.ForbiddenForScope(missingScope);

        var deleted = await _treatmentService.DeleteTreatmentAsync(id, cancellationToken);

        _logger.LogDebug("Deleted treatment with ID {Id}: {Deleted}", LogText.Sanitize(id), deleted);

        return Ok(LegacyDeleteStatus.For(deleted ? 1 : 0));
    }

    /// <summary>
    /// Delete a Trio override by start time and type, or bulk delete with full access.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Number of treatments deleted</returns>
    [HttpDelete]
    [LegacyQuery("treatments")]
    [Authorize]
    [RequireScope(Scope.TreatmentsReadWrite)]
    [ScopeDecidedBy(typeof(TreatmentsController), nameof(TrioOverrideStart))]
    [ProducesResponseType(403)]
    [NightscoutEndpoint("/api/v1/treatments")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    public async Task<ActionResult> BulkDeleteTreatments(
        CancellationToken cancellationToken = default
    )
    {
        if (!HttpContext.HasScope(Scope.FullAccess))
        {
            if (TrioOverrideStart(Request.Query) is not { } start)
                return Forbid();

            var deleted = await _treatmentService.DeleteTrioOverrideAsync(start, cancellationToken);
            return deleted is { } count ? Ok(LegacyDeleteStatus.For(count)) : Forbid();
        }

        var find = LegacyFindQueryString.Resolve(Request, boundFind: null);

        if (!LegacyFindQueryString.HasConditions(find))
        {
            _logger.LogWarning("Bulk delete requested without find query - this is dangerous");
            return BadRequest(
                "Find query parameter is required for bulk delete to prevent accidental data loss"
            );
        }

        var deletedCount = await _treatmentService.DeleteTreatmentsAsync(
            LegacyFindDateWindow.Apply(find, _timeProvider.GetUtcNow()),
            cancellationToken
        );

        _logger.LogDebug("Successfully deleted {Count} treatments", deletedCount);

        return Ok(LegacyDeleteStatus.For(deletedCount));
    }

    private static long? TrioOverrideStart(IQueryCollection query)
    {
        if (!LegacyFindQueryString.HasTwoFilters(query)
            || query["find[eventType][$eq]"] is not [TreatmentTypes.Exercise]
            || query["find[created_at][$eq]"] is not [string at]
            || !IsoTimestamp.TryParse(at, out var start))
            return null;

        return start.ToUnixTimeMilliseconds();
    }

    /// <summary>
    /// Nightscout's save is an upsert. The treatment replaces the stored one its id names, else the
    /// one its <c>syncIdentifier</c> names, else, when it carries no id, the one its
    /// <see cref="TreatmentFallbackKey"/> matches (<see cref="ReplaceSameEventAsync"/>). Anything else goes
    /// through the create path, which keeps the client's id. Every write of a PUT is an edit, so it claims no
    /// stored record, including one the writer's history clamp hides.
    /// </summary>
    /// <remarks>
    /// A treatment the user deleted is not brought back: the save answers 200 with an empty array, as
    /// it saved nothing. Loop counts any other status as a failed upload and retries the whole carb
    /// batch, so a refusal would stall its later uploads.
    /// </remarks>
    private async Task<ActionResult<Treatment>> SaveAsync(
        Treatment treatment,
        CancellationToken cancellationToken
    )
    {
        var prepared = PrepareTreatments([treatment]).Single();
        if (await MissingScopeAsync([prepared], create: false, cancellationToken) is { } missingScope)
            return this.ForbiddenForScope(missingScope);

        try
        {
            return await SavePreparedAsync(prepared, cancellationToken);
        }
        catch (TreatmentRefusedException ex)
        {
            // NIGHTSCOUT-COMPAT: as for a refused create, see TreatmentEcho.
            return Ok(TreatmentEcho.Refused(prepared, ex.Message));
        }
        catch (RecreationBlockedException)
        {
            return NothingSaved(prepared.Id);
        }
    }

    private async Task<ActionResult<Treatment>> SavePreparedAsync(
        Treatment prepared,
        CancellationToken cancellationToken
    )
    {
        var keys = new[] { prepared.Id, prepared.SyncIdentifier }
            .OfType<string>()
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var key in keys)
        {
            if (await _treatmentService.UpdateV1TreatmentAsync(key, prepared, cancellationToken) is { } updated)
                return Ok(updated);
        }

        if (string.IsNullOrWhiteSpace(prepared.Id)
            && MayReplace(prepared)
            && await ReplaceSameEventAsync(
                prepared, await _treatmentService.FindSameEventIdAsync(prepared, upload: false, cancellationToken),
                upload: false, cancellationToken) is { } replaced)
            return Ok(replaced);

        foreach (var key in keys)
        {
            if (await _treatmentService.IsTreatmentDeletedByUserAsync(key, cancellationToken))
                return NothingSaved(key);
        }

        var created = await _treatmentService.CreateV1TreatmentsAsync(
            [prepared], upload: false, cancellationToken: cancellationToken);
        if (created.SkippedDeleted > 0)
            return NothingSaved(prepared.Id);

        // NIGHTSCOUT-COMPAT: Nightscout stores any document, so v1 clients take any 2xx as stored
        // and a 4xx or 5xx as a reason to resend forever. A treatment Nocturne cannot store is
        // answered 200 with the treatment echoed under TreatmentEcho's marker and kept in the
        // rejected uploads for the owner to see.
        return Ok(TreatmentEcho.InSubmittedOrder(created)[0]);
    }

    /// <summary>
    /// Stores each document, replacing the stored treatment its <see cref="TreatmentFallbackKey"/>
    /// matches when it carries no identity, as Nightscout's upsert does.
    /// </summary>
    /// <remarks>
    /// Documents are taken in runs that all have an identity, or that have none and share no time
    /// (<see cref="PreBolusSplit.TimesOf"/>), so no document of a run could match what another stores.
    /// The new ones of a run are written together, up to one that may replace a stored treatment. A run also
    /// ends before a document that names one of it by its <c>syncIdentifier</c> alone: the two are one treatment,
    /// and a refusal of the second keeps the first. A replacement the store refuses is answered as a refused
    /// create is (<see cref="TreatmentEcho"/>), and the documents after it are stored.
    /// Those <paramref name="refused"/> are not stored and are answered the same way, each after the run before it.
    /// </remarks>
    private async Task<Treatment[]> CreateOrReplaceAsync(
        List<Treatment> treatments,
        IReadOnlySet<Treatment> refused,
        CancellationToken cancellationToken
    )
    {
        var results = new List<Treatment>(treatments.Count);
        var run = new List<Treatment>();
        var runHasIdentity = false;
        var times = new HashSet<long>();

        await RefusedSwitches.KeepAsync(_rejected, _logger, treatments, refused);
        foreach (var treatment in treatments)
        {
            if (refused.Contains(treatment))
            {
                await WriteRunAsync();
                results.Add(TreatmentEcho.Refused(treatment, ProfileSwitchWriteScopeGuard.RefusalReason));
                continue;
            }

            var hasIdentity = !string.IsNullOrWhiteSpace(treatment.Id) || !string.IsNullOrWhiteSpace(treatment.SyncIdentifier);
            IReadOnlyList<long> own = hasIdentity ? [] : PreBolusSplit.TimesOf(treatment);
            var namesOneOfTheRun = hasIdentity && string.IsNullOrWhiteSpace(treatment.Id)
                && run.Exists(t => !string.IsNullOrWhiteSpace(t.Id) && t.SyncIdentifier == treatment.SyncIdentifier);
            if (run.Count > 0 && (hasIdentity != runHasIdentity || namesOneOfTheRun || times.Overlaps(own)))
                await WriteRunAsync();

            run.Add(treatment);
            runHasIdentity = hasIdentity;
            times.UnionWith(own);
        }

        await WriteRunAsync();
        return results.ToArray();

        async Task WriteRunAsync()
        {
            if (runHasIdentity)
                await CreateAsync(run);
            else
                await ReplaceOrCreateAsync(run);
            run.Clear();
            times.Clear();
        }

        async Task ReplaceOrCreateAsync(List<Treatment> unnamed)
        {
            var matches = await _treatmentService.FindSameEventIdsAsync([.. unnamed.Where(MayReplace)], upload: true, cancellationToken);
            var unmatched = new List<Treatment>();
            var written = false;
            foreach (var treatment in unnamed)
            {
                // Documents before one that may replace are stored first, so the answers keep the order sent.
                // Storing one can move the match to another time: the carbs split off a meal, or a treatment
                // whose time was edited and that the document names by its content.
                var matched = matches.TryGetValue(treatment, out var storedId);
                if (matched || _treatmentService.MayRepeatHidden(treatment))
                    await CreateUnmatchedAsync();
                if (matched && written)
                    storedId = await _treatmentService.FindSameEventIdAsync(treatment, upload: true, cancellationToken);

                try
                {
                    if (await ReplaceSameEventAsync(treatment, storedId, upload: true, cancellationToken) is not { } replaced)
                    {
                        unmatched.Add(treatment);
                        continue;
                    }

                    results.Add(replaced);
                    written = true;
                }
                catch (TreatmentRefusedException ex)
                {
                    results.Add(TreatmentEcho.Refused(treatment, ex.Message));
                }
            }

            await CreateUnmatchedAsync();

            async Task CreateUnmatchedAsync()
            {
                written |= unmatched.Count > 0;
                await CreateAsync(unmatched);
                unmatched.Clear();
            }
        }

        async Task CreateAsync(List<Treatment> created)
        {
            if (created.Count > 0)
                results.AddRange(TreatmentEcho.InSubmittedOrder(
                    await _treatmentService.CreateV1TreatmentsAsync([.. created], cancellationToken: cancellationToken)));
        }
    }

    // NIGHTSCOUT-COMPAT: Nightscout replaces the document a sent one matches with one sent with
    // isValid: false, which deletes it. A time and an event type do not name a treatment, and a dose
    // deleted by another record's upload leaves IOB and COB, so such a document replaces nothing. One with a
    // syncIdentifier does name a treatment, which the create path deletes.
    private static bool MayReplace(Treatment treatment) => treatment.IsValid != false;

    /// <summary>
    /// Replaces the stored treatment a document without an identity matches by its
    /// <see cref="TreatmentFallbackKey"/>, which Nightscout's upsert matches and <paramref name="storedId"/>
    /// names, and answers what the replace served; null when none is replaced. A treatment the writer's
    /// history clamp hides is matched too (<see cref="ITreatmentService.ReplaceHiddenSameEventAsync"/>). A POST's replace is an upload and
    /// claims a stored treatment that names no source or an import label; a PUT's is an edit and never does.
    /// </summary>
    private async Task<Treatment?> ReplaceSameEventAsync(
        Treatment treatment, string? storedId, bool upload, CancellationToken cancellationToken)
    {
        if (!MayReplace(treatment))
            return null;

        if (storedId is not { } id)
            return await _treatmentService.ReplaceHiddenSameEventAsync(treatment, upload, cancellationToken);

        treatment.LeavesCarbs = TreatmentFallbackKey.LeavesCarbs(treatment);
        return await (upload
            ? _treatmentService.ReplaceV1TreatmentAsync(id, treatment, cancellationToken)
            : _treatmentService.UpdateV1TreatmentAsync(id, treatment, cancellationToken));
    }

    private Task<string?> MissingScopeAsync(
        IReadOnlyCollection<Treatment> treatments, bool create, CancellationToken cancellationToken) =>
        ProfileSwitchWriteScopeGuard.FindMissingScopeAsync(
            HttpContext, _treatmentService, treatments, [], create, cancellationToken);

    private OkObjectResult NothingSaved(string? id)
    {
        _logger.LogDebug("Refused save of treatment {Id}: the user deleted it", LogText.Sanitize(id));
        return Ok(Array.Empty<Treatment>());
    }

    /// <summary>Keys a treatment on its <c>identifier</c> when it has one.</summary>
    private static readonly Action<Treatment, string> ByIdentifier = (treatment, identifier) => treatment.Id = identifier;

    private List<Treatment> PrepareTreatments(List<Treatment> treatments)
    {
        var processed = _documentProcessingService.ProcessDocuments(treatments).ToList();
        foreach (var treatment in processed)
            TakeEventTime(treatment);

        foreach (var treatment in processed.Where(t => string.IsNullOrWhiteSpace(t.EventType)))
        {
            treatment.EventType = UntypedTreatment.TypeOf(treatment);
        }

        return processed;
    }

    /// <summary>
    /// Dates a treatment at its <c>eventTime</c>, which the Care Portal sends beside the time it saves at, and drops the
    /// field. Nightscout does so in its v1 writes only, so a stored document that holds both keeps its <c>created_at</c>.
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout 15.0.9 answers 500 for one that does not parse. The treatment keeps its own time here.
    /// </remarks>
    private static void TakeEventTime(Treatment treatment)
    {
        if (UploaderTimestamp.TryParse(treatment.EventTime, out var at))
        {
            treatment.Mills = at.ToUnixTimeMilliseconds();
            treatment.Created_at = IsoTimestamp.Format(at);
        }

        treatment.EventTime = null;
    }
}
