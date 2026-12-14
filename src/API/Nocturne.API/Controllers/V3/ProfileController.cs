using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;

namespace Nocturne.API.Controllers.V3;

/// <summary>
/// Nightscout profile documents, with paging, field selection, sorting and filtering. A client can list, read,
/// create, update and delete profiles, and read changes since a given modified time.
/// </summary>
/// <remarks>
/// Provides full V3 API compatibility with Nightscout profile endpoints, at /api/v3/profile.
/// </remarks>
/// <seealso cref="IProfileProjectionService"/>
/// <seealso cref="IProfileWriteService"/>
/// <seealso cref="Profile"/>
/// <seealso cref="BaseV3Controller{T}"/>
[ApiController]
[Tags("V3")]
[Route("api/v3/[controller]")]
[Authorize(Policy = PolicyNames.HasPermissions)]
public class ProfileController : BaseV3Controller<Profile>
{
    /// <summary>
    /// The most profiles one history page holds. Nightscout's cap is <see cref="BaseV3Controller{T}.MaxLimit"/>
    /// for every collection; the gap is tracked apart from this controller.
    /// </summary>
    private const int ProfileHistoryMaxLimit = 100;

    private readonly IProfileProjectionService _projectionService;
    private readonly IProfileWriteService _writeService;
    private readonly ICollectionLastModifiedReader _collections;

    public ProfileController(
        IProfileProjectionService projectionService,
        IProfileWriteService writeService,
        IDocumentProcessingService documentProcessingService,
        ILogger<ProfileController> logger,
        ICollectionLastModifiedReader collections
    )
        : base(documentProcessingService, logger)
    {
        _projectionService = projectionService;
        _writeService = writeService;
        _collections = collections;
    }

    /// <summary>
    /// When a search's answer last changed: the newest write to any table a profile is read from,
    /// deleted rows included, and at least the newest served stamp. A document's own stamp can go
    /// down (deleting the newest version of a store it joins leaves the older one's), so the served
    /// stamps alone would answer a conditional GET with 304 over a changed document. With no write
    /// recorded, the served stamps.
    /// </summary>
    private async Task<DateTimeOffset?> SearchLastModifiedAsync(
        IReadOnlyCollection<Profile> profiles, CancellationToken ct)
    {
        var served = GetLastModified(profiles.Cast<object>());
        if (await _collections.LastModifiedAsync(ApplicationConstants.ApiRoutes.Native.Profile, ct) is not { } stamp)
            return served;

        var written = new DateTimeOffset(DateTime.SpecifyKind(stamp, DateTimeKind.Utc));
        return served is { } newest && newest > written ? newest : written;
    }

    /// <summary>
    /// Get profiles with V3 API features including pagination, field selection, and advanced filtering
    /// </summary>
    /// <returns>V3 profiles collection response</returns>
    [HttpGet]
    [NightscoutEndpoint("/api/v3/profile")]
    [ProducesResponseType(typeof(V3CollectionResponse<object>), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(304)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.TherapyRead)]
    [ErrorEnvelope]
    public async Task<ActionResult> GetProfiles(CancellationToken cancellationToken = default)
    {
        var parameters = ParseV3QueryParameters();

        // Get profiles from projection service
        var profiles = await _projectionService.GetProfilesAsync(
            count: parameters.Limit,
            skip: parameters.Offset,
            descending: parameters.Sort.Descending,
            ct: cancellationToken
        );

        var profilesList = profiles.ToList();

        var lastModified = await SearchLastModifiedAsync(profilesList, cancellationToken);

        if (lastModified.HasValue && ShouldReturn304(lastModified.Value, parameters))
        {
            return StatusCode(304);
        }

        _logger.LogDebug(
            "Successfully returned {Count} profiles with V3 format",
            profilesList.Count
        );

        // CreateV3CollectionResponse returns the {status, result} envelope IActionResult;
        // wrapping it in Ok(...) again would serialize the ActionResult object itself.
        return (ActionResult)CreateV3CollectionResponse(
            profilesList.Select(p => ToV3Document(p, p.Id)).ToList(),
            parameters,
            lastModified
        );
    }

    /// <summary>
    /// Get profiles modified since a given timestamp (for AAPS incremental sync).
    /// </summary>
    /// <param name="lastModified">Unix timestamp in milliseconds. Only profiles modified after this time are returned.</param>
    /// <param name="limit">Maximum number of profiles to return (1-100, default 10).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>V3 collection of <see cref="Profile"/> records modified since the given timestamp.</returns>
    /// <remarks>
    /// AAPS calls this on every incremental profile sync after the first load; without this
    /// route its profile cursor never advances and it re-requests (and errors) every cycle.
    /// </remarks>
    /// <response code="200">Profiles modified since the given timestamp.</response>
    /// <response code="500">Internal server error.</response>
    [HttpGet("history/{lastModified:long}")]
    [NightscoutEndpoint("/api/v3/profile/history/{lastModified}")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.TherapyRead)]
    [ErrorEnvelope]
    public Task<ActionResult> GetProfileHistory(
        long lastModified,
        [FromQuery] int limit = 10,
        CancellationToken cancellationToken = default
    )
        =>
        CreateV3HistoryResponseAsync(
            "profile",
            lastModified,
            limit,
            (since, take) =>
                _projectionService.GetProfilesModifiedSinceAsync(since, take, cancellationToken),
            records => records.Select(p => ToV3Document(p, p.Id)).ToList(),
            echoRequestCursorWhenEmpty: true,
            maxLimit: ProfileHistoryMaxLimit
        );

    /// <summary>
    /// Get a specific profile by ID with V3 format
    /// </summary>
    /// <param name="id">Profile ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Single profile in V3 format</returns>
    [HttpGet("{id}")]
    [NightscoutEndpoint("/api/v3/profile/{id}")]
    [ProducesResponseType(typeof(V3Envelope<object>), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.TherapyRead)]
    [ErrorEnvelope]
    public async Task<ActionResult> GetProfileById(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "V3 profile by ID endpoint requested for ID {Id} from {RemoteIpAddress}",
            id,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        var profile = await _projectionService.GetProfileByIdAsync(id, cancellationToken);

        if (profile == null)
            return await ProfileMissingAsync(id, cancellationToken);

        var parameters = ParseV3QueryParameters(readSort: false); // Apply field selection if specified
        var result = ApplyFieldSelection(new[] { ToV3Document(profile, profile.Id) }, parameters.Fields)
            .FirstOrDefault();

        _logger.LogDebug("Successfully returned profile with ID {Id}", id);

        return CreateV3SuccessResponse(result!);
    }

    /// <summary>
    /// Create new profiles with V3 format and deduplication support
    /// </summary>
    /// <param name="profileData">Profile data to create (single object or array)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The <see cref="V3CreateResponse"/> for one document; the created profiles for an array.</returns>
    [HttpPost]
    [Authorize]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v3/profile")]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> CreateProfile(
        [FromBody] JsonElement profileData,
        CancellationToken cancellationToken = default
    )
    {
        var profiles = ParseCreateRequestFromJsonElement(profileData);

        if (!profiles.Any())
        {
            return CreateV3ErrorResponse(
                400,
                "Invalid request body",
                "Request body must contain valid profile data"
            );
        }

        // Process each profile (date parsing, validation, etc.)
        foreach (var profile in profiles)
        {
            // The identifier and created_at fills read these before the service purifies the record.
            _documentProcessingService.SanitizeNamed(profile, ["_id", "created_at", "defaultProfile"]);
            ProcessProfileForCreation(profile);
        }

        // Create profiles with deduplication support
        var createdProfiles = await _writeService.CreateProfilesAsync(
            profiles,
            cancellationToken
        );

        _logger.LogDebug("Successfully created {Count} profiles", createdProfiles.Count());

        if (profileData.ValueKind == JsonValueKind.Array)
        {
            return StatusCode(201, createdProfiles.ToArray());
        }

        if (createdProfiles.Invalidated is [var invalidated])
            return V3Deduplicated(invalidated.Id, srvModified: null);

        var created = createdProfiles.First();
        return V3Created(nameof(GetProfileById), created.Id);
    }

    /// <summary>
    /// Update a profile by ID with V3 format
    /// </summary>
    /// <param name="id">Profile ID to update</param>
    /// <param name="profile">Updated profile data</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200, "lastModified": ...}</c> on success</returns>
    /// <response code="400">The body is invalid, or changes a field the client may not modify, such as <c>date</c> or <c>isValid</c>.</response>
    [HttpPut("{id}")]
    [Authorize]
    [BufferRequestBody]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v3/profile/{id}")]
    [ProducesResponseType(200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> UpdateProfile(
        string id,
        [FromBody] Profile profile,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "V3 profile update endpoint requested for ID {Id} from {RemoteIpAddress}",
            id,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        if (profile == null)
        {
            return CreateV3ErrorResponse(
                400,
                "Invalid request body",
                "Request body must contain valid profile data"
            );
        }

        var stored = await _projectionService.GetProfileByIdAsync(id, cancellationToken);
        if (stored is null && profile.IsValid == false)
            return ImmutableFieldRefusal("isValid");

        if (stored is not null
            && UnwrittenUpdateAnswer(
                V3Collection.Profile, await SentBodyAsync(cancellationToken),
                ToV3Document(stored, stored.Id), id, replace: true) is { } refused)
            return refused;

        _documentProcessingService.PurifyDocument(profile);
        ProcessProfileForCreation(profile);

        var updatedProfile = await _writeService.UpdateProfileAsync(
            id,
            profile,
            cancellationToken
        );

        if (updatedProfile == null)
            return await ProfileMissingAsync(id, cancellationToken);

        _logger.LogDebug("Successfully updated profile with ID {Id}", id);

        return V3Replaced();
    }

    /// <summary>
    /// Delete a profile by ID
    /// </summary>
    /// <param name="id">Profile ID to delete</param>
    /// <param name="permanent"><c>true</c> to erase the profile rather than keep it as deleted.</param>
    /// <param name="tombstones">The tombstones of deleted documents.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200}</c> on success</returns>
    /// <response code="200">The profile was deleted, deleted again, or erased.</response>
    /// <response code="404">No profile was stored under the id, or it was erased.</response>
    [HttpDelete("{id}")]
    [Authorize]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v3/profile/{id}")]
    [ProducesResponseType(200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public Task<ActionResult> DeleteProfile(
        string id,
        [FromQuery] string? permanent,
        [FromServices] ITombstoneStore tombstones,
        CancellationToken cancellationToken = default
    ) =>
        V3DeleteAsync(
            tombstones,
            V3Collection.Profile,
            permanent,
            ct => _writeService.DeleteProfileAsync(id, ct),
            ct => _projectionService.GetProfileTombstonesAsync(id, ct),
            "Profile not found",
            $"Profile with ID '{id}' was not found",
            cancellationToken);

    private Task<ActionResult> ProfileMissingAsync(string id, CancellationToken ct) =>
        V3MissingAsync(_projectionService.GetProfileTombstonesAsync(id, ct), "Profile not found", $"Profile with ID '{id}' was not found");

    /// <summary>
    /// Process profile for creation/update (date parsing, validation, etc.)
    /// Follows the legacy API v3 behavior exactly
    /// </summary>
    /// <param name="profile">Profile to process</param>
    private void ProcessProfileForCreation(Profile profile)
    {
        // Generate identifier if not present (legacy behavior)
        if (string.IsNullOrEmpty(profile.Id))
        {
            profile.Id = GenerateIdentifier(profile);
        }

        // Ensure profile has required properties for V3 compatibility
        if (string.IsNullOrEmpty(profile.CreatedAt))
        {
            profile.CreatedAt = IsoTimestamp.Format(DateTime.UtcNow);
        }

        // Validate profile structure
        if (profile.Store == null)
        {
            profile.Store = new Dictionary<string, ProfileData>();
        }
    }

    /// <summary>
    /// Generate identifier for profile following legacy API v3 logic
    /// Uses created_at for profile deduplication fallback
    /// </summary>
    /// <param name="profile">Profile record</param>
    /// <returns>Generated identifier</returns>
    private string GenerateIdentifier(Profile profile)
    {
        // Legacy API v3 uses created_at for profile deduplication
        var identifierParts = new List<string>();

        if (
            UploaderTimestamp.TryParse(profile.CreatedAt, out var parsedDate)
        )
        {
            identifierParts.Add(IsoTimestamp.Format(parsedDate.UtcDateTime));
        }

        // Add profile name if available for better identification
        if (!string.IsNullOrEmpty(profile.DefaultProfile))
        {
            identifierParts.Add(profile.DefaultProfile);
        }

        // If we have identifying parts, create a hash-based identifier
        if (identifierParts.Any())
        {
            var combined = string.Join("-", identifierParts);
            return $"profile-{combined.GetHashCode():X}";
        }

        // Fallback to GUID for unique identification
        return Guid.CreateVersion7().ToString();
    }

    /// <summary>
    /// Parse create request from JsonElement for Profile objects
    /// </summary>
    /// <param name="jsonElement">JsonElement containing profile data (single object or array)</param>
    /// <returns>Collection of Profile objects</returns>
    private IEnumerable<Profile> ParseCreateRequestFromJsonElement(JsonElement jsonElement)
    {
        try
        {
            return NightscoutJsonBody.ReadObjects<Profile>(jsonElement) ?? [];
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse profile data from JsonElement");
            throw new V3InvalidRequestException("Invalid request data");
        }
    }

}
