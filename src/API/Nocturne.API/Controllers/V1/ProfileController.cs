using System.Text.Json;
using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Controllers.V1;

/// <summary>
/// Nightscout profile documents. A client can list, read, create, update and delete profiles, and read the current profile.
/// </summary>
/// <remarks>
/// Implements the /api/v1/profile/* endpoints from the legacy JavaScript implementation.
/// </remarks>
/// <seealso cref="IProfileProjectionService"/>
/// <seealso cref="IProfileWriteService"/>
[ApiController]
[Tags("V1")]
[Route("api/v1/[controller]")]
[Authorize(Policy = PolicyNames.HasPermissions)]
[ErrorEnvelope]
public class ProfileController : ControllerBase
{
    private readonly IProfileProjectionService _projectionService;
    private readonly IProfileWriteService _writeService;
    private readonly IDocumentProcessingService _documentProcessingService;
    private readonly ILogger<ProfileController> _logger;
    private readonly ICollectionLastModifiedReader _collections;
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of <see cref="ProfileController"/>.
    /// </summary>
    /// <param name="projectionService">Service for reading legacy profile projections from V4 data.</param>
    /// <param name="writeService">Service for profile write operations.</param>
    /// <param name="documentProcessingService">Sanitizes every string of a profile a write stores.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="collections">When the profile collection last changed, for <c>Last-Modified</c>.</param>
    /// <param name="time">The clock that tells whether the second of the last change is over.</param>
    public ProfileController(
        IProfileProjectionService projectionService,
        IProfileWriteService writeService,
        IDocumentProcessingService documentProcessingService,
        ILogger<ProfileController> logger,
        ICollectionLastModifiedReader collections,
        TimeProvider time
    )
    {
        _projectionService = projectionService;
        _writeService = writeService;
        _documentProcessingService = documentProcessingService;
        _logger = logger;
        _collections = collections;
        _time = time;
    }

    /// <summary>
    /// When what <paramref name="newest"/> serves last changed: its own time, the newest write to any table a profile
    /// is read from, deleted rows included, and the remote-control registrations' last change
    /// (<see cref="ICollectionLastModifiedReader"/>), the stamp v3 search and <c>/api/v3/lastModified</c> read. The
    /// document's served stamp alone can go down (deleting the newest version of a store it joins leaves the older
    /// one's), which would answer a conditional GET with 304 over a changed document.
    /// </summary>
    private async Task<DateTimeOffset> ServedLastModifiedAsync(Profile newest, CancellationToken ct)
    {
        var served = Math.Max(newest.Mills, newest.SrvModified ?? 0);
        if (await _collections.LastModifiedAsync(ApplicationConstants.ApiRoutes.Native.Profile, ct) is { } written)
            served = Math.Max(served, new DateTimeOffset(DateTime.SpecifyKind(written, DateTimeKind.Utc)).ToUnixTimeMilliseconds());
        return DateTimeOffset.FromUnixTimeMilliseconds(served);
    }

    /// <summary>
    /// Sends <paramref name="lastModified"/> as <c>Last-Modified</c>, to the whole second, and tells whether the
    /// request's <c>If-Modified-Since</c> names that second or a later one, so the client holds what would be served.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both headers name whole seconds, so the stamp is compared truncated to its second: compared to the millisecond,
    /// a <c>Last-Modified</c> echoed back is earlier than the change it names, and no read would ever be answered 304.
    /// </para>
    /// <para>
    /// A second that is not over can still take a write after this read, and the truncated stamp would not tell that
    /// write from the ones this read serves: a poller echoing a <c>Last-Modified</c> sent in that second would be
    /// answered 304 over the write, and keep the older document (a replaced token) until something else changed. So
    /// while the second of the last change runs, no <c>Last-Modified</c> is sent and no 304 answered: the poller reads
    /// the whole document once more, and gets a <c>Last-Modified</c> that no later write can share on its next read.
    /// A client that sends its own fetch time instead of the header it was sent can still miss a write later in the
    /// second it fetched in, as with any stamp kept to the second.
    /// </para>
    /// </remarks>
    private bool IsNotModified(DateTimeOffset lastModified)
    {
        var second = lastModified.ToUnixTimeSeconds();
        if (second >= _time.GetUtcNow().ToUnixTimeSeconds())
            return false;

        var sent = DateTimeOffset.FromUnixTimeSeconds(second);
        Response.Headers.LastModified = sent.ToString("R", CultureInfo.InvariantCulture);
        return Request.Headers.IfModifiedSince.Count > 0
            && DateTimeOffset.TryParse(
                Request.Headers.IfModifiedSince.ToString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var ifModifiedSince)
            && sent <= ifModifiedSince;
    }

    /// <summary>
    /// Get profiles with optional pagination
    /// </summary>
    /// <param name="count">Maximum number of profiles to return (default: 10)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of profiles</returns>
    [HttpGet]
    [NightscoutEndpoint("/api/v1/profile")]
    [ProducesResponseType(typeof(Profile[]), 200)]
    [ProducesResponseType(typeof(Profile[]), 304)] // Not Modified response
    [RequireScope(Scope.TherapyRead)]
    public async Task<ActionResult<Profile[]>> GetProfiles(
        [FromQuery] int? count = null,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Profile GET endpoint requested with count: {Count} from {RemoteIpAddress}",
            count,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        try
        {
            // Limit count to reasonable maximum to prevent abuse
            var pageSize = Math.Min(count ?? 10, 1000);
            var profiles = await _projectionService.GetProfilesAsync(
                count: pageSize,
                skip: 0,
                ct: cancellationToken
            );
            var profilesArray = profiles.ToArray();
            if (profilesArray.Length == 0 && await _projectionService.GetProjectedProfileAsync(cancellationToken) is { } projected)
                profilesArray = [projected];

            // Set Last-Modified header for caching
            DateTimeOffset lastModified;
            if (profilesArray.Length > 0)
            {
                lastModified = await ServedLastModifiedAsync(profilesArray[0], cancellationToken);
            }
            else
            {
                lastModified = _time.GetUtcNow().AddDays(-1); // Default fallback
            }

            if (IsNotModified(lastModified))
            {
                _logger.LogDebug("Returning 304 Not Modified for profiles request");
                return StatusCode(304, Array.Empty<Profile>());
            }

            _logger.LogDebug("Returning {Count} profiles", profilesArray.Length);
            return Ok(profilesArray);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client cancelled the request (navigated away, closed tab, etc.)
            // This is normal behavior, not an error
            _logger.LogDebug("Profile request was cancelled by the client");
            return StatusCode(499, Array.Empty<Profile>()); // 499 = Client Closed Request (nginx convention)
        }
    }

    /// <summary>
    /// Get profile history documents (plural collection alias).
    /// Legacy Nightscout serves /api/v1/profiles.json as a filterable collection; LoopFollow
    /// polls it with find[startDate][$lte]=… for the profile history behind its basal rendering.
    /// </summary>
    /// <param name="count">Maximum number of profiles to return (default: 10)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of profiles matching the find query, newest first</returns>
    [HttpGet("/api/v1/profiles")]
    [NightscoutEndpoint("/api/v1/profiles")]
    [ProducesResponseType(typeof(Profile[]), 200)]
    [RequireScope(Scope.TherapyRead)]
    public async Task<ActionResult<Profile[]>> GetProfileHistory(
        [FromQuery] int? count = null,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var queryString = HttpContext?.Request?.QueryString.ToString() ?? string.Empty;
            var find = FindQuery.Parse(queryString.TrimStart('?'));

            var pageSize = Math.Min(count ?? 10, 1000);

            // Filter before limiting: a find that excludes the newest documents must still
            // surface older matches. Profile history is small, so fetch the route's maximum.
            var profiles = await _projectionService.GetProfilesAsync(
                count: 1000,
                skip: 0,
                ct: cancellationToken
            );

            return Ok(profiles.Where(find.Matches).Take(pageSize).ToArray());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499, Array.Empty<Profile>());
        }
    }

    /// <summary>
    /// Create or update a profile.
    /// Nightscout accepts either a single profile object or an array of profiles. A document whose
    /// <c>_id</c> names a stored profile, or the one it was served under, replaces that profile: the stores
    /// it no longer carries are deleted.
    /// </summary>
    /// <param name="body">Profile(s) to create or update (single object or array)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Created profiles with assigned IDs as an array</returns>
    [HttpPost]
    [Authorize]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v1/profile")]
    [ProducesResponseType(typeof(Profile[]), 200)]
    [ProducesResponseType(400)]
    public async Task<ActionResult<Profile[]>> CreateProfiles(
        [FromBody] System.Text.Json.JsonElement body,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var profiles = NightscoutJsonBody.ReadObjects<Profile>(body);
            if (profiles is null)
            {
                _logger.LogDebug("Invalid profile data format");
                return BadRequest("Invalid profile data format");
            }

            _logger.LogDebug("Processing {Count} profiles", profiles.Count);

            if (profiles.Count == 0)
            {
                _logger.LogDebug("No profiles provided in request body");
                return Ok(Array.Empty<Profile>());
            }

            foreach (var created in profiles)
            {
                // The stamp reads created_at before the service purifies the record.
                _documentProcessingService.SanitizeNamed(created, ["created_at"]);
                StampCreatedAt(created);
            }

            var createdProfiles = await _writeService.CreateProfilesAsync(
                profiles,
                cancellationToken
            );
            if (body.ValueKind == System.Text.Json.JsonValueKind.Object && createdProfiles.Count == 0)
                return BadRequest(ProfileUpdate.NothingToWriteMessage);

            var result = createdProfiles.ToArray();

            _logger.LogDebug("Created {Count} profiles", result.Length);
            return Ok(result);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Invalid JSON in create profiles request");
            return BadRequest("Invalid profile data format");
        }
    }

    /// <summary>
    /// Replace the profile document named by the body's <c>_id</c>, inserting it when none is stored.
    /// </summary>
    /// <param name="profile">The whole profile document, carrying its <c>_id</c></param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The saved profile</returns>
    [HttpPut]
    [Authorize]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v1/profile")]
    [ProducesResponseType(typeof(Profile), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(409)]
    [ProducesResponseType(500)]
    public async Task<ActionResult<Profile>> UpdateProfile(
        [FromBody] Profile profile,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(profile?.Id))
        {
            return BadRequest("Profile _id is required for update");
        }

        _documentProcessingService.PurifyDocument(profile);
        StampCreatedAt(profile);

        var saved = await _writeService.UpdateProfileAsync(
            profile.Id,
            profile,
            cancellationToken
        );
        return saved switch
        {
            null => Conflict("A profile with this _id was deleted and cannot be recreated"),
            { NothingToWrite: true } => BadRequest(ProfileUpdate.NothingToWriteMessage),
            _ => Ok(saved.Saved),
        };
    }

    /// <summary>
    /// Gives a document posted without <c>created_at</c> the time it arrived, as Nightscout's create and
    /// save do, so one with no <c>startDate</c> or <c>mills</c> either starts then rather than at the epoch.
    /// </summary>
    private static void StampCreatedAt(Profile profile)
    {
        if (string.IsNullOrEmpty(profile.CreatedAt))
            profile.CreatedAt = IsoTimestamp.Format(DateTime.UtcNow);
    }

    /// <summary>
    /// Delete every profile document except the newest <c>keep</c> (query), bounded by
    /// <see cref="TryParseKeep"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The <see cref="LegacyDeleteStatus"/> body</returns>
    [HttpDelete]
    [Authorize]
    [RequireScope(Scope.FullAccess)]
    [NightscoutEndpoint("/api/v1/profile")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    public async Task<ActionResult> PruneProfiles(CancellationToken cancellationToken = default)
    {
        var keep = Request.Query.TryGetValue("keep", out var raw) ? raw.ToString() : null;
        if (!TryParseKeep(keep, out var keepCount))
        {
            return BadRequest("keep must be a whole number between 10 and 10000");
        }

        var deleted = await _writeService.PruneProfilesAsync(keepCount, cancellationToken);
        return Ok(LegacyDeleteStatus.For(deleted));
    }

    /// <summary>
    /// Delete a profile document by id.
    /// </summary>
    /// <param name="id">The profile document's <c>_id</c></param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The <see cref="LegacyDeleteStatus"/> body, found or not</returns>
    [HttpDelete("{id}")]
    [Authorize]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v1/profile/:_id")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(500)]
    public async Task<ActionResult> DeleteProfile(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        var deleted = await _writeService.DeleteProfileAsync(id, cancellationToken);
        return Ok(LegacyDeleteStatus.For(deleted ? 1 : 0));
    }

    /// <summary>
    /// Nightscout's bounds on a prune: a missing <c>keep</c> keeps 100, and anything that is not a
    /// whole number from 10 to 10000 is refused, so a typo cannot empty the collection.
    /// </summary>
    private static bool TryParseKeep(string? keep, out int keepCount)
    {
        keepCount = 100;
        if (keep is null)
            return true;

        return int.TryParse(
                keep,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out keepCount
            )
            && keepCount is >= 10 and <= 10000;
    }

    /// <summary>
    /// Get the current active profile
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The current active profile as a single object (Nightscout format), or the JSON literal <c>null</c> when no profile exists</returns>
    [HttpGet("current")]
    [NightscoutEndpoint("/api/v1/profile/current")]
    [ProducesResponseType(typeof(Profile), 200)]
    [ProducesResponseType(typeof(Profile[]), 304)] // Not Modified response
    [RequireScope(Scope.TherapyRead)]
    public async Task<ActionResult> GetCurrentProfile(
        CancellationToken cancellationToken = default
    )
    {
        var profile = await _projectionService.GetCurrentProfileAsync(cancellationToken)
            ?? await _projectionService.GetProjectedProfileAsync(cancellationToken);

        if (profile == null)
        {
            _logger.LogDebug("No current profile found, returning null");
            return Content("null", "application/json");
        }

        if (IsNotModified(await ServedLastModifiedAsync(profile, cancellationToken)))
        {
            _logger.LogDebug("Returning 304 Not Modified for current profile request");
            return StatusCode(304, Array.Empty<Profile>());
        }

        _logger.LogDebug("Returning current profile with ID: {ProfileId}", profile.Id);
        // Nightscout returns a single object, not an array
        return Ok(profile);
    }

    /// <summary>
    /// Get a specific profile by ID or treat the spec as a profile ID
    /// </summary>
    /// <param name="spec">The profile ID (24-character hex string for MongoDB ObjectId)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The profile with the specified ID, or empty array if not found</returns>
    [HttpGet("{spec}")]
    [NightscoutEndpoint("/api/v1/profile/{spec}")]
    [ProducesResponseType(typeof(Profile[]), 200)]
    [ProducesResponseType(typeof(Profile[]), 304)] // Not Modified response
    [RequireScope(Scope.TherapyRead)]
    public async Task<ActionResult<Profile[]>> GetProfile(
        string spec,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Profile spec endpoint requested with spec: {Spec} from {RemoteIpAddress}",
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
            // Fetch specific profile by ID
            var profile = await _projectionService.GetProfileByIdAsync(
                spec,
                cancellationToken
            );

            if (profile == null)
            {
                _logger.LogDebug("Profile with ID {ProfileId} not found", spec);
                return Ok(Array.Empty<Profile>());
            }

            if (IsNotModified(await ServedLastModifiedAsync(profile, cancellationToken)))
            {
                _logger.LogDebug("Returning 304 Not Modified for profile ID {ProfileId}", spec);
                return StatusCode(304, Array.Empty<Profile>());
            }

            _logger.LogDebug("Returning profile with ID: {ProfileId}", spec);
            return Ok(new[] { profile });
        }
        else
        {
            // For non-ObjectId specs, return empty array (consistent with Nightscout behavior)
            _logger.LogDebug("Spec {Spec} is not a valid MongoDB ObjectId", spec);
            return Ok(Array.Empty<Profile>());
        }
    }
}
