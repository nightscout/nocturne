using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Authorization;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Legacy;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Extensions;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Contracts.Entries;

namespace Nocturne.API.Controllers.V1;

/// <summary>
/// Nightscout entries: sensor glucose, meter glucose and calibration documents. A client can read the current
/// entry, query entries, and create, update and delete them.
/// </summary>
/// <remarks>
/// Implements the /api/v1/entries/* endpoints from the legacy JavaScript implementation.
/// </remarks>
/// <seealso cref="IEntryService"/>
/// <seealso cref="IDocumentProcessingService"/>
[ApiController]
[Tags("V1")]
[Route("api/v1/[controller]")]
[Authorize(Policy = PolicyNames.HasPermissions)]
public class EntriesController : ControllerBase
{
    private readonly IEntryService _entryService;
    private readonly IDocumentProcessingService _documentProcessingService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<EntriesController> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="EntriesController"/>.
    /// </summary>
    /// <param name="entryService">Service handling glucose entry operations.</param>
    /// <param name="documentProcessingService">Service for async document processing and ingestion.</param>
    /// <param name="timeProvider">Clock the default read window is measured from.</param>
    /// <param name="logger">Logger instance.</param>
    public EntriesController(
        IEntryService entryService,
        IDocumentProcessingService documentProcessingService,
        TimeProvider timeProvider,
        ILogger<EntriesController> logger
    )
    {
        _entryService = entryService;
        _documentProcessingService = documentProcessingService;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Get the most recent glucose entry
    /// This endpoint assumes SGV (sensor glucose value) type and returns the single most recent entry.
    /// The response is never cached; a conditional request with <c>If-Modified-Since</c> can return 304.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The most recent glucose entry, or empty array if no entries exist</returns>
    /// <remarks>
    /// Never cached, per <see cref="V4.Profiles.ProfileController.GetProfileSummary"/>: the current
    /// reading is the most staleness-sensitive value the API serves. The <c>Last-Modified</c> /
    /// <c>If-Modified-Since</c> handling below still answers a conditional poll with a 304, so
    /// revalidating callers pay no body.
    /// </remarks>
    [HttpGet("current")]
    [NightscoutEndpoint("/api/v1/entries/current")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(Entry[]), 200)]
    [ProducesResponseType(typeof(Entry[]), 304)] // Not Modified response
    [RequireScope(Scope.GlucoseRead)]
    [ErrorEnvelope]
    public async Task<ActionResult<Entry[]>> GetCurrentEntry(
        CancellationToken cancellationToken = default
    )
    {
        var currentEntry = await _entryService.GetCurrentEntryAsync(cancellationToken);

        Entry[] current = currentEntry is null ? [] : [currentEntry];
        if (NotModifiedSince(current) is { } notModified)
        {
            return notModified;
        }

        if (currentEntry is null)
        {
            _logger.LogDebug("No current entry found, returning empty array");
            return EntriesResult([]);
        }

        _logger.LogDebug(
            "Returning current entry with ID: {EntryId}, Mills: {Mills}, Glucose: {Glucose}",
            currentEntry.Id,
            currentEntry.Mills,
            currentEntry.GlucoseMgdl()
        );

        // Return as array to match legacy API format with V1 response structure
        return EntriesResult([currentEntry]);
    }

    /// <summary>
    /// Get a specific entry by ID or get entries by type.
    /// A type spec behaves like the entries list: it honors <c>count</c> and <c>find[...]</c>, and the path type overrides any <c>find[type]</c>.
    /// </summary>
    /// <param name="spec">Either an entry ID (24-character hex string) or entry type (e.g., "sgv", "mbg", "cal")</param>
    /// <param name="count">Maximum number of entries to return for a type spec (default 10, capped at <see cref="LegacyReadLimits.MaxCount"/>)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Entry or entries matching the specification</returns>
    /// <remarks>
    /// A type spec runs the same query as <see cref="GetEntries"/>, honouring <c>count</c> and
    /// <c>find[...]</c>, with the path type replacing any <c>find[type]</c> condition.
    /// </remarks>
    [HttpGet("{spec}")]
    [NightscoutEndpoint("/api/v1/entries/{spec}")]
    [ProducesResponseType(typeof(Entry[]), 200)]
    [ProducesResponseType(typeof(Entry[]), 304)] // Not Modified response
    [RequireScope(Scope.GlucoseRead)]
    [ErrorEnvelope]
    public async Task<ActionResult<Entry[]>> GetEntry(
        string spec,
        [FromQuery] int? count = null,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Entry spec endpoint requested with spec: {Spec} from {RemoteIpAddress}",
            spec,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        // Accept legacy MongoDB ObjectIds and system-assigned UUID v7 ids.
        bool isId = System.Text.RegularExpressions.Regex.IsMatch(
                spec,
                "^([a-f\\d]{24}|[a-f\\d]{32})$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase
            );

        if (isId)
        {
            var entry = await _entryService.GetEntryByIdAsync(spec, cancellationToken);
            Entry[] found = entry is null ? [] : [entry];
            if (NotModifiedSince(found) is { } idNotModified)
            {
                return idNotModified;
            }

            if (entry is null)
            {
                _logger.LogDebug("Entry with ID {Id} not found", spec);
                return EntriesResult([]);
            }

            _logger.LogDebug("Found entry with ID: {Id}", spec);
            return EntriesResult(found);
        }

        var entriesArray = await QueryEntriesAsync(
            type: spec,
            find: null,
            count: count,
            dateString: null,
            cancellationToken
        );

        // Nightscout's format_entries stamps no Last-Modified and never answers 304 on an empty result.
        if (entriesArray.Length == 0)
        {
            return EntriesResult([]);
        }

        if (NotModifiedSince(entriesArray) is { } notModified)
        {
            return notModified;
        }

        _logger.LogDebug(
            "Found {Count} entries of type: {Type}",
            entriesArray.Length,
            spec
        );
        return EntriesResult(entriesArray);
    }

    /// <summary>
    /// Get entries with optional query parameters
    /// Supports advanced query features including find filters, date ranges, and pagination.
    /// The response is never cached; a conditional request with <c>If-Modified-Since</c> can return 304.
    /// </summary>
    /// <param name="count">Maximum number of entries to return (default 10, capped at <see cref="LegacyReadLimits.MaxCount"/>)</param>
    /// <param name="type">Entry type filter (default: "sgv")</param>
    /// <param name="find">MongoDB-style find query filters (JSON format) - for unit tests</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <param name="dateString">ISO date string for date filtering</param>
    /// <param name="format">Output format (json, csv, tsv, txt)</param>
    /// <returns>Array of entries matching the criteria</returns>
    /// <remarks>
    /// Never cached, per <see cref="V4.Profiles.ProfileController.GetProfileSummary"/>: a reading or
    /// correction that has just landed must not be missing from the next poll. The
    /// <c>Last-Modified</c> / <c>If-Modified-Since</c> handling below still answers a conditional
    /// poll with a 304, so revalidating callers pay no body.
    /// </remarks>
    [HttpGet]
    [NightscoutEndpoint("/api/v1/entries")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(Entry[]), 200)]
    [ProducesResponseType(typeof(Entry[]), 304)] // Not Modified response
    [RequireScope(Scope.GlucoseRead)]
    [ErrorEnvelope]
    public async Task<ActionResult> GetEntries(
        [FromQuery] string? find = null,
        [FromQuery] int? count = null,
        [FromQuery] string? dateString = null,
        [FromQuery] string? type = null,
        [FromQuery] string? format = null,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogInformation(
            "Entries endpoint requested with count: {Count}, type: {Type}, dateString: {DateString}, format: {Format} from {RemoteIpAddress}",
            count,
            type,
            dateString,
            format,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        // Nightscout v1 does not filter by ?type=; a type filter arrives as find[type].
        var entriesArray = await QueryEntriesAsync(
            type: null,
            find: find,
            count: count,
            dateString: dateString,
            cancellationToken
        );

        if (NotModifiedSince(entriesArray) is { } notModified)
        {
            return notModified;
        }

        _logger.LogDebug("Found {Count} entries", entriesArray.Length);

        return EntriesResult(entriesArray, format);
    }

    private ActionResult EntriesResult(Entry[] entries, string? format = null) =>
        this.EntriesText(entries, format) ?? Ok(entries.ToV1Responses());

    /// <summary>
    /// The v1 entries query shared by <see cref="GetEntries"/> and <see cref="GetEntry"/>.
    /// <paramref name="find"/> is used only when the request's query string carries no <c>find[...]</c>.
    /// </summary>
    private async Task<Entry[]> QueryEntriesAsync(
        string? type,
        string? find,
        int? count,
        string? dateString,
        CancellationToken cancellationToken
    )
    {
        // The raw query string keeps every find[...] parameter, which model binding would collapse.
        var queryString = (HttpContext?.Request?.QueryString.ToString() ?? string.Empty).TrimStart('?');
        if (type is not null)
        {
            queryString = WithoutFindType(queryString);
        }

        var findQuery =
            queryString.Contains("find[") || queryString.Contains("find%5B") ? queryString
            : string.IsNullOrEmpty(find) ? null
            : find;

        if (string.IsNullOrEmpty(dateString))
        {
            findQuery = LegacyFindDateWindow.Apply(
                findQuery, _timeProvider.GetUtcNow(), "date", windowUnfiltered: true);
        }

        // ReverseResults stays false (newest-first): legacy Nightscout ignores the cache-busting
        // "rr" query parameter, so a nonzero "rr" value must never flip the sort order.
        var entries = await _entryService.QueryEntriesAsync(
            new EntryQuery
            {
                Type = type,
                Count = LegacyReadLimits.ClampCount(count ?? 10),
                Find = findQuery,
                DateString = dateString,
            },
            cancellationToken
        );
        return entries.ToArray();
    }

    /// <summary>
    /// Drops every <c>find[type]...</c> parameter: Nightscout's <c>prepReqModel</c> replaces
    /// <c>find.type</c> wholesale with the path model, operators included.
    /// </summary>
    private static string WithoutFindType(string queryString) =>
        string.Join(
            '&',
            queryString
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(pair =>
                    !Uri.UnescapeDataString(pair.Split('=', 2)[0])
                        .StartsWith("find[type]", StringComparison.Ordinal)
                )
        );

    /// <summary>
    /// Stamps <c>Last-Modified</c> from the newest entry and answers a satisfied
    /// <c>If-Modified-Since</c> with a 304. An empty result is never a 304, as in Nightscout's
    /// <c>format_entries</c>.
    /// </summary>
    /// <returns>The 304 result, or <see langword="null"/> when the body should be sent.</returns>
    private ActionResult? NotModifiedSince(Entry[] entries)
    {
        var lastModified =
            entries.Length > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(entries[0].Mills)
                : DateTimeOffset.UtcNow;
        Response.Headers["Last-Modified"] = lastModified.ToString("R", CultureInfo.InvariantCulture);

        if (
            entries.Length > 0
            && Request.Headers.IfModifiedSince.Count > 0
            && DateTimeOffset.TryParse(Request.Headers.IfModifiedSince.First(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var ifModifiedSince)
            && lastModified <= ifModifiedSince
        )
        {
            _logger.LogDebug(
                "Entries not modified since {IfModifiedSince}, returning 304",
                ifModifiedSince
            );
            return StatusCode(
                304,
                new
                {
                    status = 304,
                    message = "Not modified",
                    type = "internal",
                }
            );
        }

        return null;
    }

    /// <summary>
    /// Create new entries
    /// Accepts both single entries and arrays of entries
    /// </summary>
    /// <param name="entryData">Entry data to create (can be single entry or array)</param>
    /// <param name="cancellationToken">Cancellation token for async operations</param>
    /// <returns>Created entries with assigned IDs</returns>
    [HttpPost]
    [Authorize]
    [RequireScope(Scope.GlucoseReadWrite)]
    [NightscoutEndpoint("/api/v1/entries")]
    [ProducesResponseType(typeof(Entry[]), 200)]
    [ProducesResponseType(typeof(object), 400)]
    [ProducesResponseType(typeof(object), 500)]
    [ErrorEnvelope]
    public async Task<ActionResult<Entry[]>> CreateEntries(
        [FromBody] object entryData,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            if (!TryParseEntries(entryData, out var entriesToCreate))
            {
                return BadRequest(
                    new
                    {
                        status = 400,
                        message = "Invalid entry data format",
                        type = "client",
                    }
                );
            }

            // Fill in derived fields for every submitted entry, not just the ones that will be
            // written: a refused entry is still echoed, and the echo has to be a well-formed v1
            // object. Doing this before the refusal check cannot change which entries are refused
            // — NormalizeEntry only defaults an empty type to "sgv", which HasMeaningfulData
            // treats the same as empty, only fills dateString when mills > 0, which already
            // made the entry meaningful, and sets utcOffset, which HasMeaningfulData does not read.
            foreach (var entry in entriesToCreate)
            {
                NormalizeEntry(entry);
            }

            // Entries carrying no usable data are refused rather than written, but a refused entry
            // still occupies its position in the response: v1 uploaders require one response object
            // per submitted entry and treat a shorter array as a failed upload, which wedges the
            // client on that batch forever (see IEntryService.UpsertUploadAsync).
            var acceptedIndices = new List<int>(entriesToCreate.Count);
            for (var i = 0; i < entriesToCreate.Count; i++)
            {
                if (HasMeaningfulData(entriesToCreate[i]))
                {
                    acceptedIndices.Add(i);
                }
            }

            LogRefusedEntries(entriesToCreate.Count, entriesToCreate.Count - acceptedIndices.Count);

            if (acceptedIndices.Count == 0)
            {
                return Ok(entriesToCreate.ToArray().ToV1Responses());
            }

            var validEntries = acceptedIndices.ConvertAll(i => entriesToCreate[i]);

            // UpsertUploadAsync purifies what it stores; the timestamps are resolved here.
            foreach (var entry in validEntries)
            {
                _documentProcessingService.ProcessTimestamp(entry);
            }

            var upload = await _entryService.UpsertUploadAsync(
                validEntries,
                Request?.Headers.UserAgent.ToString(),
                cancellationToken
            );

            var echo = BuildSubmittedOrderEcho(entriesToCreate, acceptedIndices, upload.Response);

            return Ok(echo.ToV1Responses());
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Invalid JSON format in create entries request");
            return BadRequest(
                new
                {
                    status = 400,
                    message = "Invalid JSON format",
                    type = "client",
                    error = ex.Message,
                }
            );
        }
    }

    /// <summary>
    /// Rebuilds the response in submitted order: the processed entry for every entry that was
    /// accepted, and the submitted entry unchanged for every one that was refused. The result has
    /// exactly one element per submitted entry, which is the contract v1 uploaders depend on —
    /// see <see cref="IEntryService.UpsertUploadAsync"/>.
    /// </summary>
    private static Entry[] BuildSubmittedOrderEcho(
        List<Entry> submitted,
        List<int> acceptedIndices,
        IReadOnlyList<Entry> acceptedResponses
    )
    {
        if (acceptedResponses.Count != acceptedIndices.Count)
        {
            throw new InvalidOperationException(
                $"Echo has {acceptedResponses.Count} entries for {acceptedIndices.Count} accepted entries");
        }

        // Refused entries are already in place; accepted ones are replaced by what the upload
        // echoes for them.
        var echo = submitted.ToArray();
        for (var i = 0; i < acceptedIndices.Count; i++)
        {
            echo[acceptedIndices[i]] = acceptedResponses[i];
        }

        return echo;
    }

    /// <summary>
    /// Records one line when a batch carried entries with no usable data. A refusal is invisible in
    /// the response by design — the entry is echoed so the uploader's batch is not rejected — so
    /// this is the only signal that a client is sending readings we will never store.
    /// </summary>
    private void LogRefusedEntries(int submitted, int refused)
    {
        if (refused == 0)
            return;

        _logger.LogInformation(
            "Refused {Refused} of {Submitted} submitted entries carrying no glucose value, "
                + "timestamp or non-sgv type; they are echoed but not stored. Client {UserAgent}",
            refused,
            submitted,
            LogText.Sanitize(Request?.Headers.UserAgent.ToString())
        );
    }

    /// <summary>
    /// Parses the loosely-typed entries request body (JsonElement, a single Entry, an Entry[]/
    /// IEnumerable&lt;Entry&gt; from tests, or a raw object) into a list of entries. Returns false
    /// when the body is neither an object nor an array, or a raw object cannot be deserialized as
    /// entry JSON; a JsonElement that does not fit <see cref="Entry"/> throws <see cref="JsonException"/>,
    /// which the callers answer with 400.
    /// </summary>
    private static bool TryParseEntries(object entryData, out List<Entry> entries)
    {
        entries = new List<Entry>();

        if (entryData is JsonElement jsonElement)
        {
            if (NightscoutJsonBody.ReadObjects<Entry>(jsonElement) is not { } read)
                return false;

            entries.AddRange(read);
        }
        else if (entryData is Entry singleEntry)
        {
            entries.Add(singleEntry);
        }
        else if (entryData is Entry[] entryArray)
        {
            entries.AddRange(entryArray);
        }
        else if (entryData is IEnumerable<Entry> entryCollection)
        {
            entries.AddRange(entryCollection);
        }
        else
        {
            // Try to deserialize as JSON if it's a raw object
            try
            {
                var jsonString = JsonSerializer.Serialize(entryData);
                var element = JsonSerializer.Deserialize<JsonElement>(jsonString);
                if (NightscoutJsonBody.ReadObjects<Entry>(element) is not { } read)
                    return false;

                entries.AddRange(read);
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when an entry carries meaningful glucose data, a usable timestamp, or a non-sgv type.
    /// </summary>
    private static bool HasMeaningfulData(Entry entry)
    {
        // Meaningful glucose values
        if (entry.Sgv.HasValue && entry.Sgv.Value > 0)
            return true;
        if (entry.Mgdl > 0)
            return true;

        // NIGHTSCOUT-COMPAT: Nightscout stores an entry whose only data is a time at or before the
        // epoch, or a dateString that does not parse, at the time of the upload. Mills reads the date
        // and the dateString too, and neither gives a reading's time.
        if (entry.Mills > 0)
            return true;

        // Non-sgv types with just a type specified (like calibrations)
        if (!string.IsNullOrEmpty(entry.Type) && entry.Type != "sgv")
            return true;

        return false;
    }

    /// <summary>
    /// Fills in derived entry fields before persistence: a generated id, a date string from mills,
    /// the utcOffset a dateString names, and a default "sgv" type. Mills itself is not derived here — <see cref="Entry.Mills"/> is the
    /// source of truth and already computes from the <c>date</c>/<c>dateString</c> fields as UTC, so
    /// the controller must not re-derive it (re-deriving it inconsistently was a latent bug).
    /// </summary>
    private static void NormalizeEntry(Entry entry)
    {
        if (string.IsNullOrEmpty(entry.Id))
        {
            entry.Id = MongoObjectId.NewObjectId();
        }

        // Materialize dateString from mills if the client didn't send one
        if (string.IsNullOrEmpty(entry.DateString) && entry.Mills > 0)
        {
            entry.DateString = IsoTimestamp.Format(DateTimeOffset.FromUnixTimeMilliseconds(entry.Mills));
        }

        // A dateString that names an offset sets utcOffset, as on Nightscout 15.0.9's v1 write; v3
        // and the socket keep the client's. NIGHTSCOUT-COMPAT: 15.0.9 overwrites utcOffset on every
        // v1 entry write, with the server's offset when the dateString names none or is absent. A
        // client's utcOffset is the uploader's own and the server's says nothing about the reading,
        // so a client utcOffset is kept in those cases.
        if (
            UploaderTimestamp.TryParse(entry.DateString, out var named, out var zone)
            && zone == TimestampZone.Offset
        )
        {
            entry.UtcOffset = (int)named.Offset.TotalMinutes;
        }

        // Default type to "sgv" if not specified
        if (string.IsNullOrEmpty(entry.Type))
        {
            entry.Type = "sgv";
        }
    }

    /// <summary>
    /// Update an existing entry by ID
    /// </summary>
    /// <param name="id">The entry ID to update</param>
    /// <param name="entryData">Updated entry data</param>
    /// <param name="cancellationToken">Cancellation token for async operations</param>
    /// <returns>Updated entry</returns>
    [HttpPut("{id}")]
    [Authorize]
    [RequireScope(Scope.GlucoseReadWrite)]
    [NightscoutEndpoint("/api/v1/entries/{id}")]
    [ProducesResponseType(typeof(Entry), 200)]
    [ProducesResponseType(typeof(object), 400)]
    [ProducesResponseType(typeof(object), 404)]
    [ProducesResponseType(typeof(object), 500)]
    [ErrorEnvelope]
    public async Task<ActionResult<Entry>> UpdateEntry(
        string id,
        [FromBody] Entry entryData,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Update entry endpoint requested for ID: {Id} from {RemoteIpAddress}",
            id,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        // A 32-hex id is a record uuid, or a legacy id an older POST /api/v1/entries assigned.
        if (
            string.IsNullOrEmpty(id)
            || !System.Text.RegularExpressions.Regex.IsMatch(
                id,
                "^([a-f\\d]{24}|[a-f\\d]{32})$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase
            )
        )
        {
            return BadRequest(
                new
                {
                    status = 400,
                    message = "Invalid entry ID format",
                    type = "client",
                }
            );
        }

        // Ensure the ID in the data matches the URL parameter
        entryData.Id = id;
        _documentProcessingService.PurifyDocument(entryData);

        var updatedEntry = await _entryService.UpdateEntryAsync(
            id,
            entryData,
            cancellationToken
        );

        if (updatedEntry == null)
        {
            _logger.LogDebug("Entry with ID {Id} not found for update", id);
            return NotFound(
                new
                {
                    status = 404,
                    message = "Entry not found",
                    type = "client",
                }
            );
        }

        _logger.LogDebug("Successfully updated entry with ID: {Id}", id);
        return Ok(updatedEntry.ToV1Response());
    }

    /// <summary>
    /// Delete an entry by ID, or the entries a type spec and <c>find[...]</c> select.
    /// A type spec deletes in bulk, needs full access (403 without it), and the path type overrides
    /// any <c>find[type]</c>.
    /// </summary>
    /// <param name="id">The entry ID to delete, an entry type, or <c>*</c> for every type</param>
    /// <param name="cancellationToken">Cancellation token for async operations</param>
    /// <returns>The <see cref="LegacyDeleteStatus"/> body</returns>
    /// <remarks>
    /// A type spec is the bulk delete with the path type replacing any <c>find[type]</c>.
    /// </remarks>
    [HttpDelete("{id}")]
    [Authorize]
    [RequireScope(Scope.GlucoseReadWrite)]
    [ScopeDecidedBy(typeof(LegacyDeleteStatus), nameof(LegacyDeleteStatus.AnyId))]
    [NightscoutEndpoint("/api/v1/entries/{id}")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(typeof(object), 400)]
    [ProducesResponseType(typeof(object), 403)]
    [ProducesResponseType(typeof(object), 500)]
    [ErrorEnvelope]
    public async Task<ActionResult> DeleteEntry(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Delete entry endpoint requested for ID: {Id} from {RemoteIpAddress}",
            id,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        if (id == LegacyDeleteStatus.AnyId || LegacyEntryTypes.All.Contains(id))
        {
            // NIGHTSCOUT-COMPAT: Nightscout lets the entries delete permission sweep by type. This
            // needs the bulk delete's full access.
            return HttpContext?.HasScope(Scope.FullAccess) == true
                ? await DeleteEntriesOfTypeAsync(id, cancellationToken)
                : Forbid();
        }

        // A 32-hex id is a record uuid, or a legacy id an older POST /api/v1/entries assigned.
        if (
            string.IsNullOrEmpty(id)
            || !System.Text.RegularExpressions.Regex.IsMatch(
                id,
                "^([a-f\\d]{24}|[a-f\\d]{32})$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase
            )
        )
        {
            return BadRequest(
                new
                {
                    status = 400,
                    message = "Invalid entry ID format",
                    type = "client",
                }
            );
        }

        var deleted = await _entryService.DeleteEntryAsync(id, cancellationToken);

        _logger.LogDebug("Deleted entry with ID {Id}: {Deleted}", id, deleted);
        return Ok(LegacyDeleteStatus.For(deleted ? 1 : 0));
    }

    /// <summary>
    /// Delete one entry by client ID or timestamp, or bulk delete with full access.
    /// </summary>
    /// <param name="find">MongoDB-style find query filters (JSON format)</param>
    /// <param name="cancellationToken">Cancellation token for async operations</param>
    /// <returns>The <see cref="LegacyDeleteStatus"/> body</returns>
    [HttpDelete]
    [Authorize]
    [RequireScope(Scope.GlucoseReadWrite)]
    [ScopeDecidedBy(typeof(FindQuery), nameof(FindQuery.EntryIdOrDate))]
    [ProducesResponseType(403)]
    [NightscoutEndpoint("/api/v1/entries")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(typeof(object), 400)]
    [ProducesResponseType(typeof(object), 500)]
    [ErrorEnvelope]
    public async Task<ActionResult> BulkDeleteEntries(
        [FromQuery] string? find = null,
        CancellationToken cancellationToken = default
    )
    {
        var findQuery = LegacyFindQueryString.Resolve(Request, find);
        if (!HttpContext.HasScope(Scope.FullAccess))
        {
            if (Request.Query.Count != 2 || Request.Query.Any(pair => pair.Value.Count != 1)
                || FindQuery.Parse(findQuery).EntryIdOrDate() is not { } match)
                return Forbid();

            var deleted = await _entryService.DeleteSingleEntryAsync(match.ClientId, match.Timestamp, cancellationToken);
            return deleted is { } count ? Ok(LegacyDeleteStatus.For(count)) : Forbid();
        }

        return await DeleteMatchingEntriesAsync(findQuery, findQuery, cancellationToken);
    }

    /// <summary>
    /// The bulk delete over the request's <c>find[...]</c> with <paramref name="type"/> as its
    /// <c>find[type]</c>, or with none for <see cref="LegacyDeleteStatus.AnyId"/>. The type does not
    /// count as a condition, so a type with no other find is refused like an empty bulk find.
    /// </summary>
    private async Task<ActionResult> DeleteEntriesOfTypeAsync(
        string type,
        CancellationToken cancellationToken
    )
    {
        var find = LegacyFindQueryString.Resolve(HttpContext?.Request, null);
        var withoutType = find is null ? null : WithoutFindType(find);
        var typedFind =
            type == LegacyDeleteStatus.AnyId ? withoutType : $"{withoutType}&find[type]={type}";

        // NIGHTSCOUT-COMPAT: Nightscout deletes every entry of the type when the find is empty.
        // The type does not count as a condition, so this refuses like an empty bulk find.
        return await DeleteMatchingEntriesAsync(withoutType, typedFind, cancellationToken);
    }

    /// <summary>
    /// Refuses with 400 unless <paramref name="conditionsFind"/> carries a condition, then deletes
    /// with <paramref name="deleteFind"/>.
    /// </summary>
    private async Task<ActionResult> DeleteMatchingEntriesAsync(
        string? conditionsFind,
        string? deleteFind,
        CancellationToken cancellationToken
    )
    {
        if (!LegacyFindQueryString.HasConditions(conditionsFind))
        {
            return BadRequest(
                new
                {
                    status = 400,
                    message = "Find query parameter is required for bulk delete",
                    type = "client",
                }
            );
        }

        var deletedCount = await _entryService.DeleteEntriesAsync(deleteFind, cancellationToken);

        _logger.LogDebug("Successfully deleted {Count} entries with query", deletedCount);
        return Ok(LegacyDeleteStatus.For(deletedCount));
    }
}
