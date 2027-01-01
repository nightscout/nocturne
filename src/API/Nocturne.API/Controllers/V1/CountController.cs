using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Queries;
using Nocturne.API.Extensions;
using Nocturne.API.Filters;
using Nocturne.API.Helpers;
using Nocturne.API.Authorization;
using Nocturne.Core.Contracts.DeviceStatuses;

namespace Nocturne.API.Controllers.V1;

/// <summary>
/// Nightscout count: returns how many documents in a collection match a query, such as entries or treatments.
/// </summary>
/// <remarks>
/// Implements the /api/v1/count/* endpoints from the legacy JavaScript implementation.
/// </remarks>
/// <seealso cref="IEntryService"/>
/// <seealso cref="ITreatmentService"/>
/// <seealso cref="IDeviceStatusService"/>
/// <seealso cref="IProfileProjectionService"/>
/// <seealso cref="IFoodRepository"/>
/// <seealso cref="IActivityService"/>
[ApiController]
[Tags("V1")]
[Route("api/v1/[controller]")]
[ErrorEnvelope]
public class CountController : ControllerBase
{
    /// <summary>
    /// The selectors <c>{storage}/where</c> dispatches on. Every one must be classified in
    /// <see cref="LegacyStorageReadScopes"/> or handled by <see cref="ActivityReadScopeGuard"/>,
    /// which <c>CountableStorage_IsFullyClassified</c> asserts.
    /// </summary>
    internal static readonly string[] CountableStorage =
        ["entries", "treatments", "devicestatus", "profile", "food", "activity"];

    private const string UnreadableFindMessage = "The find carries no condition the activity collection can read.";

    private readonly IEntryService _entryService;
    private readonly ITreatmentService _treatmentService;
    private readonly IDeviceStatusService _deviceStatuses;
    private readonly IProfileProjectionService _profileProjectionService;
    private readonly IFoodRepository _foodRepository;
    private readonly IActivityService _activityService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CountController> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="CountController"/>.
    /// </summary>
    /// <param name="entryService">Service for glucose entry records.</param>
    /// <param name="treatmentService">Service for treatment records.</param>
    /// <param name="deviceStatuses">Service for device status records.</param>
    /// <param name="profileProjectionService">Service for profile projection and counting.</param>
    /// <param name="foodRepository">Repository for food records.</param>
    /// <param name="activityService">Service for activity operations.</param>
    /// <param name="timeProvider">Clock for the legacy default find window.</param>
    /// <param name="logger">Logger instance.</param>
    public CountController(
        IEntryService entryService,
        ITreatmentService treatmentService,
        IDeviceStatusService deviceStatuses,
        IProfileProjectionService profileProjectionService,
        IFoodRepository foodRepository,
        IActivityService activityService,
        TimeProvider timeProvider,
        ILogger<CountController> logger
    )
    {
        _entryService = entryService;
        _treatmentService = treatmentService;
        _deviceStatuses = deviceStatuses;
        _profileProjectionService = profileProjectionService;
        _foodRepository = foodRepository;
        _activityService = activityService;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Count entries matching specific criteria
    /// </summary>
    /// <param name="find">MongoDB-style find query filters (JSON format)</param>
    /// <param name="type">Entry type filter (sgv, mbg, cal)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Count of entries matching the criteria</returns>
    [HttpGet("entries/where")]
    [LegacyQuery("entries", Counts = true)]
    [NightscoutEndpoint("/api/v1/count/entries/where")]
    [ProducesResponseType(typeof(LegacyCountResult[]), 200)]
    [RequireScope(Scope.GlucoseRead)]
    public async Task<ActionResult<LegacyCountResult[]>> CountEntries(
        [FromQuery] string? find = null,
        [FromQuery] string? type = null,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Count entries endpoint requested with find: {Find}, type: {Type} from {RemoteIpAddress}",
            LogText.Sanitize(find),
            LogText.Sanitize(type),
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        var count = await CountEntriesAsync(find, type, cancellationToken);

        _logger.LogDebug("Found {Count} entries matching criteria", count);
        return LegacyCountResult.For(count);
    }

    /// <summary>
    /// Count treatments matching specific criteria
    /// </summary>
    /// <param name="find">MongoDB-style find query filters (JSON format)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Count of treatments matching the criteria</returns>
    [HttpGet("treatments/where")]
    [LegacyQuery("treatments", Counts = true)]
    [NightscoutEndpoint("/api/v1/count/treatments/where")]
    [ProducesResponseType(typeof(LegacyCountResult[]), 200)]
    [RequireScope(Scope.TreatmentsRead)]
    public async Task<ActionResult<LegacyCountResult[]>> CountTreatments(
        [FromQuery] string? find = null,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Count treatments endpoint requested with find: {Find} from {RemoteIpAddress}",
            LogText.Sanitize(find),
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        var count = await CountTreatmentsAsync(find, cancellationToken);

        _logger.LogDebug("Found {Count} treatments matching criteria", count);
        return LegacyCountResult.For(count);
    }

    /// <summary>
    /// Count device status entries matching specific criteria
    /// </summary>
    /// <param name="find">MongoDB-style find query filters (JSON format)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Count of device status entries matching the criteria</returns>
    [HttpGet("devicestatus/where")]
    [LegacyQuery("devicestatus", Counts = true)]
    [NightscoutEndpoint("/api/v1/count/devicestatus/where")]
    [ProducesResponseType(typeof(LegacyCountResult[]), 200)]
    [RequireScope(Scope.DevicesRead)]
    public async Task<ActionResult<LegacyCountResult[]>> CountDeviceStatus(
        [FromQuery] string? find = null,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Count device status endpoint requested with find: {Find} from {RemoteIpAddress}",
            LogText.Sanitize(find),
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        var count = await CountDeviceStatusesAsync(find, cancellationToken);

        _logger.LogDebug("Found {Count} device status entries matching criteria", count);
        return LegacyCountResult.For(count);
    }

    /// <summary>
    /// Count activity entries matching specific criteria.
    /// The count covers all activity categories, so it requires read access to every one of them.
    /// </summary>
    /// <param name="find">MongoDB-style find query filters (JSON format)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Count of activity entries matching the criteria</returns>
    /// <remarks>
    /// <c>CountActivitiesAsync</c> sums four storages — StateSpans, heart rates, step counts and
    /// sleep sessions — into a single number, so unlike the record-returning activity endpoints
    /// the result cannot be filtered down to the categories the caller holds. The requirement is
    /// therefore every category's read scope (AND), which is what the legacy admin, <c>api:*:read</c>
    /// and <c>readable</c> grants carry. Serving a per-category count needs a source-aware count on
    /// <c>IActivityService</c>.
    /// </remarks>
    [HttpGet("activity/where")]
    [LegacyQuery("activity", Counts = true)]
    [ScopeDecidedBy(typeof(ActivityReadScopeGuard))]
    [NightscoutEndpoint("/api/v1/count/activity/where")]
    [ProducesResponseType(typeof(LegacyCountResult[]), 200)]
    public async Task<ActionResult<LegacyCountResult[]>> CountActivity(
        [FromQuery] string? find = null,
        CancellationToken cancellationToken = default
    )
    {
        if (ActivityReadScopeGuard.RefuseUnlessEveryCategory(HttpContext) is { } refusal)
            return refusal;

        _logger.LogDebug(
            "Count activity endpoint requested with find: {Find} from {RemoteIpAddress}",
            LogText.Sanitize(find),
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        var activityFind = LegacyFindQueryString.Resolve(HttpContext?.Request, find);
        if (LegacyFindQueryString.IsUnreadableQueryString(activityFind))
            return BadRequest(new { status = 400, message = UnreadableFindMessage, type = "client" });

        var count = await _activityService.CountActivitiesAsync(activityFind, cancellationToken);

        _logger.LogDebug("Found {Count} activity entries matching criteria", count);
        return LegacyCountResult.For(count);
    }

    /// <summary>
    /// Generic count endpoint for any storage type.
    /// Requires read access to the category of the requested storage; <c>activity</c> requires every activity category.
    /// </summary>
    /// <param name="storage">Storage type (entries, treatments, devicestatus, profile, food, activity)</param>
    /// <param name="find">MongoDB-style find query filters (JSON format)</param>
    /// <param name="type">Additional type filter (for entries: sgv, mbg, cal)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Count of records matching the criteria</returns>
    /// <remarks>
    /// The storage is a route parameter, so the governing scope is resolved per request through
    /// <see cref="LegacyStorageReadScopes"/>. An attribute here would be an OR across every
    /// collection the route serves and would let a grant scoped to one category learn a row count
    /// for another. <c>activity</c> merges four categories and keeps the AND below.
    /// </remarks>
    [HttpGet("{storage}/where")]
    [LegacyQuery(Counts = true)]
    [ScopeDecidedBy(typeof(ActivityReadScopeGuard))]
    [ScopeDecidedBy(typeof(LegacyStorageReadScopes), nameof(LegacyStorageReadScopes.RefuseRead))]
    [NightscoutEndpoint("/api/v1/count/:storage/where")]
    [ProducesResponseType(typeof(LegacyCountResult[]), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    public async Task<ActionResult<LegacyCountResult[]>> CountGeneric(
        string storage,
        [FromQuery] string? find = null,
        [FromQuery] string? type = null,
        CancellationToken cancellationToken = default
    )
    {
        // NIGHTSCOUT-COMPAT: Nightscout 15.0.9 counts entries when the storage is unknown. A storage
        // that holds nothing to count is a mistake in the request, so it is refused with 400.
        if (!CountableStorage.Contains(storage, StringComparer.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Invalid storage type requested: {Storage}", LogText.Sanitize(storage));
            return BadRequest(
                new
                {
                    status = 400,
                    message = $"Invalid storage type: {storage}. Supported types: {string.Join(", ", CountableStorage)}",
                    type = "client",
                }
            );
        }

        // "activity" reaches CountActivitiesAsync, which merges four categories into one number, so
        // it needs every category's read scope rather than one storage's.
        var refusal = string.Equals(storage, "activity", StringComparison.OrdinalIgnoreCase)
            ? ActivityReadScopeGuard.RefuseUnlessEveryCategory(HttpContext)
            : LegacyStorageReadScopes.RefuseRead(HttpContext, storage);
        if (refusal is not null)
            return refusal;

        _logger.LogDebug(
            "Generic count endpoint requested for storage: {Storage}, find: {Find}, type: {Type} from {RemoteIpAddress}",
            LogText.Sanitize(storage),
            LogText.Sanitize(find),
            LogText.Sanitize(type),
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        long count;
        switch (storage.ToLowerInvariant())
        {
            case "entries":
                count = await CountEntriesAsync(find, type, cancellationToken);
                break;
            case "treatments":
                count = await CountTreatmentsAsync(find, cancellationToken);
                break;
            case "devicestatus":
                count = await CountDeviceStatusesAsync(find, cancellationToken);
                break;
            case "profile":
                count = await _profileProjectionService.CountProfilesAsync(find, cancellationToken);
                break;
            case "food":
                var foodFind = LegacyFindQueryString.Resolve(HttpContext?.Request, find);
                if (Food.FindRefusal(FindQuery.Parse(foodFind)) is { } foodRefusal)
                    return BadRequest(new { status = 400, message = foodRefusal, type = "client" });

                count = await _foodRepository.CountFoodAsync(foodFind, type, cancellationToken);
                break;
            case "activity":
                var activityFind = LegacyFindQueryString.Resolve(HttpContext?.Request, find);
                if (LegacyFindQueryString.IsUnreadableQueryString(activityFind))
                    return BadRequest(new { status = 400, message = UnreadableFindMessage, type = "client" });

                count = await _activityService.CountActivitiesAsync(activityFind, cancellationToken);
                break;
            default:
                // This shouldn't happen due to validation above, but just in case
                return BadRequest(
                    new
                    {
                        status = 400,
                        message = $"Unsupported storage type: {storage}",
                        type = "client",
                    }
                );
        }

        _logger.LogDebug("Found {Count} {Storage} records matching criteria", count, LogText.Sanitize(storage));
        return LegacyCountResult.For(count);
    }

    private Task<long> CountEntriesAsync(string? find, string? type, CancellationToken ct) =>
        _entryService.CountEntriesAsync(Windowed(find, "date"), type, ct);

    private Task<long> CountTreatmentsAsync(string? find, CancellationToken ct) =>
        _treatmentService.CountTreatmentsAsync(Windowed(find, "created_at"), ct);

    private Task<long> CountDeviceStatusesAsync(string? find, CancellationToken ct) =>
        _deviceStatuses.CountDeviceStatusesAsync(FindQuery.ParseDeviceStatus(Windowed(find, "created_at")), ct);

    /// <summary>
    /// The request's find over the last four days, unless it names a date or an id. Nightscout's
    /// <c>aggregate.js</c> windows every count, one with no find included.
    /// </summary>
    private string? Windowed(string? find, string dateField) =>
        LegacyFindDateWindow.Apply(
            LegacyFindQueryString.Resolve(HttpContext?.Request, find), _timeProvider.GetUtcNow(), dateField,
            windowUnfiltered: true);
}

/// <summary>
/// One row of a legacy count: the output of Nightscout's
/// <c>$group { _id: null, count: { $sum: 1 } }</c> aggregate.
/// </summary>
public sealed class LegacyCountResult
{
    /// <summary>The group key, always null because the aggregate groups every match together.</summary>
    [JsonPropertyName("_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Id => null;

    /// <summary>Number of records matching the query criteria.</summary>
    [JsonPropertyName("count")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public long Count { get; init; }

    /// <summary>
    /// The aggregate's output for <paramref name="count"/> matches: no row when nothing matches,
    /// since a <c>$group</c> over an empty input emits no document.
    /// </summary>
    internal static OkObjectResult For(long count) =>
        new(count == 0 ? Array.Empty<LegacyCountResult>() : new[] { new LegacyCountResult { Count = count } });
}
