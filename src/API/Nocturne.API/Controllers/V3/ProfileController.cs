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
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Infrastructure.Data;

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
    /// Get profiles with V3 API features including pagination, field selection, and advanced filtering
    /// </summary>
    /// <returns>V3 profiles collection response</returns>
    [HttpGet]
    [NightscoutEndpoint("/api/v3/profile")]
    [ProducesResponseType(typeof(V3CollectionResponse<object>), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.TherapyRead)]
    [ErrorEnvelope]
    public async Task<ActionResult> GetProfiles(CancellationToken cancellationToken = default)
    {
        var parameters = ParseV3QueryParameters();

        var profilesList = PushTargetReadGuard.Redact(await SearchAsync(parameters, cancellationToken), HttpContext);

        // The served stamps alone can go down (deleting the newest version of a store a document joins leaves the
        // older one's), and the ETag sent with them is the cursor AAPS resumes its history reads from.
        var change = await _collections.ProfileChangeAsync(cancellationToken);
        DateTimeOffset? written = change.At is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null;
        var lastModified = new[] { GetLastModified(profilesList), written }.Max();

        ProfileStoreLimits.CheckRepeated(profilesList);
        _logger.LogDebug(
            "Successfully returned {Count} profiles with V3 format",
            profilesList.Count
        );

        // CreateV3CollectionResponse returns the {status, result} envelope IActionResult;
        // wrapping it in Ok(...) again would serialize the ActionResult object itself.
        var response = (ActionResult)CreateV3CollectionResponse(
            profilesList.Select(p => ToV3Document(p, p.Id)).ToList(),
            parameters,
            lastModified
        );
        // CreateV3CollectionResponse sends one for the ETag that AAPS cannot read a search without.
        if (change.Unreadable)
            Response.Headers.Remove("Last-Modified");
        return response;
    }

    /// <summary>The fields <see cref="IProfileProjectionService.GetProfileDatesAsync"/> gives without assembling a document.</summary>
    private static readonly HashSet<string> ListedFields = ["date", "_id", "identifier"];

    /// <summary>
    /// A page of the profiles the request's filters match, ordered by the field it names and then by start time and id.
    /// A search that names nothing but <see cref="ListedFields"/> assembles only its page: AAPS asks for
    /// <c>sort$desc=date&amp;limit=1</c>.
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout orders a search that names no sort by <c>identifier</c>, a hash of device and
    /// date. Here it is ordered by start time, oldest first, which a reader can follow.
    /// </remarks>
    private async Task<List<Profile>> SearchAsync(V3QueryParameters parameters, CancellationToken ct)
    {
        var filter = FindOf(parameters);
        if (filter is null && parameters.Sort.Field is null)
            return [.. await _projectionService.GetProfilesAsync(parameters.Limit, parameters.Offset, descending: false, ct)];

        var find = FindQuery.Parse(filter);
        if (find.Fields.All(ListedFields.Contains) && (parameters.Sort.Field is not { } field || ListedFields.Contains(field)))
        {
            var ids = Page(
                await _projectionService.GetProfileDatesAsync(ct),
                listed => WithIdentifier(new JsonObject { ["date"] = listed.Date }, listed.Id),
                listed => (listed.Start, listed.Id)).ConvertAll(listed => listed.Id);
            var assembled = await _projectionService.GetProfilesByIdAsync(ids, ct);
            return [.. ids.Where(assembled.ContainsKey).Select(id => assembled[id])];
        }

        // Newest first from the start, which is how the read knows the document that serves the remote-control fields.
        // A filter or a sort compares only what the answer shows this caller, one document at a time.
        var profiles = PushTargetReadGuard.Redact(
            await _projectionService.GetProfilesAsync(int.MaxValue, skip: 0, descending: true, ct), HttpContext);
        var page = Page(
            profiles,
            profile =>
            {
                var document = ToFilterDocument(profile, profile.Id);
                document["date"] = profile.Date ?? StartOf(profile);
                return document;
            },
            profile => (StartOf(profile), profile.Id!));
        if (find.HasAbandonedRegex)
            _logger.LogWarning("A profile $re filter ran out of its time budget; matches may be incomplete");
        return page;

        List<TRecord> Page<TRecord>(
            IEnumerable<TRecord> records, Func<TRecord, JsonObject> documentOf, Func<TRecord, (long Start, string Id)> rankOf)
        {
            var matching = records
                .Until(ct)
                .Select(record => (Record: record, Document: documentOf(record), Rank: rankOf(record)))
                .Where(match => find.Matches(JsonSerializer.SerializeToElement(match.Document)))
                .Select(match => (match.Record, Key: V3DocumentOrder.KeyOf(match.Document, parameters.Sort.Field), match.Rank));
            var ordered = parameters.Sort.Descending
                ? matching.OrderByDescending(m => m.Key).ThenByDescending(m => m.Rank.Start).ThenByDescending(m => m.Rank.Id, StringComparer.Ordinal)
                : matching.OrderBy(m => m.Key).ThenBy(m => m.Rank.Start).ThenBy(m => m.Rank.Id, StringComparer.Ordinal);
            return [.. ordered.Skip(parameters.Offset).Take(parameters.Limit).Select(m => m.Record)];
        }
    }

    /// <summary>The start of a profile as served. Its <c>created_at</c> can be the time of an import.</summary>
    private static long StartOf(Profile profile) =>
        UploaderTimestamp.ParseUtcDateTime(profile.StartDate)?.ToMills() ?? profile.Mills;

    /// <summary>
    /// Get profiles modified since a given timestamp (for AAPS incremental sync).
    /// </summary>
    /// <param name="lastModified">Unix timestamp in milliseconds. Only profiles modified after this time are returned.</param>
    /// <param name="limit">Maximum number of profiles to return (1-1000, default 1000).</param>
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
        [FromQuery] int limit = MaxLimit,
        CancellationToken cancellationToken = default
    ) => HistoryAsync(lastModified, limit, cancellationToken);

    /// <summary>
    /// Get profiles written or deleted at or after the time in the <c>Last-Modified</c> request header, cut to the
    /// whole second. The answer is that of the form with the time in the path.
    /// </summary>
    /// <param name="limit">Maximum number of profiles to return (1-1000, default 1000).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">Changes at or after the given time.</response>
    /// <response code="400">The header is missing or holds no time.</response>
    [HttpGet("history")]
    [NightscoutEndpoint("/api/v3/profile/history")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.TherapyRead)]
    [ErrorEnvelope]
    public Task<ActionResult> GetProfileHistorySinceHeader(
        [FromQuery] int limit = MaxLimit,
        CancellationToken cancellationToken = default
    ) => HistoryAsync(lastModified: null, limit, cancellationToken);

    private Task<ActionResult> HistoryAsync(long? lastModified, int limit, CancellationToken cancellationToken) =>
        CreateV3HistoryResponseAsync(
            "profile",
            lastModified,
            limit,
            (since, take) =>
                _projectionService.GetProfilesModifiedSinceAsync(since, take, cancellationToken),
            records => PushTargetReadGuard.Redact(records, HttpContext).Select(p => ToV3Document(p, p.Id)).ToList(),
            echoRequestCursorWhenEmpty: true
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

        var parameters = ParseV3QueryParameters(isSearch: false); // Apply field selection if specified
        var result = ApplyFieldSelection(new[] { ToV3Document(PushTargetReadGuard.Redact(profile, HttpContext!), profile.Id) }, parameters.Fields)
            .FirstOrDefault();

        _logger.LogDebug("Successfully returned profile with ID {Id}", id);

        // No Last-Modified and no 304: see DocumentNotModified.
        return CreateV3SuccessResponse(result!);
    }

    /// <summary>
    /// Create new profiles with V3 format and deduplication support. A single document whose identifier
    /// (<c>identifier</c>, else <c>_id</c>) names a stored profile replaces it, as a PUT does: the stores it
    /// no longer carries are deleted, and the answer is 200 with <c>isDeduplication</c>. An array replaces each
    /// stored profile its documents name in the same way, whether by the id they were served under or by the stored
    /// one, and is answered 201 with the documents as written.
    /// </summary>
    /// <param name="profileData">Profile data to create (single object or array)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The <see cref="V3CreateResponse"/> for one document; the created profiles for an array.</returns>
    /// <response code="200">The document replaced the stored profile its identifier names, or names a deleted one.</response>
    /// <response code="400">The document changes a field the client may not modify of the profile it replaces, or carries no store to write, unless it names a deleted profile.</response>
    /// <response code="422">The profile it replaces is read-only.</response>
    [HttpPost]
    [V3UploadDate]
    [Authorize]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v3/profile")]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(typeof(V3CreateResponse), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(typeof(V3ErrorResponse), 422)]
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

        foreach (var profile in profiles)
        {
            // The identifier and created_at fills read these before the service purifies the record.
            _documentProcessingService.SanitizeNamed(profile, ["_id", "created_at", "defaultProfile"]);
        }

        var mintsId = profiles is [var only] && string.IsNullOrEmpty(only.Id) && MomentOf(only) is null;

        foreach (var profile in profiles)
        {
            ProcessProfileForCreation(profile);
        }

        if (!mintsId
            && profileData.ValueKind == JsonValueKind.Object
            && profiles is [{ IsValid: not false } sent]
            && await DeduplicateAsync(profileData, sent, cancellationToken) is { } answer)
            return answer;

        var createdProfiles = await _writeService.CreateProfilesAsync(
            profiles,
            cancellationToken
        );

        if (createdProfiles is { Count: 0, Rejected: [{ Reason: var reason }, ..] })
            return CreateV3ErrorResponse(400, reason);

        _logger.LogDebug("Successfully created {Count} profiles", createdProfiles.Count());

        if (profileData.ValueKind == JsonValueKind.Array)
        {
            return StatusCode(201, createdProfiles.Rejected.Count == 0 ? createdProfiles.ToArray() : UploadEcho.InSubmittedOrder(createdProfiles));
        }

        if (createdProfiles.Count == 0)
            return NothingToWrite();

        if (createdProfiles.Invalidated is [var invalidated])
            return V3Deduplicated(invalidated.Id, srvModified: null);

        var created = createdProfiles.First();
        if (createdProfiles.SkippedDeleted > 0)
            return V3Deduplicated(created.Id, srvModified: null);

        return V3Created(nameof(GetProfileById), created.Id);
    }

    /// <summary>
    /// The answer to a create whose <paramref name="sent"/> identifier names a live profile: the PUT's refusal
    /// of a change to a field the client may not modify, else the replace a PUT makes, answered as a
    /// deduplication. Null when no live profile answers, and the create goes on.
    /// </summary>
    /// <remarks>
    /// A document its user deleted is refused by the rule in <see cref="Nocturne.API.Services.V4.ProfileDecomposer.WriteStoresAsync"/>, and the
    /// create answers that refusal as a deduplication.
    /// </remarks>
    private async Task<ActionResult?> DeduplicateAsync(JsonElement body, Profile sent, CancellationToken ct)
    {
        var id = sent.Id!;
        if (await _projectionService.GetProfileByIdAsync(id, ct) is not { } stored)
            return null;

        if (UnwrittenUpdateAnswer(
                V3Collection.Profile, body, ToV3Document(stored, stored.Id), id, replace: true, deduplication: true) is { } refused)
            return refused;

        _documentProcessingService.PurifyDocument(sent);
        if (await _writeService.UpdateProfileAsync(id, sent, ct) is not { } updated)
            return await ProfileMissingAsync(id, ct);

        if (updated.NothingToWrite)
            return NothingToWrite();

        return V3Deduplicated(stored.Id, (updated.ReadBack ?? stored).SrvModified);
    }

    /// <summary>
    /// Update a profile by ID with V3 format
    /// </summary>
    /// <param name="id">Profile ID to update</param>
    /// <param name="profile">Updated profile data</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200, "lastModified": ...}</c> on success</returns>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout refuses a PUT with no <c>date</c> or <c>created_at</c>. A profile whose
    /// <c>startDate</c> gives a time is taken, since its versions start there.
    /// </remarks>
    /// <response code="400">The body is invalid, or changes a field the client may not modify, such as <c>date</c> or <c>isValid</c>.</response>
    [HttpPut("{id}")]
    [V3UploadDate]
    [Authorize]
    [BufferRequestBody]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v3/profile/{id}")]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(200)]
    [ProducesResponseType(412)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(typeof(V3ErrorResponse), 422)]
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

        var sent = await SentBodyAsync(cancellationToken);
        var stored = await _projectionService.GetProfileByIdAsync(id, cancellationToken);
        if (stored is null && profile.IsValid == false)
            return ImmutableFieldRefusal("isValid");

        if (stored is not null
            && UnwrittenUpdateAnswer(V3Collection.Profile, sent, ToV3Document(stored, stored.Id), id, replace: true) is { } refused)
            return refused;

        if (!UploaderTimestamp.TryParse(profile.StartDate, out _) && UndatedReplaceRefusal(sent) is { } undated
            && (stored is not null || (await _projectionService.GetProfileTombstonesAsync(id, cancellationToken)).Count == 0))
            return undated;

        _documentProcessingService.PurifyDocument(profile);
        ProcessProfileForCreation(profile);

        var updatedProfile = await _writeService.UpdateProfileAsync(
            id,
            profile,
            cancellationToken
        );

        if (updatedProfile == null)
            return await ProfileMissingAsync(id, cancellationToken);

        if (updatedProfile.NothingToWrite)
            return NothingToWrite();

        _logger.LogDebug("Successfully updated profile with ID {Id}", id);

        return stored is null ? V3Created(nameof(GetProfileById), id) : V3Replaced();
    }

    /// <summary>
    /// Change the fields of a profile that the body names, and leave the rest as they are.
    /// </summary>
    /// <param name="id">Profile ID</param>
    /// <param name="patchData">The fields to set. An object or an array replaces the stored one whole.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200}</c> on success</returns>
    /// <response code="400">The body names no field, changes one the client may not modify, such as <c>date</c>, or cannot be read.</response>
    /// <response code="404">No profile is stored under the ID.</response>
    /// <response code="410">The profile was deleted.</response>
    [HttpPatch("{id}")]
    [Authorize]
    [RequireScope(Scope.TherapyReadWrite)]
    [NightscoutEndpoint("/api/v3/profile/{id}")]
    [ProducesResponseType(200)]
    [ProducesResponseType(412)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(typeof(V3ErrorResponse), 422)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> PatchProfile(
        string id,
        [FromBody] JsonElement patchData,
        CancellationToken cancellationToken = default
    )
    {
        if (EmptyBodyRefusal(patchData) is { } empty)
            return empty;

        return await RowsAsRead.WritingOverAsync<ActionResult>(async () =>
        {
            if ((await _projectionService.GetProfileByIdAsync(id, cancellationToken) ?? await ProjectedAsync(id, cancellationToken)) is not { } served)
                return await ProfileMissingAsync(id, cancellationToken);

            if (UnwrittenUpdateAnswer(V3Collection.Profile, patchData, ToV3Document(served, served.Id), id, replace: false) is { } refused)
                return refused;

            // The document as stored, since the write takes it whole.
            var profile = await _projectionService.GetStoredProfileByIdAsync(id, cancellationToken) ?? served;
            JsonMergePatch.ApplyClientPatch(profile, patchData);
            _documentProcessingService.SanitizeNamed(profile, JsonMergePatch.NamesOf(patchData));

            return await _writeService.UpdateProfileAsync(id, profile, cancellationToken) switch
            {
                null => await ProfileMissingAsync(id, cancellationToken),
                { NothingToWrite: true } => NothingToWrite(),
                _ => V3Patched(),
            };
        });
    }

    /// <summary>
    /// The document v1 serves from the schedules of a tenant that stores none, when <paramref name="id"/> is its id. A
    /// patch of it stores it, as a PUT of it does.
    /// </summary>
    private async Task<Profile?> ProjectedAsync(string id, CancellationToken ct) =>
        await _projectionService.GetProjectedProfileAsync(ct) is { } projected
        && MongoObjectId.Coerce(projected.Id) == MongoObjectId.Coerce(id)
            ? projected
            : null;

    private ActionResult NothingToWrite() =>
        CreateV3ErrorResponse(400, "Invalid request body", ProfileUpdate.NothingToWriteMessage);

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
    /// Fills what a v3 create or replace of a profile may leave out: the id, <c>created_at</c>, from <c>date</c> as in
    /// Nightscout, and the store.
    /// </summary>
    private void ProcessProfileForCreation(Profile profile)
    {
        if (string.IsNullOrEmpty(profile.Id))
        {
            profile.Id = GenerateIdentifier(profile);
        }

        // A date the write refuses (RepresentableInstant) must not be hidden by the time of the request.
        if (string.IsNullOrEmpty(profile.CreatedAt) && RepresentableInstant.Holds(profile.Date ?? 0))
        {
            if (MomentOf(profile) is { } at)
                profile.CreatedAt = IsoTimestamp.Format(at);
            else
                profile.FillCreatedAt(DateTime.UtcNow);
        }

        profile.Store ??= new Dictionary<string, ProfileData>();
    }

    /// <summary>
    /// The id of a profile posted without one, which the profile store deduplicates on. Upstream
    /// deduplicates a v3 profile on the moment it names, its <c>created_at</c> (else its <c>date</c>), so
    /// a profile naming one gets the id <see cref="MongoObjectId.Derive"/> makes of that moment and its
    /// <c>defaultProfile</c>; the name narrows upstream's rule, so two profiles of one moment that name
    /// different defaults stay two documents. One naming no moment gets a fresh id.
    /// </summary>
    private static string GenerateIdentifier(Profile profile) =>
        MomentOf(profile) is { } at
            ? MongoObjectId.Derive($"v3/profile\0{IsoTimestamp.Format(at)}\0{profile.DefaultProfile}")
            : MongoObjectId.NewObjectId();

    /// <summary>The moment a profile names: its <c>created_at</c>, else its <c>date</c>; null when it names none.</summary>
    private static DateTime? MomentOf(Profile profile) =>
        UploaderTimestamp.TryParse(profile.CreatedAt, out var createdAt)
            ? createdAt.UtcDateTime
            : profile.Date is > 0 and var mills ? RepresentableInstant.Of(mills) : null;

    /// <summary>
    /// A profile as its client sent it, keyed on its <c>identifier</c> when it has one and else on its <c>_id</c>,
    /// as Nightscout identifies a v3 document.
    /// </summary>
    private static Profile? ReadProfile(JsonElement document) =>
        NightscoutJsonBody.ReadObject<Profile>(document, (profile, identifier) => profile.Id = identifier);

    /// <summary>
    /// Parse create request from JsonElement for Profile objects
    /// </summary>
    /// <param name="jsonElement">JsonElement containing profile data (single object or array)</param>
    /// <returns>Collection of Profile objects</returns>
    private List<Profile> ParseCreateRequestFromJsonElement(JsonElement jsonElement)
    {
        try
        {
            return NightscoutJsonBody.ReadObjects(jsonElement, ReadProfile) ?? [];
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse profile data from JsonElement");
            throw new V3InvalidRequestException("Invalid request data");
        }
    }

}
