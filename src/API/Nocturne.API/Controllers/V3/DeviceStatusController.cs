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
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Controllers.V3;

/// <summary>
/// Nightscout device status documents. A client can list, read, create, update and delete them, and read changes
/// since a given modified time.
/// </summary>
/// <remarks>
/// Provides full V3 API compatibility with Nightscout devicestatus endpoints.
/// </remarks>
/// <seealso cref="IDeviceStatusService"/>
/// <seealso cref="BaseV3Controller{T}"/>
[ApiController]
[Tags("V3")]
[Route("api/v3/[controller]")]
[Authorize(Policy = PolicyNames.HasPermissions)]
public class DeviceStatusController : BaseV3Controller<DeviceStatus>
{
    private readonly IDeviceStatusService _deviceStatuses;

    public DeviceStatusController(
        IDeviceStatusService deviceStatuses,
        IDocumentProcessingService documentProcessingService,
        ILogger<DeviceStatusController> logger
    )
        : base(documentProcessingService, logger)
    {
        _deviceStatuses = deviceStatuses;
    }

    /// <summary>
    /// Get device status records with V3 API features including pagination, field selection, and advanced filtering
    /// </summary>
    /// <returns>V3 device status collection response</returns>
    [HttpGet]
    [NightscoutEndpoint("/api/v3/devicestatus")]
    [ProducesResponseType(typeof(V3CollectionResponse<object>), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.DevicesRead)]
    [ErrorEnvelope]
    public async Task<IActionResult> GetDeviceStatus(CancellationToken cancellationToken = default)
    {
        var parameters = ParseV3QueryParameters();

        var find = FindQuery
            .ParseDeviceStatus(FindOf(parameters))
            .WithIdentifierAsId()
            .OnlyValid();

        var deviceStatusList = (
            await _deviceStatuses.GetDeviceStatusesAsync(
                find,
                parameters.Limit,
                parameters.Offset,
                cancellationToken,
                parameters.Sort.Descending,
                ReadSortFieldOf(parameters.Sort)
            )
        ).ToList();

        var mappedData = deviceStatusList.Select(ToDocument).ToList();

        // The documents are JSON nodes, which the timestamp reflection can't read.
        var response = CreateV3CollectionResponse(
            mappedData,
            parameters,
            GetLastModified(deviceStatusList)
        );

        _logger.LogDebug(
            "Successfully returned {Count} device status records with V3 format",
            deviceStatusList.Count
        );

        return response;
    }

    /// <summary>
    /// Get a specific device status record by ID with V3 format
    /// </summary>
    /// <param name="id">Device status ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Single device status record in V3 format</returns>
    [HttpGet("{id}")]
    [NightscoutEndpoint("/api/v3/devicestatus/{id}")]
    [ProducesResponseType(typeof(V3Envelope<object>), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.DevicesRead)]
    [ErrorEnvelope]
    public async Task<ActionResult> GetDeviceStatusById(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "V3 devicestatus by ID endpoint requested for ID {Id} from {RemoteIpAddress}",
            id,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        var result = await _deviceStatuses.GetDeviceStatusByIdAsync(id, cancellationToken);

        if (result == null)
            return await DeviceStatusMissingAsync(id, cancellationToken);

        // No Last-Modified and no 304: see DocumentNotModified.
        return CreateV3SuccessResponse(ApplyFieldSelection([ToDocument(result)], RequestedFields()).First());
    }

    /// <summary>
    /// Create new device status records with V3 format and deduplication support
    /// </summary>
    /// <param name="deviceStatusData">Device status data to create (single object or array)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The <see cref="V3CreateResponse"/> for one document; the created records for an array.</returns>
    [HttpPost]
    [V3UploadDate]
    [Authorize]
    [RequireScope(Scope.DevicesReadWrite)]
    [NightscoutEndpoint("/api/v3/devicestatus")]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(typeof(V3CreateResponse), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> CreateDeviceStatus(
        [FromBody] JsonElement deviceStatusData,
        CancellationToken cancellationToken = default
    )
    {
        if (
            deviceStatusData.ValueKind == JsonValueKind.Object
            && !deviceStatusData.EnumerateObject().Any()
        )
        {
            return CreateV3ErrorResponse(400, "Bad or missing request body");
        }

        var deviceStatusRecords = ParseCreateRequestFromJsonElement(
            deviceStatusData,
            out var validationError
        );

        if (validationError != null)
        {
            return validationError;
        }

        if (!deviceStatusRecords.Any())
        {
            return CreateV3ErrorResponse(
                400,
                "Invalid request body",
                "Request body must contain valid device status data"
            );
        }

        // Process each device status record (date parsing, validation, etc.)
        foreach (var deviceStatus in deviceStatusRecords)
        {
            // The device check, the id and created_at fills and the dedup lookup read these before the
            // service purifies the record; a markup-only device is a missing one.
            _documentProcessingService.SanitizeNamed(deviceStatus, ["_id", "device", "created_at"]);
            // Nightscout V3 Strict Validation: device field is required
            if (string.IsNullOrWhiteSpace(deviceStatus.Device))
            {
                return CreateV3ErrorResponse(400, "Bad or missing app field"); // Exact Nightscout error message
            }
        }

        var recordsList = deviceStatusRecords.ToList();
        var single = recordsList is [var only] ? only : null;
        var existing = single is null ? null : await FindStoredAsync(single, cancellationToken);
        if (existing is null && await IsErasedAsync(V3Collection.DeviceStatus, single?.Id, cancellationToken))
            return V3Deduplicated(single!.Id, srvModified: null);

        var named = !string.IsNullOrEmpty(single?.Id);
        foreach (var deviceStatus in recordsList)
            ProcessDeviceStatusForCreation(deviceStatus);

        // A create with isValid: false is not a duplicate of the status its id names: it deletes it, when the
        // write names it (InvalidUploads in Services/V4).
        if (existing is { Id: { } existingId } && single!.IsValid != false)
        {
            var sent = deviceStatusData.ValueKind == JsonValueKind.Array
                ? deviceStatusData[0]
                : deviceStatusData;
            var refused = UnwrittenUpdateAnswer(
                V3Collection.DeviceStatus, sent, ToDocument(existing), existingId, replace: true, deduplication: true);
            // As for a treatment: one matched to a status that names no app is a status of its own.
            if (refused is not null && (named || AppOf(existing) == AppOf(single)))
                return refused;

            if (refused is null)
            {
                _documentProcessingService.PurifyDocument(single);
                if (await _deviceStatuses.ReplaceDeviceStatusAsync(existingId, single, cancellationToken) is { } replaced)
                    return V3Deduplicated(existingId, replaced.SrvModified);

                single.Id = existingId;
            }
        }

        var projectedResults = await _deviceStatuses.CreateDeviceStatusesAsync(
            recordsList, cancellationToken: cancellationToken);

        if (projectedResults.Rejected is [{ Reason: var reason }, ..] && (recordsList.Count == 1 || projectedResults.Count == 0))
            return CreateV3ErrorResponse(400, reason);

        if (existing != null && projectedResults.Invalidated.Count > 0)
            return V3Deduplicated(existing.Id, srvModified: null);

        if (deviceStatusData.ValueKind == JsonValueKind.Array)
        {
            return CreatedAtAction(
                nameof(GetDeviceStatusById),
                new { id = projectedResults.First().Id },
                new V3Envelope<object> { Result = UploadEcho.InSubmittedOrder(projectedResults, ToDocument) }
            );
        }

        var created = projectedResults.First();
        return V3Created(nameof(GetDeviceStatusById), created.Id);
    }

    /// <summary>
    /// Replace a device status record by ID with V3 format.
    /// </summary>
    /// <param name="id">Device status ID to update</param>
    /// <param name="request">Updated device status data</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200, "lastModified": ...}</c> on success</returns>
    /// <response code="400">The body is invalid, or changes a field the client may not modify, such as <c>date</c> or <c>isValid</c>.</response>
    [HttpPut("{id}")]
    [V3UploadDate]
    [Authorize]
    [RequireScope(Scope.DevicesReadWrite)]
    [NightscoutEndpoint("/api/v3/devicestatus/{id}")]
    [ProducesResponseType(200)]
    [ProducesResponseType(412)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(410)]
    [ErrorEnvelope]
    public async Task<IActionResult> UpdateDeviceStatus(
        string id,
        [FromBody] JsonElement request,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogInformation("Updating device status {Id}", id);

        // Nightscout V3 Strict Validation: app field is required for PUT
        if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("app", out _))
        {
            return CreateV3ErrorResponse(400, "Bad or missing app field");
        }

        DeviceStatus? deviceStatus;
        try
        {
            deviceStatus = NightscoutJsonBody.ReadObject<DeviceStatus>(request);
        }
        catch (JsonException)
        {
            return CreateV3ErrorResponse(400, "Invalid JSON format");
        }

        if (deviceStatus == null)
        {
            return CreateV3ErrorResponse(
                400,
                "Bad or missing app field",
                "Request body must contain valid device status data"
            );
        }

        _documentProcessingService.PurifyDocument(deviceStatus);

        var stored = await _deviceStatuses.GetDeviceStatusByIdAsync(id, cancellationToken);
        if (stored is null && deviceStatus.IsValid == false)
            return ImmutableFieldRefusal("isValid");

        if (stored is not null
            && (UnwrittenUpdateAnswer(V3Collection.DeviceStatus, request, ToDocument(stored), id, replace: true)
                ?? UndatedReplaceRefusal(request)) is { } refused)
            return refused;

        if (deviceStatus.Id is { } sentId && !IsServedAs(sentId, id) && !IsServedAs(sentId, stored?.Id))
        {
            return CreateV3ErrorResponse(400, "ID mismatch");
        }

        if (await _deviceStatuses.ReplaceDeviceStatusAsync(id, deviceStatus, cancellationToken) is not null)
            return V3Replaced();

        if (await IsErasedAsync(V3Collection.DeviceStatus, id, cancellationToken)
            || (await _deviceStatuses.GetDeviceStatusTombstonesAsync(id, cancellationToken)).Count > 0)
            return await DeviceStatusMissingAsync(id, cancellationToken);

        // Stored under the id its path names, as Nightscout does.
        if (UndatedReplaceRefusal(request) is { } undated)
            return undated;

        deviceStatus.Id = id;
        var created = await _deviceStatuses.CreateDeviceStatusesAsync([deviceStatus], cancellationToken: cancellationToken);
        if (created.Rejected is [{ Reason: var reason }])
            return CreateV3ErrorResponse(400, reason);

        return V3Created(nameof(GetDeviceStatusById), created.Single().Id);
    }

    /// <summary>
    /// Delete a device status record by ID
    /// </summary>
    /// <param name="id">Device status ID to delete</param>
    /// <param name="permanent"><c>true</c> to erase the device status rather than keep it as deleted.</param>
    /// <param name="tombstones">The tombstones of deleted documents.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200}</c> on success</returns>
    /// <response code="200">The device status was deleted, deleted again, or erased.</response>
    /// <response code="404">No device status was stored under the id, or it was erased.</response>
    [HttpDelete("{id}")]
    [Authorize]
    [RequireScope(Scope.DevicesReadWrite)]
    [NightscoutEndpoint("/api/v3/devicestatus/{id}")]
    [ProducesResponseType(200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public Task<ActionResult> DeleteDeviceStatus(
        string id,
        [FromQuery] string? permanent,
        [FromServices] ITombstoneStore tombstones,
        CancellationToken cancellationToken = default
    ) =>
        V3DeleteAsync(
            tombstones,
            V3Collection.DeviceStatus,
            permanent,
            ct => _deviceStatuses.DeleteDeviceStatusAsync(id, ct),
            ct => IsPermanent(permanent)
                ? _deviceStatuses.GetErasableRowsAsync(id, ct)
                : _deviceStatuses.GetDeviceStatusTombstonesAsync(id, ct),
            "Device status not found",
            $"Device status with ID '{id}' was not found",
            cancellationToken);

    /// <summary>
    /// Change the fields of a device status that the body names, and leave the rest as they are.
    /// </summary>
    /// <param name="id">Device status ID</param>
    /// <param name="patchData">The fields to set. An object or an array replaces the stored one whole.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200}</c> on success</returns>
    /// <response code="400">The body names no field, changes one the client may not modify, such as <c>date</c>, or cannot be read.</response>
    /// <response code="404">No device status is stored under the ID.</response>
    /// <response code="410">The device status was deleted.</response>
    [HttpPatch("{id}")]
    [Authorize]
    [RequireScope(Scope.DevicesReadWrite)]
    [NightscoutEndpoint("/api/v3/devicestatus/{id}")]
    [ProducesResponseType(200)]
    [ProducesResponseType(412)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(typeof(V3ErrorResponse), 422)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> PatchDeviceStatus(
        string id,
        [FromBody] JsonElement patchData,
        CancellationToken cancellationToken = default
    )
    {
        if (EmptyBodyRefusal(patchData) is { } empty)
            return empty;

        return await RowsAsRead.WritingOverAsync<ActionResult>(async () =>
        {
            if (await _deviceStatuses.GetDeviceStatusByIdAsync(id, cancellationToken) is not { } stored)
                return await DeviceStatusMissingAsync(id, cancellationToken);

            if (UnwrittenUpdateAnswer(V3Collection.DeviceStatus, patchData, ToDocument(stored), id, replace: false) is { } refused)
                return refused;

            JsonMergePatch.ApplyClientPatch(stored, patchData);
            _documentProcessingService.SanitizeNamed(stored, JsonMergePatch.NamesOf(patchData));

            return await _deviceStatuses.ReplaceDeviceStatusAsync(id, stored, cancellationToken) is null
                ? await DeviceStatusMissingAsync(id, cancellationToken)
                : V3Patched();
        });
    }

    /// <summary>
    /// The stored status a create is of: the one its id names, else, as in Nightscout, the one of the same device and
    /// time. Two apps that name one device each keep theirs, where Nightscout refuses the second.
    /// </summary>
    private async Task<DeviceStatus?> FindStoredAsync(DeviceStatus status, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(status.Id))
        {
            await _deviceStatuses.SettleServedIdsAsync([status], ct);
            return await _deviceStatuses.GetDeviceStatusByUploadedIdAsync(status.Id, ct);
        }

        var mills = status.Date is > 0 and var date ? date : ParseCreatedAtMills(status.CreatedAt);
        if (status.IsValid == false || mills is null)
            return null;

        var sameTime = FindQuery.ParseDeviceStatus(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["device"] = status.Device,
            ["date"] = mills,
        }));
        return (await _deviceStatuses.GetDeviceStatusesAsync(sameTime, count: 10, skip: 0, ct))
            .Where(stored => AppOf(stored) is not { } app || app == AppOf(status))
            .OrderByDescending(stored => AppOf(stored) == AppOf(status))
            .FirstOrDefault();
    }

    /// <summary>Whether two ids of a status are served as one identifier, as a uuid and its 24-hex prefix are.</summary>
    private static bool IsServedAs(string id, string? other) =>
        other is not null && MongoObjectId.Coerce(id) == MongoObjectId.Coerce(other);

    private static string? AppOf(DeviceStatus status) =>
        status.ExtensionData?.GetValueOrDefault("app") is { ValueKind: JsonValueKind.String } app ? app.GetString() : null;

    private Task<ActionResult> DeviceStatusMissingAsync(string id, CancellationToken ct) =>
        V3MissingAsync(_deviceStatuses.GetDeviceStatusTombstonesAsync(id, ct), "Device status not found");

    /// <summary>
    /// Get device status records modified since a given timestamp (for AAPS incremental sync).
    /// </summary>
    /// <param name="lastModified">Unix timestamp in milliseconds. Only records modified after this time are returned.</param>
    /// <param name="limit">Maximum number of records to return (1-1000, default 1000).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>V3 collection of <see cref="DeviceStatus"/> objects modified since the given timestamp.</returns>
    [HttpGet("history/{lastModified:long}")]
    [NightscoutEndpoint("/api/v3/devicestatus/history/{lastModified}")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.DevicesRead)]
    [ErrorEnvelope]
    public Task<ActionResult> GetDeviceStatusHistory(
        long lastModified,
        [FromQuery] int limit = MaxLimit,
        CancellationToken cancellationToken = default
    ) => HistoryAsync(lastModified, limit, cancellationToken);

    /// <summary>
    /// Get device status records written or deleted at or after the time in the <c>Last-Modified</c> request header, cut to the
    /// whole second. The answer is that of the form with the time in the path.
    /// </summary>
    /// <param name="limit">Maximum number of device status records to return (1-1000, default 1000).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">Changes at or after the given time.</response>
    /// <response code="400">The header is missing or holds no time.</response>
    [HttpGet("history")]
    [NightscoutEndpoint("/api/v3/devicestatus/history")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.DevicesRead)]
    [ErrorEnvelope]
    public Task<ActionResult> GetDeviceStatusHistorySinceHeader(
        [FromQuery] int limit = MaxLimit,
        CancellationToken cancellationToken = default
    ) => HistoryAsync(lastModified: null, limit, cancellationToken);

    private Task<ActionResult> HistoryAsync(long? lastModified, int limit, CancellationToken cancellationToken) =>
        CreateV3ClockHistoryResponseAsync(
            "devicestatus",
            lastModified,
            limit,
            (since, take) =>
                _deviceStatuses.GetDeviceStatusesModifiedSinceAsync(since, take, cancellationToken),
            d => d.SrvModified ?? d.Mills,
            records => records.Select(ToDocument)
        );

    /// <summary>
    /// Process device status for creation/update (date parsing, validation, etc.)
    /// Follows the legacy API v3 behavior exactly
    /// </summary>
    /// <param name="deviceStatus">Device status to process</param>
    private void ProcessDeviceStatusForCreation(DeviceStatus deviceStatus)
    {
        if (string.IsNullOrEmpty(deviceStatus.Id))
        {
            deviceStatus.Id = MongoObjectId.NewObjectId();
        }

        // Ensure DeviceStatus has required properties for V3 compatibility
        if (string.IsNullOrEmpty(deviceStatus.CreatedAt))
        {
            deviceStatus.CreatedAt = IsoTimestamp.Format(DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Parse create request from JsonElement for DeviceStatus objects
    /// </summary>
    /// <param name="jsonElement">JsonElement containing device status data (single object or array)</param>
    /// <param name="validationError">When validation fails, contains the error result to return</param>
    /// <returns>Collection of DeviceStatus objects</returns>
    private IEnumerable<DeviceStatus> ParseCreateRequestFromJsonElement(
        JsonElement jsonElement,
        out ActionResult? validationError
    )
    {
        validationError = null;

        var elements = jsonElement.ValueKind switch
        {
            JsonValueKind.Array => jsonElement.EnumerateArray().ToList(),
            JsonValueKind.Object => [jsonElement],
            _ => [],
        };

        // Nightscout V3 Strict Validation: the 'app' field is required in the JSON payload
        if (elements.Any(element => element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("app", out _)))
        {
            validationError = CreateV3ErrorResponse(400, "Bad or missing app field");
            return Enumerable.Empty<DeviceStatus>();
        }

        try
        {
            return NightscoutJsonBody.ReadObjects(
                jsonElement,
                element => NightscoutJsonBody.ReadObject<DeviceStatus>(element, (status, identifier) => status.Id = identifier)) ?? [];
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse device status data from JsonElement");
            throw new V3InvalidRequestException("Invalid request data");
        }
    }

    internal static JsonObject ToDocument(DeviceStatus status) => ToV3Document(status, status.Id);
}
