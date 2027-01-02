using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Filters;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Uploads;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Controllers.V3;

/// <summary>
/// Nightscout settings, with paging, field selection, sorting and filtering. A client can list,
/// read, create, update, patch and delete settings, and read their history. Listing and the history
/// need <see cref="Scope.SettingsAdmin"/>, reading one document by its identifier needs
/// <see cref="Scope.TherapyRead"/>, and writes need <see cref="Scope.TherapyReadWrite"/>. A deleted
/// document is kept, and answers 410, until it is deleted with <c>permanent=true</c>.
/// </summary>
/// <remarks>
/// Provides full V3 API compatibility with Nightscout settings endpoints, at /api/v3/settings.
/// </remarks>
/// <seealso cref="ISettingsRepository"/>
/// <seealso cref="Settings"/>
/// <seealso cref="BaseV3Controller{T}"/>
[ApiController]
[Tags("V3")]
[Route("api/v3/[controller]")]
[Authorize(Policy = PolicyNames.HasPermissions)]
public class SettingsController : BaseV3Controller<Settings>
{
    private readonly ISettingsRepository _settings;

    public SettingsController(
        ISettingsRepository settings,
        IDocumentProcessingService documentProcessingService,
        ILogger<SettingsController> logger
    )
        : base(documentProcessingService, logger)
    {
        _settings = settings;
    }

    /// <summary>
    /// Get settings with V3 API features including pagination, field selection, and advanced filtering.
    /// </summary>
    /// <remarks>
    /// Upstream's v3 SEARCH of settings needs <c>api:settings:admin</c>, not the collection's read
    /// permission, because AAPS keeps client-control pairing secrets there under identifiers a
    /// reader would otherwise learn by listing them.
    /// </remarks>
    /// <returns>V3 settings collection response</returns>
    [HttpGet]
    [NightscoutEndpoint("/api/v3/settings")]
    [ProducesResponseType(typeof(V3CollectionResponse<object>), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(typeof(V3ErrorResponse), 403)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.SettingsAdmin)]
    [ErrorEnvelope]
    public async Task<ActionResult> GetSettings(CancellationToken cancellationToken = default)
    {
        var parameters = ParseV3QueryParameters();

        var find = FindQuery.Parse(FindOf(parameters));
        var matching = (await _settings.GetSettingsAsync(cancellationToken))
            .Where(document => find.Matches(JsonSerializer.SerializeToElement(ToServedDocument(document))));
        var settingsList = (parameters.Sort.Descending ? matching.Reverse() : matching)
            .Skip(parameters.Offset)
            .Take(parameters.Limit)
            .ToList();

        _logger.LogDebug(
            "Successfully returned {Count} settings with V3 format",
            settingsList.Count
        );

        // CreateV3CollectionResponse returns the {status, result} envelope IActionResult;
        // wrapping it in Ok(...) again would serialize the ActionResult object itself.
        return (ActionResult)CreateV3CollectionResponse(settingsList, parameters);
    }

    /// <summary>
    /// Settings written or deleted after a given time, oldest first, a deleted one whole with
    /// <c>isValid: false</c>: AAPS's settings sync. When nothing newer is stored, the response still
    /// carries the requested time as its cursor <c>ETag</c>.
    /// </summary>
    /// <remarks>
    /// Upstream's v3 HISTORY of settings needs <c>api:settings:admin</c>, as its search does
    /// (<see cref="GetSettings"/>).
    /// </remarks>
    /// <param name="lastModified">Unix milliseconds; only settings modified after it are returned.</param>
    /// <param name="limit">Maximum number of settings to return (1-1000, default 1000).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">Settings modified after the given time.</response>
    /// <response code="403">The caller lacks settings admin.</response>
    [HttpGet("history/{lastModified:long}")]
    [NightscoutEndpoint("/api/v3/settings/history/{lastModified}")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 403)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.SettingsAdmin)]
    [ErrorEnvelope]
    public Task<ActionResult> GetSettingsHistory(
        long lastModified,
        [FromQuery] int limit = MaxLimit,
        CancellationToken cancellationToken = default
    ) => HistoryAsync(lastModified, limit, cancellationToken);

    /// <summary>
    /// Get settings written or deleted at or after the time in the <c>Last-Modified</c> request header, cut to the
    /// whole second. The answer is that of the form with the time in the path.
    /// </summary>
    /// <param name="limit">Maximum number of settings to return (1-1000, default 1000).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">Changes at or after the given time.</response>
    /// <response code="400">The header is missing or holds no time.</response>
    /// <response code="403">The caller lacks settings admin.</response>
    [HttpGet("history")]
    [NightscoutEndpoint("/api/v3/settings/history")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(typeof(V3ErrorResponse), 403)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.SettingsAdmin)]
    [ErrorEnvelope]
    public Task<ActionResult> GetSettingsHistorySinceHeader(
        [FromQuery] int limit = MaxLimit,
        CancellationToken cancellationToken = default
    ) => HistoryAsync(lastModified: null, limit, cancellationToken);

    private Task<ActionResult> HistoryAsync(long? lastModified, int limit, CancellationToken cancellationToken) =>
        CreateV3HistoryResponseAsync(
            "settings",
            lastModified,
            limit,
            (since, take) => _settings.GetSettingsModifiedSinceAsync(since, take, cancellationToken),
            records => records,
            echoRequestCursorWhenEmpty: true
        );

    /// <summary>
    /// Get a specific settings record by ID with V3 format. Upstream's v3 READ needs only
    /// <c>api:settings:read</c>.
    /// </summary>
    /// <param name="id">Settings ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Single settings record in V3 format</returns>
    [HttpGet("{id}")]
    [NightscoutEndpoint("/api/v3/settings/{id}")]
    [ProducesResponseType(typeof(V3Envelope<Settings>), 200)]
    [ProducesResponseType(304)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(typeof(V3ErrorResponse), 403)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.TherapyRead)]
    [ErrorEnvelope]
    public async Task<ActionResult> GetSettingsById(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "V3 settings by ID endpoint requested for ID {Id} from {RemoteIpAddress}",
            id,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        var settings = await _settings.GetSettingsByIdAsync(id, cancellationToken);

        if (settings == null)
        {
            return await SettingsMissingAsync(id, cancellationToken);
        }

        if (DocumentNotModified(settings.SrvModified) is { } notModified)
            return notModified;

        var parameters = ParseV3QueryParameters(isSearch: false); // Apply field selection if specified
        var result = ApplyFieldSelection(new[] { settings }, parameters.Fields).First();

        _logger.LogDebug("Successfully returned settings with ID {Id}", id);

        // Upstream's v3 READ answers {status, result}; AAPS reads the document from result.
        return CreateV3SuccessResponse(result);
    }

    /// <summary>
    /// Create a settings document via V3 API, or replace the one stored under its identifier. Upstream's v3 CREATE
    /// needs only <c>api:settings:create</c>.
    /// </summary>
    /// <param name="settingsData">The settings document, or an array of them</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The <see cref="V3CreateResponse"/> of one document, or the stored documents of an array</returns>
    /// <response code="201">Document created, or the documents of an array stored.</response>
    /// <response code="200">Document replaced the one stored under its identifier.</response>
    [HttpPost]
    [V3UploadDate]
    [Authorize]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v3/settings")]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(typeof(V3CreateResponse), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(typeof(V3ErrorResponse), 403)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> CreateSettings(
        [FromBody] JsonElement settingsData,
        CancellationToken cancellationToken = default
    )
    {
        if (settingsData.ValueKind == JsonValueKind.Object)
            return await CreateDocumentAsync(settingsData, cancellationToken);

        var settingsRecords = ParseCreateRequestFromJsonElement(settingsData);

        if (!settingsRecords.Any())
        {
            return CreateV3ErrorResponse(
                400,
                "Invalid request body",
                "Request body must contain valid settings data"
            );
        }

        // Process each settings record (validation, etc.)
        foreach (var settings in settingsRecords)
        {
            if (settings.IsValid == false)
            {
                return ImmutableFieldRefusal("isValid");
            }

            if (ProcessSettingsForCreation(settings) is { } refused)
            {
                return refused;
            }
        }

        // Create settings records with deduplication support
        var createdRecords = await _settings.CreateSettingsAsync(
            settingsRecords,
            cancellationToken
        );

        _logger.LogDebug(
            "Successfully created {Count} settings records",
            createdRecords.Count()
        );

        return StatusCode(201, createdRecords.ToArray());
    }

    /// <summary>
    /// The create of one document, as Nightscout 15.0.9 makes it: under its <c>identifier</c>, and in place of the
    /// document stored there, live or deleted. A document sent with a string <c>key</c> alone is named by that.
    /// </summary>
    private async Task<ActionResult> CreateDocumentAsync(JsonElement document, CancellationToken cancellationToken)
    {
        if (!document.EnumerateObject().Any())
            return CreateV3ErrorResponse(400, "Bad or missing request body");

        if (ValidateV3CommonFields(document) is { } invalid)
            return invalid;

        if (TextOf(document, "app") is null)
            return CreateV3ErrorResponse(400, "Bad or missing app field");

        var identifier = (TextOf(document, "identifier") ?? TextOf(document, "key"))?.Trim()
            ?? MongoObjectId.Derive($"v3/settings\0{TextOf(document, "device")}\0{document.GetProperty("date").GetInt64()}");

        Settings settings;
        try
        {
            settings = NightscoutJsonBody.ReadObject<Settings>(WithoutServerFields(document))!;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Invalid JSON in V3 settings create request");
            return CreateV3ErrorResponse(400, "Invalid request data");
        }

        if (settings.IsValid == false)
            return ImmutableFieldRefusal("isValid");

        var stored = await _settings.GetSettingsByIdAsync(identifier, cancellationToken);
        if (stored is not null
            && UnwrittenUpdateAnswer(
                V3Collection.Settings, document, ToServedDocument(stored), identifier, replace: true, deduplication: true) is { } refused)
            return refused;

        var replaces = stored is not null
            || (await _settings.GetSettingsTombstonesAsync(identifier, cancellationToken)).Count > 0;
        settings.Key = stored?.Key ?? identifier;
        if (UnstorableRefusal(settings) is { } unstorable)
            return unstorable;

        settings.SrvCreated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        settings.CreatedAt = CreatedAtOf(document);
        var written = (await _settings.CreateSettingsAsync([settings], cancellationToken)).Single();

        return replaces
            ? V3DeduplicatedAs(written.Key, written.SrvModified)
            : V3Inserted(nameof(GetSettingsById), written.Key);
    }

    /// <summary>The <c>created_at</c> Nightscout gives a v3 upload: its <c>date</c> as text, or null when no text can hold it.</summary>
    private static string? CreatedAtOf(JsonElement document) =>
        document.GetProperty("date").GetInt64() is var mills && RepresentableInstant.Holds(mills)
            ? IsoTimestamp.FromUnixMilliseconds(mills)
            : null;

    private static string? TextOf(JsonElement document, string field) =>
        document.TryGetProperty(field, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    /// <summary>
    /// Replace the settings document with this identifier, or insert it when none is stored:
    /// upstream's v3 UPDATE, which AAPS uses to keep its <c>aaps</c> document and its
    /// client-control pairing offers.
    /// </summary>
    /// <param name="id">Identifier of the document, which is its key</param>
    /// <param name="settingsData">The whole document</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>201 with the identifier on insert, 200 on replace, 410 when the document is deleted</returns>
    /// <response code="400">The body is invalid, or changes a field the client may not modify, such as <c>date</c> or <c>isValid</c>.</response>
    [HttpPut("{id}")]
    [V3UploadDate]
    [Authorize]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v3/settings/{id}")]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(200)]
    [ProducesResponseType(412)]
    [ProducesResponseType(410)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(typeof(V3ErrorResponse), 403)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> UpdateSettings(
        string id,
        [FromBody] JsonElement settingsData,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "V3 settings update endpoint requested for ID {Id} from {RemoteIpAddress}",
            id,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        var validationError = ValidateV3CommonFields(settingsData);
        if (validationError != null)
        {
            return validationError;
        }

        Settings? settings;
        try
        {
            settings = NightscoutJsonBody.ReadObject<Settings>(WithoutServerFields(settingsData));
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Invalid JSON in V3 settings update request for ID {Id}", id);
            return CreateV3ErrorResponse(400, "Invalid request data");
        }

        if (settings == null)
        {
            return CreateV3ErrorResponse(
                400,
                "Invalid request body",
                "Request body must contain valid settings data"
            );
        }

        var stored = await _settings.GetSettingsByIdAsync(id, cancellationToken);
        if (stored is null && settings.IsValid == false)
        {
            return ImmutableFieldRefusal("isValid");
        }

        if (stored is not null
            && UnwrittenUpdateAnswer(V3Collection.Settings, settingsData, ToServedDocument(stored), id, replace: true) is { } refused)
        {
            return refused;
        }

        settings.Key = id;
        if (UnstorableRefusal(settings) is { } unstorable)
            return unstorable;

        settings.SrvModified = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        settings.CreatedAt = CreatedAtOf(settingsData);
        var outcome = await _settings.PutSettingsAsync(id, settings, cancellationToken);
        _logger.LogDebug("PUT of settings with ID {Id}: {Outcome}", id, outcome);

        return outcome switch
        {
            SettingsPutOutcome.Inserted => V3Inserted(nameof(GetSettingsById), id),
            SettingsPutOutcome.Replaced => V3Replaced(),
            _ => V3Gone(),
        };
    }

    /// <summary>
    /// Change some fields of the settings document with this identifier, as upstream's v3 PATCH sets
    /// them: each field the body names replaces the stored one whole, and the fields the server owns
    /// are kept. AAPS patches its client-control documents this way.
    /// </summary>
    /// <param name="id">Identifier of the document, which is its key</param>
    /// <param name="patchData">The fields to set</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200}</c> on success</returns>
    /// <response code="200">The document was patched.</response>
    /// <response code="400">The body is empty, or changes a field the client may not modify, such as <c>date</c> or <c>isValid</c>.</response>
    /// <response code="404">No document was stored under the identifier.</response>
    /// <response code="410">The document is deleted.</response>
    [HttpPatch("{id}")]
    [Authorize]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v3/settings/{id}")]
    [ProducesResponseType(200)]
    [ProducesResponseType(412)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(typeof(V3ErrorResponse), 403)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> PatchSettings(
        string id,
        [FromBody] JsonElement patchData,
        CancellationToken cancellationToken = default
    )
    {
        if (patchData.ValueKind != JsonValueKind.Object || !patchData.EnumerateObject().Any())
        {
            return CreateV3ErrorResponse(
                400,
                "Invalid request body",
                "Request body must contain the fields to patch"
            );
        }

        return await RowsAsRead.WritingOverAsync<ActionResult>(async () =>
        {
            var settings = await _settings.GetSettingsByIdAsync(id, cancellationToken);
            if (settings == null)
            {
                return await SettingsMissingAsync(id, cancellationToken);
            }

            if (UnwrittenUpdateAnswer(V3Collection.Settings, patchData, ToServedDocument(settings), id, replace: false) is { } refused)
            {
                return refused;
            }

            JsonMergePatch.ApplyClientPatch(settings, WithoutServerFields(patchData));

            if (UnstorableRefusal(settings) is { } unstorable)
                return unstorable;

            settings.SrvModified = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            settings.IsValid = null;

            if (await _settings.UpdateSettingsAsync(id, settings, cancellationToken) == null)
            {
                return await SettingsMissingAsync(id, cancellationToken);
            }

            _logger.LogDebug("Patched settings with ID {Id}", id);
            return V3Patched();
        });
    }

    /// <summary>
    /// The document without the fields the server owns. A writer echoes back what it last read,
    /// and upstream sets these itself on every write rather than taking them from the body.
    /// </summary>
    private static JsonElement WithoutServerFields(JsonElement document)
    {
        var fields = new JsonObject();
        foreach (var field in document.EnumerateObject())
        {
            // Case-insensitive, as the body binds: "_ID" would otherwise reach Settings.Id.
            // A "key" that is not a string is the document's own field, not the settings key.
            if (!ServerFields.Contains(field.Name, StringComparer.OrdinalIgnoreCase)
                || IsDocumentKey(field))
            {
                fields[field.Name] = JsonNode.Parse(field.Value.GetRawText());
            }
        }

        return JsonSerializer.SerializeToElement(fields);
    }

    private static readonly string[] ServerFields =
        ["_id", "identifier", "key", "srvCreated", "srvModified", "subject"];

    private static bool IsDocumentKey(JsonProperty field) =>
        string.Equals(field.Name, "key", StringComparison.OrdinalIgnoreCase)
        && field.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array;

    /// <summary>
    /// Delete a settings record by ID. Upstream's v3 DELETE needs only <c>api:settings:delete</c>,
    /// with <c>permanent=true</c> too.
    /// </summary>
    /// <remarks>
    /// An erased setting leaves no re-creation block (<see cref="Nocturne.Infrastructure.Data.V3CollectionTables"/>).
    /// </remarks>
    /// <param name="id">Settings ID to delete</param>
    /// <param name="permanent"><c>true</c> to erase the setting rather than keep it as deleted.</param>
    /// <param name="tombstones">The tombstones of deleted documents.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200}</c> on success</returns>
    /// <response code="200">The setting was deleted, deleted again, or erased.</response>
    /// <response code="404">No setting was stored under the id, or it was erased.</response>
    [HttpDelete("{id}")]
    [Authorize]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v3/settings/{id}")]
    [ProducesResponseType(200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(typeof(V3ErrorResponse), 403)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public Task<ActionResult> DeleteSettings(
        string id,
        [FromQuery] string? permanent,
        [FromServices] ITombstoneStore tombstones,
        CancellationToken cancellationToken = default
    ) =>
        V3DeleteAsync(
            tombstones,
            V3Collection.Settings,
            permanent,
            ct => _settings.DeleteSettingsAsync(id, ct),
            ct => _settings.GetSettingsTombstonesAsync(id, ct),
            "Settings not found",
            $"Settings with ID '{id}' was not found",
            cancellationToken);

    private Task<ActionResult> SettingsMissingAsync(string id, CancellationToken ct) =>
        V3MissingAsync(
            _settings.GetSettingsTombstonesAsync(id, ct),
            "Settings not found",
            $"Settings with ID '{id}' was not found");

    /// <summary>
    /// Parse create request from JsonElement for Settings objects
    /// </summary>
    /// <param name="jsonElement">JsonElement containing settings data (single object or array)</param>
    /// <returns>Collection of Settings objects</returns>
    private IEnumerable<Settings> ParseCreateRequestFromJsonElement(JsonElement jsonElement)
    {
        try
        {
            return NightscoutJsonBody.ReadObjects<Settings>(jsonElement) ?? [];
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse settings data from JsonElement");
            throw new V3InvalidRequestException("Invalid request data");
        }
    }

    /// <summary>
    /// Process settings record for creation/update (validation, etc.)
    /// Follows the legacy API v3 behavior exactly
    /// </summary>
    /// <param name="settings">Settings record to process</param>
    /// <returns>The 400 to answer when the record has no key; null otherwise</returns>
    private ActionResult? ProcessSettingsForCreation(Settings settings)
    {
        // Legacy API v3 behavior: Settings don't have date fallback fields
        // Unlike other collections, settings collection in legacy API doesn't use fallbackGetDate

        // The server's to set, as upstream's insert sets it; a replace keeps the stored one.
        settings.SrvCreated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Generate identifier if not present (legacy behavior)
        if (string.IsNullOrEmpty(settings.Id))
        {
            settings.Id = GenerateIdentifier(settings);
        }

        // Validate required fields
        if (string.IsNullOrEmpty(settings.Key))
        {
            return CreateV3ErrorResponse(400, "Invalid request data", "Settings key is required");
        }

        // Ensure key is unique-friendly (no spaces, special chars)
        settings.Key = settings.Key.Trim();
        return UnstorableRefusal(settings);
    }

    /// <summary>The refusal of a document that holds a text <see cref="UnstorableText"/> names, or null.</summary>
    private ActionResult? UnstorableRefusal(Settings settings)
    {
        settings.CreatedAt = RecordTime.FitUploaded(settings.CreatedAt, ColumnLengths.Settings.CreatedAt);
        return UnstorableText.ReasonFor(settings) is { } reason ? CreateV3ErrorResponse(400, reason) : null;
    }

    /// <summary>
    /// Generate identifier for settings record following legacy API v3 logic
    /// Uses key for settings identification
    /// </summary>
    /// <param name="settings">Settings record</param>
    /// <returns>Generated identifier</returns>
    private string GenerateIdentifier(Settings settings)
    {
        // Legacy API v3 would typically use the key as part of identifier
        // for settings since they're key-value pairs

        if (!string.IsNullOrEmpty(settings.Key))
        {
            // Use key as base for identifier, ensuring it's unique
            var cleanKey = settings.Key.Replace(" ", "-").ToLowerInvariant();
            return $"settings-{cleanKey}-{DateTimeOffset.UtcNow.Ticks:X}";
        }

        // Fallback to GUID for unique identification
        return Guid.CreateVersion7().ToString();
    }
}
