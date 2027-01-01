using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Authorization;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Filters;
using Nocturne.API.Helpers;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Extensions;
namespace Nocturne.API.Controllers.V3;

/// <summary>
/// Nightscout entries: sensor glucose, meter glucose and calibration documents, with paging, field selection,
/// sorting and filtering. A client can list, read, create, update, patch and delete entries, add them in bulk,
/// and read changes since a given modified time.
/// </summary>
/// <remarks>
/// Provides full V3 API compatibility with Nightscout entries endpoints, at /api/v3/entries.
/// </remarks>
/// <seealso cref="IEntryService"/>
/// <seealso cref="Entry"/>
/// <seealso cref="BaseV3Controller{T}"/>
[ApiController]
[Tags("V3")]
[Route("api/v3/[controller]")]
[Authorize(Policy = PolicyNames.HasPermissions)]
public class EntriesController : BaseV3Controller<Entry>
{
    private readonly IEntryService _entryService;

    public EntriesController(
        IDocumentProcessingService documentProcessingService,
        IEntryService entryService,
        ILogger<EntriesController> logger
    )
        : base(documentProcessingService, logger)
    {
        _entryService = entryService;
    }

    /// <summary>
    /// Get entries with V3 API features including pagination, field selection, and advanced filtering.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// A Nightscout V3-compatible response containing <see cref="Entry"/> objects
    /// wrapped in <c>{"status": 200, "result": [...]}</c>.
    /// </returns>
    /// <remarks>
    /// Supports the full V3 query parameter set: limit, offset, fields, sort, sort$desc, filter,
    /// and <see cref="V3FilterCriteria"/>-based filtering (e.g., <c>type$eq=sgv</c>).
    /// Entries are transformed to the V3 response format via <c>ToV3Responses()</c> before being returned.
    /// </remarks>
    /// <response code="200">V3 collection of entries.</response>
    /// <response code="400">Invalid request parameters.</response>
    /// <response code="500">Internal server error.</response>
    [HttpGet]
    [NightscoutEndpoint("/api/v3/entries")]
    [ProducesResponseType(typeof(V3CollectionResponse<object>), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.GlucoseRead)]
    [ErrorEnvelope]
    public async Task<ActionResult> GetEntries(CancellationToken cancellationToken = default)
    {
        var parameters = ParseV3QueryParameters();

        // Convert V3 parameters to V1 query for backend compatibility
        var type = ExtractTypeFromFilter(parameters.Filter);

        // Convert V3 filter criteria (field$op=value) to MongoDB-style JSON query
        var findQuery = FindOf(parameters);

        var entries = await _entryService.QueryEntriesAsync(
            new EntryQuery
            {
                Type = type,
                Find = findQuery,
                IncludesDeletedWhenNamed = false,
                Count = parameters.Limit,
                Skip = parameters.Offset,
                ReverseResults = !parameters.Sort.Descending,
                SortField = ReadSortFieldOf(parameters.Sort),
            },
            cancellationToken
        );

        var entriesList = entries.ToList();

        // Transform entries to V3 response format with computed fields
        var v3Entries = entriesList.ToV3Responses().ToList();

        _logger.LogDebug(
            "Successfully returned {Count} entries with V3 format",
            entriesList.Count
        );

        // Return Nightscout V3-compatible response with transformed V3 entries
        return CreateV3SuccessResponse(ApplyFieldSelection(v3Entries, parameters.Fields).ToList());
    }

    /// <summary>
    /// Get a specific entry by ID with V3 format
    /// </summary>
    /// <param name="id">Entry ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The entry in V3 format, in the V3 envelope</returns>
    [HttpGet("{id}")]
    [NightscoutEndpoint("/api/v3/entries/:id")]
    [ProducesResponseType(typeof(V3Envelope<EntryV3Response>), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.GlucoseRead)]
    [ErrorEnvelope]
    public async Task<ActionResult<V3Envelope<EntryV3Response>>> GetEntry(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("V3 entry by ID requested: {Id}", LogText.Sanitize(id));

        var entry = await _entryService.GetEntryByIdAsync(id, cancellationToken);

        if (entry == null)
            return await EntryMissingAsync(id, cancellationToken);

        // Set appropriate headers
        Response.Headers["ETag"] = FormatCursorETag(entry.SrvModified ?? entry.Mills);
        Response.Headers["Cache-Control"] = "private, max-age=60";

        // No Last-Modified and no 304: see DocumentNotModified.
        return CreateV3SuccessResponse(ApplyFieldSelection([entry.ToV3Response()], RequestedFields()).First());
    }

    /// <summary>
    /// Create a new entry via V3 API, or replace the stored one it is of: the one its <c>identifier</c> names, or the one
    /// of the same device, type and time. The response to a replace is 200 with <c>isDeduplication: true</c>.
    /// </summary>
    /// <param name="entry">The <see cref="Entry"/> to create.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The <see cref="V3CreateResponse"/> for the created or already stored entry.</returns>
    /// <response code="201">Entry created successfully.</response>
    /// <response code="200">Entry replaced the stored one.</response>
    /// <response code="400">Invalid entry data.</response>
    /// <response code="500">Internal server error.</response>
    [HttpPost]
    [V3UploadDate]
    [Authorize]
    [RequireScope(Scope.GlucoseReadWrite)]
    [NightscoutEndpoint("/api/v3/entries")]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(typeof(V3CreateResponse), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    [BufferRequestBody]
    public async Task<ActionResult> CreateEntry(
        [FromBody] Entry entry,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("V3 entry creation requested");

        if (entry == null)
        {
            return CreateV3ErrorResponse(400, "Entry data is required");
        }

        if (UnstoredTypeRefusal(entry) is { } unstored)
            return unstored;

        var sent = await SentBodyAsync(cancellationToken);
        entry.Id = NightscoutJsonBody.IdentifierOf(sent) ?? entry.Id;
        await _entryService.SettleServedIdsAsync([entry], cancellationToken);

        // A create with isValid: false is not a duplicate of the entry its id names: it deletes
        // it, when the write names it (InvalidUploads in Services/V4).
        var existingEntry = string.IsNullOrEmpty(entry.Id) ? null : await _entryService.GetUploadedEntryAsync(entry.Id, cancellationToken);
        var named = existingEntry is not null;
        if (!named && await IsErasedAsync(V3Collection.Entries, entry.Id, cancellationToken))
            return V3Deduplicated(entry.Id, srvModified: null);

        if (entry.IsValid != false)
        {
            if (existingEntry is null && entry.Mills > 0)
            {
                existingEntry = await _entryService.CheckForDuplicateEntryAsync(
                    entry.Device, entry.Type, entry.Mills, cancellationToken);
            }

            if (existingEntry is { Id: { } existingId })
            {
                if (UnwrittenUpdateAnswer(
                        V3Collection.Entries, sent, ToV3Document(existingEntry.ToV3Response(), existingId), existingId,
                        replace: true, deduplication: true) is { } refused)
                    return refused;

                // As in a v1 upload, a reading stored without an id of an uploader is not an uploader's to change
                // (IEntryService.UpsertUploadAsync), unless the create names it. Nor is one of a device the create
                // does not name, which a create with no device is matched to.
                if (!named
                    && (existingId == existingEntry.RecordId?.ToString()
                        || (!string.IsNullOrEmpty(existingEntry.Device) && existingEntry.Device != ColumnText.DeviceOrApp(entry.Device))))
                    return V3Deduplicated(existingId, existingEntry.SrvModified);

                // The served id of a reading matched by its time may name another reading, its row id does not.
                var matched = named ? existingId : existingEntry.RecordId?.ToString() ?? existingId;
                if (await _entryService.ReplaceEntryAsync(matched, ProcessEntry(entry), cancellationToken) is not null)
                    return V3Deduplicated(existingId, srvModified: null);
            }
        }

        // Process the entry
        var processedEntry = WithIdentifier(ProcessEntry(entry));
        var createdEntries = await _entryService.CreateEntriesAsync(
            new[] { processedEntry },
            cancellationToken: cancellationToken
        );
        if (createdEntries.Rejected is [{ Reason: var reason }])
            return CreateV3ErrorResponse(400, reason);

        var createdEntry = createdEntries.FirstOrDefault()
            ?? throw new InvalidOperationException("The entry create stored no document.");

        if (existingEntry != null && createdEntries.Invalidated.Count > 0)
            return V3Deduplicated(existingEntry.Id, srvModified: null);

        _logger.LogDebug("Successfully created V3 entry {Id}", createdEntry.Id);

        return V3Created(nameof(GetEntry), createdEntry.Id);
    }

    /// <summary>
    /// Create multiple entries via V3 API (bulk operation)
    /// </summary>
    /// <param name="entries">Entries to create</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Created entries</returns>
    [HttpPost("bulk")]
    [Authorize]
    [RequireScope(Scope.GlucoseReadWrite)]
    [NightscoutEndpoint("/api/v3/entries/bulk")]
    [ProducesResponseType(typeof(Entry[]), 201)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult<Entry[]>> CreateEntries(
        [FromBody] Entry[] entries,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "V3 bulk entry creation requested for {Count} entries",
            entries?.Length ?? 0
        );

        if (entries == null || entries.Length == 0)
        {
            return CreateV3ErrorResponse(
                400,
                "Entries data is required",
                "Request body must contain at least one entry"
            );
        }

        // Validate bulk limit
        if (entries.Length > 1000)
        {
            return CreateV3ErrorResponse(
                400,
                "Too many entries",
                "Bulk operations are limited to 1000 entries per request"
            );
        }

        // Process all entries
        var processedEntries = entries
            .Select(entry => WithIdentifier(ProcessEntry(entry)))
            .ToList();

        await _entryService.SettleServedIdsAsync(processedEntries, cancellationToken);

        // Save to database
        var createdEntries = await _entryService.CreateEntriesAsync(
            processedEntries,
            cancellationToken: cancellationToken
        );

        _logger.LogDebug(
            "Successfully created {Count} V3 entries via bulk operation",
            createdEntries.Count()
        );

        return createdEntries.Rejected.Count == 0
            ? StatusCode(201, createdEntries.ToV3Responses())
            : StatusCode(201, UploadEcho.InSubmittedOrder(createdEntries, entry => entry.ToV3Response()));
    }

    /// <summary>
    /// Update an entry via V3 API
    /// </summary>
    /// <param name="id">Entry ID</param>
    /// <param name="entry">Updated entry data</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200, "lastModified": ...}</c> on success</returns>
    /// <response code="400">The body is invalid, or changes a field the client may not modify, such as <c>date</c> or <c>isValid</c>.</response>
    [HttpPut("{id}")]
    [V3UploadDate]
    [Authorize]
    [BufferRequestBody]
    [RequireScope(Scope.GlucoseReadWrite)]
    [NightscoutEndpoint("/api/v3/entries/:id")]
    [ProducesResponseType(200)]
    [ProducesResponseType(412)]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(410)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> UpdateEntry(
        string id,
        [FromBody] Entry entry,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("V3 entry update requested for {Id}", LogText.Sanitize(id));

        if (entry == null)
        {
            return CreateV3ErrorResponse(400, "Entry data is required");
        }

        if (UnstoredTypeRefusal(entry) is { } unstored)
            return unstored;

        var sent = await SentBodyAsync(cancellationToken);
        if (EmptyBodyRefusal(sent) is { } empty)
            return empty;

        var stored = await _entryService.GetEntryByIdAsync(id, cancellationToken);
        if (stored is null && entry.IsValid == false)
            return ImmutableFieldRefusal("isValid");

        if (stored is not null
            && (UnwrittenUpdateAnswer(
                    V3Collection.Entries, sent, ToV3Document(stored.ToV3Response(), stored.Id), id, replace: true)
                ?? UndatedReplaceRefusal(sent)) is { } refused)
            return refused;

        // Ensure the ID matches
        entry.Id = id;

        // Process the entry
        var processedEntry = ProcessEntry(entry);

        // Update in database
        var updatedEntry = await _entryService.UpdateEntryAsync(
            id,
            processedEntry,
            cancellationToken
        );

        if (updatedEntry == null)
            return await CreateMissingAsync(id, processedEntry, sent, cancellationToken);

        _logger.LogDebug("Successfully updated V3 entry {Id}", LogText.Sanitize(id));

        return V3Replaced();
    }

    /// <summary>
    /// Partially update an entry via V3 API (JSON merge-patch). Accepts <c>PATCH</c> as AAPS NSClientV3 sends it.
    /// </summary>
    /// <remarks>
    /// AAPS's NSClientV3 sends <c>PATCH</c> rather than <c>PUT</c> to update entries; without this
    /// endpoint every such update returns 405.
    /// </remarks>
    /// <param name="id">Entry ID to patch</param>
    /// <param name="patchData">JSON merge-patch data to apply to the existing entry</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200}</c> on success</returns>
    /// <response code="400">The patch changes a field the client may not modify, such as <c>date</c> or <c>device</c>.</response>
    [HttpPatch("{id}")]
    [Authorize]
    [RequireScope(Scope.GlucoseReadWrite)]
    [NightscoutEndpoint("/api/v3/entries/:id")]
    [ProducesResponseType(200)]
    [ProducesResponseType(412)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> PatchEntry(
        string id,
        [FromBody] JsonElement patchData,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("V3 entry PATCH requested for {Id}", LogText.Sanitize(id));

        if (EmptyBodyRefusal(patchData) is { } empty)
            return empty;

        if (await _entryService.GetEntryByIdAsync(id, cancellationToken) is not { } stored)
            return await EntryMissingAsync(id, cancellationToken);

        if (UnwrittenUpdateAnswer(
                V3Collection.Entries, patchData, ToV3Document(stored.ToV3Response(), stored.Id), id, replace: false) is { } refused)
            return refused;

        var patchedEntry = await _entryService.PatchEntryAsync(id, patchData, cancellationToken);

        if (patchedEntry == null)
            return await EntryMissingAsync(id, cancellationToken);

        _logger.LogDebug("Successfully patched V3 entry {Id}", LogText.Sanitize(id));

        return V3Patched();
    }

    /// <summary>
    /// Delete an entry via V3 API
    /// </summary>
    /// <param name="id">Entry ID</param>
    /// <param name="permanent"><c>true</c> to erase the entry rather than keep it as deleted.</param>
    /// <param name="tombstones">The tombstones of deleted documents.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200}</c> on success</returns>
    /// <response code="200">The entry was deleted, deleted again, or erased.</response>
    /// <response code="404">No entry was stored under the id, or it was erased.</response>
    [HttpDelete("{id}")]
    [Authorize]
    [RequireScope(Scope.GlucoseReadWrite)]
    [NightscoutEndpoint("/api/v3/entries/:id")]
    [ProducesResponseType(200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public Task<ActionResult> DeleteEntry(
        string id,
        [FromQuery] string? permanent,
        [FromServices] ITombstoneStore tombstones,
        CancellationToken cancellationToken = default
    ) =>
        V3DeleteAsync(
            tombstones,
            V3Collection.Entries,
            permanent,
            ct => _entryService.DeleteEntryAsync(id, ct),
            ct => _entryService.GetEntryTombstonesAsync(id, ct),
            "Entry not found",
            $"No entry found with ID: {id}",
            cancellationToken);

    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout stores an entry of any type. Nocturne has a table for each it knows, and a client
    /// that is told so stops sending the entry again.
    /// </remarks>
    private ActionResult? UnstoredTypeRefusal(Entry entry) =>
        LegacyEntryTypes.All.Contains(entry.Type, StringComparer.OrdinalIgnoreCase)
            ? null
            : CreateV3ErrorResponse(
                400, "Bad or missing type field", $"Entries are stored of the types {string.Join(", ", LegacyEntryTypes.All)}.");

    /// <summary>Stores a replace of a document that is not there under the id its path names, as Nightscout does.</summary>
    private async Task<ActionResult> CreateMissingAsync(string id, Entry entry, JsonElement sent, CancellationToken ct)
    {
        if (await IsErasedAsync(V3Collection.Entries, id, ct)
            || (await _entryService.GetEntryTombstonesAsync(id, ct)).Count > 0)
            return await EntryMissingAsync(id, ct);

        if (UndatedReplaceRefusal(sent) is { } undated)
            return undated;

        entry.Id = id;
        var created = await _entryService.CreateEntriesAsync([entry], cancellationToken: ct);
        if (created.Rejected is [{ Reason: var reason }])
            return CreateV3ErrorResponse(400, reason);

        return V3Created(nameof(GetEntry), id);
    }

    private Task<ActionResult> EntryMissingAsync(string id, CancellationToken ct) =>
        V3MissingAsync(_entryService.GetEntryTombstonesAsync(id, ct), "Entry not found", $"No entry found with ID: {id}");

    /// <summary>
    /// Get entries modified since a given timestamp (for AAPS incremental sync).
    /// </summary>
    /// <param name="lastModified">Unix timestamp in milliseconds. Only entries modified after this time are returned.</param>
    /// <param name="limit">Maximum number of entries to return (1-1000, default 1000).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>V3 collection of <see cref="Entry"/> objects modified since the given timestamp.</returns>
    /// <response code="200">Entries modified since the given timestamp.</response>
    /// <response code="500">Internal server error.</response>
    [HttpGet("history/{lastModified:long}")]
    [NightscoutEndpoint("/api/v3/entries/history/{lastModified}")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.GlucoseRead)]
    [ErrorEnvelope]
    public Task<ActionResult> GetEntryHistory(
        long lastModified,
        [FromQuery] int limit = MaxLimit,
        CancellationToken cancellationToken = default
    ) => HistoryAsync(lastModified, limit, cancellationToken);

    /// <summary>
    /// Get entries written or deleted at or after the time in the <c>Last-Modified</c> request header, cut to the
    /// whole second. The answer is that of the form with the time in the path.
    /// </summary>
    /// <param name="limit">Maximum number of entries to return (1-1000, default 1000).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">Changes at or after the given time.</response>
    /// <response code="400">The header is missing or holds no time.</response>
    [HttpGet("history")]
    [NightscoutEndpoint("/api/v3/entries/history")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.GlucoseRead)]
    [ErrorEnvelope]
    public Task<ActionResult> GetEntryHistorySinceHeader(
        [FromQuery] int limit = MaxLimit,
        CancellationToken cancellationToken = default
    ) => HistoryAsync(lastModified: null, limit, cancellationToken);

    private Task<ActionResult> HistoryAsync(long? lastModified, int limit, CancellationToken cancellationToken) =>
        CreateV3HistoryResponseAsync(
            "entry",
            lastModified,
            limit,
            (since, take) =>
                _entryService.GetEntriesModifiedSinceAsync(since, take, cancellationToken),
            records => records.ToV3Responses().ToList()
        );

    /// <summary>
    /// Normalises a v3 write and stores the <c>created_at</c> it stamps (see <see cref="Entry.CreatedAtIsStored"/>).
    /// </summary>
    private Entry ProcessEntry(Entry entry)
    {
        var processed = _documentProcessingService.ProcessEntry(entry);
        processed.CreatedAtIsStored = true;
        return processed;
    }

    /// <summary>
    /// Gives an entry uploaded without an identifier a fresh ObjectId, stored as its legacy id, so
    /// the create response, the socket event and later lookups all carry the same id.
    /// </summary>
    private static Entry WithIdentifier(Entry entry)
    {
        if (string.IsNullOrEmpty(entry.Id))
            entry.Id = MongoObjectId.NewObjectId();
        return entry;
    }
}
