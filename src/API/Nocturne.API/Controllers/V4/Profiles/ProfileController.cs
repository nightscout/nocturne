using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Controllers.V4.Profiles;

/// <summary>
/// Therapy profiles: their settings, and their basal, carb ratio, sensitivity, and target range
/// schedules. Read the profile summary, active schedules, and profile records. Create, update, and
/// delete settings and schedules, and set the default profile. Deleting a profile by name removes
/// its settings and all of its schedules. The writes of one settings or schedule record are for an app
/// that uploads its own profile. A person changes a profile with the edit and copy actions.
/// </summary>
/// <seealso cref="ITherapySettingsRepository"/>
/// <seealso cref="IBasalScheduleRepository"/>
/// <seealso cref="ICarbRatioScheduleRepository"/>
/// <seealso cref="ISensitivityScheduleRepository"/>
/// <seealso cref="ITargetRangeScheduleRepository"/>
[ApiController]
[System.ComponentModel.DisplayName("Therapy Profiles")]
[Tags("Profiles")]
[Route("api/v4/profile")]
[Authorize]
[Produces("application/json")]
public class ProfileController : ControllerBase, IWriteScopedController
{
    /// <summary>
    /// The OAuth scope every write action on this controller requires. Therapy settings, basal,
    /// carb ratio, sensitivity and target range schedules are the therapy category — governed by
    /// <c>therapy.read</c> for reads, and gated with <c>therapy.readwrite</c> on the V1 and V3
    /// profile write endpoints. The class-level <c>[Authorize]</c> alone is satisfied by read-only
    /// credentials such as a guest-link session.
    /// </summary>
    public string WriteScope => Scope.TherapyReadWrite;

    private readonly ITherapySettingsRepository _therapyRepo;
    private readonly IBasalScheduleRepository _basalRepo;
    private readonly ICarbRatioScheduleRepository _carbRatioRepo;
    private readonly ISensitivityScheduleRepository _sensitivityRepo;
    private readonly ITargetRangeScheduleRepository _targetRangeRepo;
    private readonly IProfileProjectionService _projectionService;
    private readonly IProfileDeletionService _deletionService;
    private readonly ITempBasalRateReresolver _tempBasalRates;
    private readonly ILoopClosedLoopStamper _closedLoop;
    private readonly IRawMmolProfileDetector _rawMmol;
    private readonly IProfileMoveStamper _moves;
    private readonly IProfileOrigins _origins;
    private readonly IHandEnteredProfiles _handEntered;
    private readonly IAuditContext _audit;

    /// <summary>
    /// Initializes a new instance of <see cref="ProfileController"/>.
    /// </summary>
    /// <param name="therapyRepo">Repository for therapy settings records.</param>
    /// <param name="basalRepo">Repository for basal schedule records.</param>
    /// <param name="carbRatioRepo">Repository for carb ratio schedule records.</param>
    /// <param name="sensitivityRepo">Repository for insulin sensitivity schedule records.</param>
    /// <param name="targetRangeRepo">Repository for target glucose range schedule records.</param>
    /// <param name="projectionService">Service for reading legacy profile projections from V4 data.</param>
    /// <param name="deletionService">Service for deleting a whole named therapy profile.</param>
    /// <param name="tempBasalRates">Re-resolves the percent temp basals a written basal schedule covers.</param>
    /// <param name="closedLoop">Restamps the Loop snapshots written therapy settings govern.</param>
    /// <param name="rawMmol">Finds the schedules that still hold mmol/L values.</param>
    /// <param name="moves">Stamps the rows that depended on a moved therapy settings row.</param>
    /// <param name="origins">Decides where each profile comes from.</param>
    /// <param name="handEntered">Writes the profiles a person enters.</param>
    /// <param name="audit">Tells an app's credential from a person's session.</param>
    public ProfileController(
        ITherapySettingsRepository therapyRepo,
        IBasalScheduleRepository basalRepo,
        ICarbRatioScheduleRepository carbRatioRepo,
        ISensitivityScheduleRepository sensitivityRepo,
        ITargetRangeScheduleRepository targetRangeRepo,
        IProfileProjectionService projectionService,
        IProfileDeletionService deletionService,
        ITempBasalRateReresolver tempBasalRates,
        ILoopClosedLoopStamper closedLoop,
        IRawMmolProfileDetector rawMmol,
        IProfileMoveStamper moves,
        IProfileOrigins origins,
        IHandEnteredProfiles handEntered,
        IAuditContext audit
    )
    {
        _therapyRepo = therapyRepo;
        _basalRepo = basalRepo;
        _carbRatioRepo = carbRatioRepo;
        _sensitivityRepo = sensitivityRepo;
        _targetRangeRepo = targetRangeRepo;
        _projectionService = projectionService;
        _deletionService = deletionService;
        _tempBasalRates = tempBasalRates;
        _closedLoop = closedLoop;
        _rawMmol = rawMmol;
        _moves = moves;
        _origins = origins;
        _handEntered = handEntered;
        _audit = audit;
    }

    #region Summary

    /// <summary>
    /// Get a consolidated summary of all profile data across all profile names.
    /// Optionally provide a date range to include schedule change detection info.
    /// </summary>
    [HttpGet("summary")]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    // Never cached: UseResponseCaching keys only on host + query + Cookie, so a mutation that
    // correctly invalidates its client-side query can still have the refetch answered from a body
    // up to the cache duration old — an edited target range, the active-profile badge, or a
    // just-entered record reads as unchanged. Every per-user therapy and glucose read that a
    // caller can mutate carries this attribute for that reason.
    // Matches PredictionController.GetProfileSnapshot.
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(ProfileSummary), StatusCodes.Status200OK)]
    public async Task<ActionResult<ProfileSummary>> GetProfileSummary(
        [FromServices] IActiveProfileResolver activeProfiles,
        [FromServices] ITherapySettingsResolver settingsResolver,
        [FromServices] TimeProvider time,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        CancellationToken ct = default
    )
    {
        var therapySettings = (await _therapyRepo.GetAsync(
            null,
            null,
            null,
            null,
            1000,
            0,
            true,
            ct
        )).ToList();
        var basalSchedules = await _basalRepo.GetAsync(null, null, null, null, 1000, 0, true, ct);
        var carbRatioSchedules = await _carbRatioRepo.GetAsync(
            null,
            null,
            null,
            null,
            1000,
            0,
            true,
            ct
        );
        var sensitivitySchedules = await _sensitivityRepo.GetAsync(
            null,
            null,
            null,
            null,
            1000,
            0,
            true,
            ct
        );
        var targetRangeSchedules = await _targetRangeRepo.GetAsync(
            null,
            null,
            null,
            null,
            1000,
            0,
            true,
            ct
        );

        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var summary = new ProfileSummary
        {
            // The resolver names an implicit "Default" when nothing is stored.
            DefaultProfileName = therapySettings.Count == 0
                ? null
                : await activeProfiles.GetDefaultProfileNameAsync(now, ct),
            ActionTime = await settingsResolver.GetActionTimeAsync(now, ct: ct),
            Origins = (await _origins.ReadAllAsync(ct)).Values.OrderBy(o => o.ProfileName, StringComparer.Ordinal).ToList(),
            Standings = await _deletionService.GetStandingsAsync(ct),
            TherapySettings = PushTargetReadGuard.Redact(therapySettings, HttpContext),
            BasalSchedules = basalSchedules,
            CarbRatioSchedules = carbRatioSchedules,
            SensitivitySchedules = sensitivitySchedules,
            TargetRangeSchedules = targetRangeSchedules,
        };

        if (from.HasValue && to.HasValue)
        {
            summary.BasalChanges = ComputeChangeInfo(basalSchedules, from.Value, to.Value);
            summary.CarbRatioChanges = ComputeChangeInfo(carbRatioSchedules, from.Value, to.Value);
            summary.SensitivityChanges = ComputeChangeInfo(
                sensitivitySchedules,
                from.Value,
                to.Value
            );
            summary.TargetRangeChanges = ComputeChangeInfo(
                targetRangeSchedules,
                from.Value,
                to.Value
            );
        }

        return Ok(summary);
    }

    /// <summary>
    /// The profiles in force over [<paramref name="from"/>, <paramref name="to"/>), the longest first,
    /// each with the schedules it read then.
    /// </summary>
    [HttpGet("active-schedules")]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(List<ActiveProfileSchedules>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<List<ActiveProfileSchedules>>> GetActiveSchedules(
        [FromQuery] DateTime from,
        [FromQuery] DateTime to,
        [FromServices] IActiveProfileSchedulesService activeSchedules,
        CancellationToken ct = default
    )
    {
        if (to <= from)
            return this.BadRequestProblem("The range must end after it starts.");
        if (this.RejectDateSpan(from, to) is { } overlong)
            return overlong;

        var profiles = await activeSchedules.GetForRangeAsync(from.ToMills(), to.ToMills(), ct);
        return Ok(profiles.ToList());
    }

    /// <summary>
    /// Make the profile <see cref="ResolveProfile"/> finds for <paramref name="profileName"/> the tenant's
    /// only default profile. A profile entered by hand is refused
    /// while the default profile is an uploaded one that had an update in the last 30 days.
    /// </summary>
    /// <remarks>
    /// The row marked is the profile's version in force now. A mark in a document that starts later moves
    /// only the default from then on, while one in the document in force moves both.
    /// </remarks>
    [HttpPost("set-default/{profileName}")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetProfileSummary", "ProfileActivations_GetActivationStatus"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> SetDefaultProfile(
        string profileName,
        [FromServices] TimeProvider time,
        CancellationToken ct = default)
    {
        var all = (await _therapyRepo.GetAsync(null, null, null, null, 1000, 0, true, ct)).ToList();

        var (target, ambiguous) = ResolveProfile(all, profileName, time.GetUtcNow().UtcDateTime);

        if (ambiguous is not null)
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Ambiguous profile name",
                detail: $"'{profileName}' matches more than one profile when case is ignored: "
                    + $"{string.Join(", ", ambiguous)}. Use the exact name.");

        if (target is null)
            return NotFound();

        await _handEntered.CheckMayBecomeDefaultAsync(target.ProfileName, ct);
        if (!await _therapyRepo.SetDefaultAsync(target.Id, ct))
            return NotFound();
        await _tempBasalRates.AfterProfilesChangedAsync(ct);

        return NoContent();
    }

    /// <summary>
    /// Resolves a caller-supplied profile name against the stored records, preferring an exact
    /// match and accepting a differently-cased one only when it is unambiguous.
    /// </summary>
    /// <remarks>
    /// Profile names are stored case-sensitively, so <c>Default</c> and <c>default</c> are two
    /// profiles. A tenant ends up with both when an uploader relays one and a pump writes the
    /// other. Matching case-insensitively would silently act on whichever was written last.
    /// Requiring an exact match would turn the lenient calls this endpoint has always served into
    /// 404s. Neither is safe alone, so a case-only difference resolves when one candidate name
    /// exists and is reported when several do.
    /// </remarks>
    /// <param name="all">Therapy settings, newest first.</param>
    /// <param name="profileName">The name the caller asked for.</param>
    /// <param name="now">The time to read the profile's version at.</param>
    /// <returns>
    /// The resolved name's record in force at <paramref name="now"/>, or the candidate names when the request was
    /// ambiguous. Both are null when nothing matched.
    /// </returns>
    private static (TherapySettings? Target, IReadOnlyList<string>? Ambiguous) ResolveProfile(
        IReadOnlyList<TherapySettings> all,
        string profileName,
        DateTime now
    )
    {
        TherapySettings? InForce(string name) => ProfileVersionCache.ActiveAt(
            all.Where(ts => string.Equals(ts.ProfileName, name, StringComparison.Ordinal)).ToArray(), now);

        if (InForce(profileName) is { } exact)
            return (exact, null);

        var candidates = all
            .Select(ts => ts.ProfileName)
            .Where(n => string.Equals(n, profileName, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (candidates.Count > 1)
            return (null, candidates);

        if (candidates.Count == 0)
            return (null, null);

        return (InForce(candidates[0]), null);
    }

    /// <summary>
    /// Delete a whole named therapy profile and every schedule record belonging to it.
    /// The name is matched case-sensitively, with no lenient fallback.
    /// </summary>
    /// <remarks>
    /// The name is matched case-sensitively, with no lenient fallback: this destroys data, so
    /// <c>Default</c> must never resolve to <c>default</c>. Contrast
    /// <see cref="ResolveProfile"/>, which the non-destructive <see cref="SetDefaultProfile"/> uses.
    /// </remarks>
    [HttpDelete("by-name/{profileName}")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetProfileSummary", "ProfileActivations_GetActivationStatus"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteProfileByName(string profileName, CancellationToken ct = default)
    {
        var result = await _deletionService.DeleteByProfileNameAsync(profileName, ct);
        var shownName = ProfileDisplayName.Of(profileName);

        return result.Refusal switch
        {
            ProfileDeletionRefusal.NotFound => NotFound(),
            ProfileDeletionRefusal.OnlyProfile => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Cannot delete the only profile",
                detail: $"'{shownName}' is the only therapy profile. "
                    + "Add or sync another profile before deleting this one."),
            ProfileDeletionRefusal.DefaultProfile => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Cannot delete the default profile",
                detail: $"'{shownName}' is the default profile. "
                    + "Make another profile the default first, then delete this one."),
            ProfileDeletionRefusal.DefaultLater => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Cannot delete the next default profile",
                detail: $"'{shownName}' becomes the default profile at {result.DefaultFrom:yyyy-MM-dd HH:mm} UTC. "
                    + "Make another profile the default first, then delete this one."),
            ProfileDeletionRefusal.DefaultPlanned => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Cannot delete a planned default profile",
                detail: $"A profile upload with a later start date has '{shownName}' as its default. "
                    + $"The profile cannot be deleted before {result.DefaultUntil:yyyy-MM-dd HH:mm} UTC."),
            _ => NoContent(),
        };
    }

    #endregion

    #region Hand-Entered Profiles

    /// <summary>
    /// Change the values of a profile that was entered by hand. The change is a complete new version from now, with
    /// the settings and all schedules, so the past keeps the old values. A value left out stays as it is. A
    /// profile that an app uploaded or an import brought is refused.
    /// </summary>
    [HttpPost("edit")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetProfileSummary", "ProfileActivations_GetActivationStatus"])]
    [ProducesResponseType(typeof(TherapySettings), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TherapySettings>> EditProfile(
        [FromBody] EditProfileRequest request, CancellationToken ct = default) =>
        await _handEntered.EditAsync(
            request.ProfileName,
            new ProfileEdit(
                request.VersionId, request.GlucoseUnits, request.Basal, request.CarbRatio, request.Sensitivity,
                request.TargetRange, request.Dia),
            ct) is { } version
            ? Ok(version)
            : NotFound();

    /// <summary>
    /// Copy the current values of an uploaded or imported profile to a new profile that can be changed here.
    /// <c>makeDefault: true</c> is refused while the copied profile, or the default one, is an uploaded profile
    /// that had an update in the last 30 days.
    /// </summary>
    [HttpPost("copy")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetProfileSummary", "ProfileActivations_GetActivationStatus"])]
    [ProducesResponseType(typeof(TherapySettings), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TherapySettings>> CopyProfile(
        [FromBody] CopyProfileRequest request, CancellationToken ct = default) =>
        await _handEntered.CopyAsync(request.ProfileName, request.NewName, request.MakeDefault, ct) is { } copy
            ? Ok(copy)
            : NotFound();

    /// <summary>
    /// Refuses a write of one record when it is a person's edit: one made with a person's own session, or one that
    /// says it, or the row it changes, was entered by hand. The record writes are for an app that uploads its own
    /// profile under its own credential.
    /// </summary>
    /// <remarks>
    /// An uploaded profile is what an app doses with, so a person's change of it here would make Nocturne calculate
    /// with other values. A hand-entered one is changed as a complete version (<see cref="EditProfile"/>).
    /// </remarks>
    private void RefusePersonsEdit(V4RecordBase? written, V4RecordBase? stored)
    {
        if (IsPersonsEdit(written, stored))
            throw new ConflictRefusedException(
                "This record belongs to a therapy profile. Change a profile that was entered by hand with the edit endpoint. A profile that an app uploaded cannot be changed here.");
    }

    /// <summary><see cref="RefusePersonsEdit"/> for a write of a stored row; one that is not stored is not found.</summary>
    private void RefusePersonsEditOf(V4RecordBase? written, V4RecordBase? stored)
    {
        if (stored is not null)
            RefusePersonsEdit(written, stored);
    }

    private bool IsPersonsEdit(V4RecordBase? written, V4RecordBase? stored) =>
        _audit.GrantId() is null
        || Enum.TryParse<AuthType>(_audit.AuthType, out var credential) && SessionCredentials.IsSession(credential)
        || written?.DataSource == DataSources.ManualEntry
        || stored?.DataSource == DataSources.ManualEntry;

    #endregion

    #region Raw mmol Values

    /// <summary>
    /// Get the target range and sensitivity schedules in force now whose values look like mmol/L stored as mg/dL. For a
    /// caller who can answer: it needs the scope to write therapy settings.
    /// </summary>
    [HttpGet("raw-mmol")]
    [RequireScope(Scope.TherapyReadWrite)]
    [RemoteQuery]
    // Never cached, as GetProfileSummary: an answer must clear the list at once.
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(List<RawMmolSchedule>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<RawMmolSchedule>>> GetRawMmolSchedules(CancellationToken ct = default) =>
        Ok((await _rawMmol.DetectAsync(ct)).ToList());

    /// <summary>
    /// Record that the values of a listed schedule are right. They are not listed again.
    /// </summary>
    [HttpPost("raw-mmol/{id:guid}/confirm")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetRawMmolSchedules"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> ConfirmRawMmolSchedule(
        Guid id, [FromBody] ConfirmRawMmolRequest request, CancellationToken ct = default)
    {
        await _rawMmol.AnswerAsync(id, request.Revision, null, ct);
        return NoContent();
    }

    /// <summary>
    /// Write the values a person typed in place of those of a listed schedule, also of a profile that an app uploaded.
    /// </summary>
    [HttpPost("raw-mmol/{id:guid}/correct")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetRawMmolSchedules", "GetProfileSummary", "ProfileActivations_GetActivationStatus"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> CorrectRawMmolSchedule(
        Guid id, [FromBody] CorrectRawMmolRequest request, CancellationToken ct = default)
    {
        await _rawMmol.AnswerAsync(
            id, request.Revision, new RawMmolCorrection(request.GlucoseUnits, request.Sensitivity, request.TargetRange, request.OthersAreRight), ct);
        return NoContent();
    }

    #endregion

    #region Legacy Profile Records

    /// <summary>
    /// Get legacy Nightscout-shaped profile records projected from V4 schedule data.
    /// Intended for connector consumption where the caller needs the monolithic
    /// <see cref="Profile"/> shape (store with basal/carbratio/sens/target arrays).
    /// </summary>
    [HttpGet("records")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(PaginatedResponse<Profile>), StatusCodes.Status200OK)]
    public async Task<ActionResult<PaginatedResponse<Profile>>> GetProfileRecords(
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        CancellationToken ct = default
    )
    {
        limit = Math.Clamp(limit, 1, 1000);
        offset = Math.Max(0, offset);

        var data = (await _projectionService.GetProfilesAsync(count: limit, skip: offset, ct: ct)).ToList();
        ProfileStoreLimits.CheckRepeated(data);
        var total = (int)await _projectionService.CountProfilesAsync(ct: ct);

        return Ok(
            new PaginatedResponse<Profile>
            {
                Data = PushTargetReadGuard.Redact(data, HttpContext),
                Pagination = new(limit, offset, total),
            }
        );
    }

    #endregion

    #region Therapy Settings

    /// <summary>
    /// Get all therapy settings with optional filtering
    /// </summary>
    /// <param name="from">Start of the time range to return. Unbounded when omitted.</param>
    /// <param name="to">End of the time range to return. Unbounded when omitted.</param>
    /// <param name="limit">Maximum number of records in the page. Defaults to `100`.</param>
    /// <param name="offset">Number of records to skip before the page. Defaults to `0`.</param>
    /// <param name="sort">Order by timestamp: `timestamp_desc` or `timestamp_asc`. Any other value is a 400. Defaults to `timestamp_desc`.</param>
    /// <param name="device">Return only records from this device.</param>
    /// <param name="source">Return only records from this data source.</param>
    /// <param name="includeTotal">Count every record the filters match and return it as `pagination.total`. Defaults to `false`.</param>
    /// <param name="ct">Cancels the operation.</param>
    [HttpGet("settings")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(PaginatedResponse<TherapySettings>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PaginatedResponse<TherapySettings>>> GetTherapySettings(
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        [FromQuery] string? device = null,
        [FromQuery] string? source = null,
        [FromQuery] bool includeTotal = false,
        CancellationToken ct = default
    )
    {
        if (this.PrepareListPage(sort, ref limit, ref offset, out var descending) is { } invalid)
            return invalid;
        if (this.RejectDateSpan(from, to) is { } overlong)
            return overlong;

        var data = (await _therapyRepo.GetAsync(
            from,
            to,
            device,
            source,
            limit,
            offset,
            descending,
            ct
        )).ToList();
        var pagination = await PaginationInfo.ForPageAsync(
            limit,
            offset,
            data.Count,
            includeTotal,
            () => _therapyRepo.CountAsync(from, to, device, source, ct)
        );
        return Ok(new PaginatedResponse<TherapySettings> { Data = PushTargetReadGuard.Redact(data, HttpContext), Pagination = pagination });
    }

    /// <summary>
    /// Get therapy settings by profile name
    /// </summary>
    [HttpGet("settings/by-name/{profileName}")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(IEnumerable<TherapySettings>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<TherapySettings>>> GetTherapySettingsByName(
        string profileName,
        CancellationToken ct = default
    )
    {
        var data = await _therapyRepo.GetByProfileNameAsync(profileName, ct);
        return Ok(PushTargetReadGuard.Redact(data, HttpContext));
    }

    /// <summary>
    /// Get a therapy settings record by ID
    /// </summary>
    [HttpGet("settings/{id:guid}")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(TherapySettings), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TherapySettings>> GetTherapySettingsById(
        Guid id,
        CancellationToken ct = default
    )
    {
        var result = await _therapyRepo.GetByIdAsync(id, ct);
        return result is null ? NotFound() : Ok(PushTargetReadGuard.Redact(result, HttpContext));
    }

    /// <summary>
    /// Create a new therapy settings record
    /// <c>isDefault: true</c> makes the new record the tenant's only default; <c>false</c> leaves the current default alone.
    /// </summary>
    /// <remarks>
    /// <see cref="TherapySettings.IsDefault"/> <c>true</c> makes the new row the tenant's only default,
    /// as <see cref="SetDefaultProfile"/> does; <c>false</c> leaves the current default alone.
    /// </remarks>
    [HttpPost("settings")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(TherapySettings), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TherapySettings>> CreateTherapySettings(
        [FromBody] TherapySettings model,
        CancellationToken ct = default
    )
    {
        RefusePersonsEdit(model, null);
        ProfileStoreLimits.CheckRoomFor(await _therapyRepo.GetStoreIndexAsync(ct), model);
        var makeDefault = model.IsDefault;
        model.IsDefault = false;
        var created = await _therapyRepo.CreateAsync(model, WriteOrigin.Live, ct);
        if (makeDefault)
            created.IsDefault = await _therapyRepo.SetDefaultAsync(created.Id, ct);
        await _tempBasalRates.AfterProfilesChangedAsync(ct);
        await _closedLoop.AfterLoopSettingsWrittenAsync([created.Timestamp], ct);
        return CreatedAtAction(nameof(GetTherapySettingsById), new { id = created.Id }, created);
    }

    /// <summary>
    /// Update an existing therapy settings record
    /// <c>isDefault: true</c> makes the record the tenant's only default. <c>false</c> keeps the stored flag, so an update never demotes the default; promote another record to move it.
    /// </summary>
    /// <remarks>
    /// <see cref="TherapySettings.IsDefault"/> <c>true</c> makes the row the tenant's only default, as
    /// <see cref="SetDefaultProfile"/> does. <c>false</c> keeps the row's stored flag, so an update never
    /// demotes the default; the default moves only by promoting another row.
    /// </remarks>
    [HttpPut("settings/{id:guid}")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(TherapySettings), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TherapySettings>> UpdateTherapySettings(
        Guid id,
        [FromBody] TherapySettings model,
        CancellationToken ct = default
    )
    {
        var stored = await _therapyRepo.GetByIdAsync(id, ct);
        RefusePersonsEditOf(model, stored);
        if (stored is not null)
            ProfileStoreLimits.CheckRoomFor(await _therapyRepo.GetStoreIndexAsync(ct), model, stored);
        model.DocumentDefaultProfile = stored?.DocumentDefaultProfile;
        var move = stored is null ? null : await _moves.BeforeWriteAsync(stored, model.Timestamp, ct);
        TherapySettings updated;
        try
        {
            updated = await _therapyRepo.UpdateAsync(id, model, WriteOrigin.Live, ct);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        var gone = model.IsDefault && !await _therapyRepo.SetDefaultAsync(id, ct);
        updated.IsDefault |= model.IsDefault && !gone;
        if (move is not null)
            await _moves.AfterWriteAsync(move, updated, ct);
        await _tempBasalRates.AfterProfilesChangedAsync(ct);
        await _closedLoop.AfterLoopSettingsWrittenAsync(
            stored is null ? [updated.Timestamp] : [stored.Timestamp, updated.Timestamp], ct);
        return gone ? NotFound() : Ok(updated);
    }

    /// <summary>
    /// Delete a therapy settings record
    /// </summary>
    [HttpDelete("settings/{id:guid}")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteTherapySettings(Guid id, CancellationToken ct = default)
    {
        var stored = await _therapyRepo.GetByIdAsync(id, ct);
        RefusePersonsEditOf(null, stored);
        try
        {
            await _therapyRepo.DeleteAsync(id, WriteOrigin.Live, ct);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }

        await _tempBasalRates.AfterProfilesChangedAsync(ct);
        await _closedLoop.AfterLoopSettingsWrittenAsync(stored is null ? [] : [stored.Timestamp], ct);
        return NoContent();
    }

    #endregion

    #region Basal Schedules

    /// <summary>
    /// Get basal schedules by profile name
    /// </summary>
    [HttpGet("basal/{profileName}")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(IEnumerable<BasalSchedule>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<BasalSchedule>>> GetBasalSchedulesByName(
        string profileName,
        CancellationToken ct = default
    )
    {
        var data = await _basalRepo.GetByProfileNameAsync(profileName, ct);
        return Ok(data);
    }

    /// <summary>
    /// Get a basal schedule by ID
    /// </summary>
    [HttpGet("basal/by-id/{id:guid}")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(BasalSchedule), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BasalSchedule>> GetBasalScheduleById(
        Guid id,
        CancellationToken ct = default
    )
    {
        var result = await _basalRepo.GetByIdAsync(id, ct);
        return result is null ? NotFound() : Ok(result);
    }

    /// <summary>
    /// Create a new basal schedule
    /// </summary>
    [HttpPost("basal")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(BasalSchedule), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<BasalSchedule>> CreateBasalSchedule(
        [FromBody] BasalSchedule model,
        CancellationToken ct = default
    )
    {
        RefusePersonsEdit(model, null);
        var created = await _basalRepo.CreateAsync(model, WriteOrigin.Live, ct);
        await _tempBasalRates.AfterSchedulesWrittenAsync([(created.ProfileName, created.Timestamp)], ct);
        return CreatedAtAction(nameof(GetBasalScheduleById), new { id = created.Id }, created);
    }

    /// <summary>
    /// Update an existing basal schedule
    /// </summary>
    [HttpPut("basal/{id:guid}")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(BasalSchedule), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<BasalSchedule>> UpdateBasalSchedule(
        Guid id,
        [FromBody] BasalSchedule model,
        CancellationToken ct = default
    )
    {
        var stored = await _basalRepo.GetByIdAsync(id, ct);
        RefusePersonsEditOf(model, stored);
        BasalSchedule updated;
        try
        {
            updated = await _basalRepo.UpdateAsync(id, model, WriteOrigin.Live, ct);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }

        await _tempBasalRates.AfterSchedulesWrittenAsync(
            stored is null
                ? [(updated.ProfileName, updated.Timestamp)]
                : [(stored.ProfileName, stored.Timestamp), (updated.ProfileName, updated.Timestamp)],
            ct);
        return Ok(updated);
    }

    /// <summary>
    /// Delete a basal schedule
    /// </summary>
    [HttpDelete("basal/{id:guid}")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteBasalSchedule(Guid id, CancellationToken ct = default)
    {
        var stored = await _basalRepo.GetByIdAsync(id, ct);
        RefusePersonsEditOf(null, stored);
        try
        {
            await _basalRepo.DeleteAsync(id, WriteOrigin.Live, ct);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }

        if (stored is not null)
            await _tempBasalRates.AfterSchedulesWrittenAsync([(stored.ProfileName, stored.Timestamp)], ct);
        return NoContent();
    }

    #endregion

    #region Carb Ratio Schedules

    /// <summary>
    /// Get carb ratio schedules by profile name
    /// </summary>
    [HttpGet("carb-ratio/{profileName}")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(IEnumerable<CarbRatioSchedule>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<CarbRatioSchedule>>> GetCarbRatioSchedulesByName(
        string profileName,
        CancellationToken ct = default
    )
    {
        var data = await _carbRatioRepo.GetByProfileNameAsync(profileName, ct);
        return Ok(data);
    }

    /// <summary>
    /// Get a carb ratio schedule by ID
    /// </summary>
    [HttpGet("carb-ratio/by-id/{id:guid}")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(CarbRatioSchedule), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CarbRatioSchedule>> GetCarbRatioScheduleById(
        Guid id,
        CancellationToken ct = default
    )
    {
        var result = await _carbRatioRepo.GetByIdAsync(id, ct);
        return result is null ? NotFound() : Ok(result);
    }

    /// <summary>
    /// Create a new carb ratio schedule
    /// </summary>
    [HttpPost("carb-ratio")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(CarbRatioSchedule), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<CarbRatioSchedule>> CreateCarbRatioSchedule(
        [FromBody] CarbRatioSchedule model,
        CancellationToken ct = default
    )
    {
        RefusePersonsEdit(model, null);
        var created = await _carbRatioRepo.CreateAsync(model, WriteOrigin.Live, ct);
        return CreatedAtAction(nameof(GetCarbRatioScheduleById), new { id = created.Id }, created);
    }

    /// <summary>
    /// Update an existing carb ratio schedule
    /// </summary>
    [HttpPut("carb-ratio/{id:guid}")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(CarbRatioSchedule), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<CarbRatioSchedule>> UpdateCarbRatioSchedule(
        Guid id,
        [FromBody] CarbRatioSchedule model,
        CancellationToken ct = default
    )
    {
        RefusePersonsEditOf(model, await _carbRatioRepo.GetByIdAsync(id, ct));
        try
        {
            var updated = await _carbRatioRepo.UpdateAsync(id, model, WriteOrigin.Live, ct);
            return Ok(updated);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Delete a carb ratio schedule
    /// </summary>
    [HttpDelete("carb-ratio/{id:guid}")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteCarbRatioSchedule(Guid id, CancellationToken ct = default)
    {
        RefusePersonsEditOf(null, await _carbRatioRepo.GetByIdAsync(id, ct));
        try
        {
            await _carbRatioRepo.DeleteAsync(id, WriteOrigin.Live, ct);
            return NoContent();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    #endregion

    #region Sensitivity Schedules

    /// <summary>
    /// Get sensitivity schedules by profile name
    /// </summary>
    [HttpGet("sensitivity/{profileName}")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(IEnumerable<SensitivitySchedule>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<SensitivitySchedule>>> GetSensitivitySchedulesByName(
        string profileName,
        CancellationToken ct = default
    )
    {
        var data = await _sensitivityRepo.GetByProfileNameAsync(profileName, ct);
        return Ok(data);
    }

    /// <summary>
    /// Get a sensitivity schedule by ID
    /// </summary>
    [HttpGet("sensitivity/by-id/{id:guid}")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(SensitivitySchedule), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SensitivitySchedule>> GetSensitivityScheduleById(
        Guid id,
        CancellationToken ct = default
    )
    {
        var result = await _sensitivityRepo.GetByIdAsync(id, ct);
        return result is null ? NotFound() : Ok(result);
    }

    /// <summary>
    /// Create a new sensitivity schedule
    /// </summary>
    [HttpPost("sensitivity")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(SensitivitySchedule), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SensitivitySchedule>> CreateSensitivitySchedule(
        [FromBody] SensitivitySchedule model,
        CancellationToken ct = default
    )
    {
        RefusePersonsEdit(model, null);
        var created = await _sensitivityRepo.CreateAsync(model, WriteOrigin.Live, ct);
        return CreatedAtAction(
            nameof(GetSensitivityScheduleById),
            new { id = created.Id },
            created
        );
    }

    /// <summary>
    /// Update an existing sensitivity schedule
    /// </summary>
    [HttpPut("sensitivity/{id:guid}")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(SensitivitySchedule), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SensitivitySchedule>> UpdateSensitivitySchedule(
        Guid id,
        [FromBody] SensitivitySchedule model,
        CancellationToken ct = default
    )
    {
        RefusePersonsEditOf(model, await _sensitivityRepo.GetByIdAsync(id, ct));
        try
        {
            var updated = await _sensitivityRepo.UpdateAsync(id, model, WriteOrigin.Live, ct);
            return Ok(updated);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Delete a sensitivity schedule
    /// </summary>
    [HttpDelete("sensitivity/{id:guid}")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteSensitivitySchedule(
        Guid id,
        CancellationToken ct = default
    )
    {
        RefusePersonsEditOf(null, await _sensitivityRepo.GetByIdAsync(id, ct));
        try
        {
            await _sensitivityRepo.DeleteAsync(id, WriteOrigin.Live, ct);
            return NoContent();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    #endregion

    #region Target Range Schedules

    /// <summary>
    /// Get target range schedules by profile name
    /// </summary>
    [HttpGet("target-range/{profileName}")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(IEnumerable<TargetRangeSchedule>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<TargetRangeSchedule>>> GetTargetRangeSchedulesByName(
        string profileName,
        CancellationToken ct = default
    )
    {
        var data = await _targetRangeRepo.GetByProfileNameAsync(profileName, ct);
        return Ok(data);
    }

    /// <summary>
    /// Get a target range schedule by ID
    /// </summary>
    [HttpGet("target-range/by-id/{id:guid}")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(TargetRangeSchedule), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TargetRangeSchedule>> GetTargetRangeScheduleById(
        Guid id,
        CancellationToken ct = default
    )
    {
        var result = await _targetRangeRepo.GetByIdAsync(id, ct);
        return result is null ? NotFound() : Ok(result);
    }

    /// <summary>
    /// Create a new target range schedule
    /// </summary>
    [HttpPost("target-range")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(TargetRangeSchedule), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TargetRangeSchedule>> CreateTargetRangeSchedule(
        [FromBody] TargetRangeSchedule model,
        CancellationToken ct = default
    )
    {
        RefusePersonsEdit(model, null);
        var created = await _targetRangeRepo.CreateAsync(model, WriteOrigin.Live, ct);
        return CreatedAtAction(
            nameof(GetTargetRangeScheduleById),
            new { id = created.Id },
            created
        );
    }

    /// <summary>
    /// Update an existing target range schedule
    /// </summary>
    [HttpPut("target-range/{id:guid}")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(TargetRangeSchedule), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TargetRangeSchedule>> UpdateTargetRangeSchedule(
        Guid id,
        [FromBody] TargetRangeSchedule model,
        CancellationToken ct = default
    )
    {
        RefusePersonsEditOf(model, await _targetRangeRepo.GetByIdAsync(id, ct));
        try
        {
            var updated = await _targetRangeRepo.UpdateAsync(id, model, WriteOrigin.Live, ct);
            return Ok(updated);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Delete a target range schedule
    /// </summary>
    [HttpDelete("target-range/{id:guid}")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteTargetRangeSchedule(
        Guid id,
        CancellationToken ct = default
    )
    {
        RefusePersonsEditOf(null, await _targetRangeRepo.GetByIdAsync(id, ct));
        try
        {
            await _targetRangeRepo.DeleteAsync(id, WriteOrigin.Live, ct);
            return NoContent();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    #endregion

    /// <summary>
    /// Computes schedule change information for a given date range.
    /// </summary>
    /// <typeparam name="T">Schedule record type implementing <see cref="IV4Record"/>.</typeparam>
    /// <param name="schedules">All schedule records to evaluate.</param>
    /// <param name="from">Start of the date range (inclusive).</param>
    /// <param name="to">End of the date range (inclusive).</param>
    /// <returns>A <see cref="ScheduleChangeInfo"/> describing change activity within the range.</returns>
    private static ScheduleChangeInfo ComputeChangeInfo<T>(
        IEnumerable<T> schedules,
        DateTime from,
        DateTime to
    )
        where T : IV4Record
    {
        var inRange = schedules.Where(s => s.Timestamp >= from && s.Timestamp <= to).ToList();
        return new ScheduleChangeInfo
        {
            ChangedDuringPeriod = inRange.Count > 0,
            LastChangedAt = inRange.OrderByDescending(s => s.Timestamp).FirstOrDefault() is { } last
                ? last.Timestamp
                : null,
            ChangeCount = inRange.Count,
        };
    }
}

/// <summary>That the values of a schedule are right.</summary>
public record ConfirmRawMmolRequest
{
    /// <summary>The revision of the values that were shown.</summary>
    [JsonRequired]
    public string Revision { get; init; } = "";
}

/// <summary>The right values of a schedule: all of its sensitivities or all of its targets.</summary>
public record CorrectRawMmolRequest
{
    /// <summary>The revision of the values that were shown.</summary>
    [JsonRequired]
    public string Revision { get; init; } = "";

    /// <summary>"mg/dl" or "mmol": the units of the values.</summary>
    [JsonRequired]
    [RegularExpression("^(mg/dl|mmol)$")]
    public string GlucoseUnits { get; init; } = "";

    public List<TherapyEntryInput>? Sensitivity { get; init; }

    public List<TargetEntryInput>? TargetRange { get; init; }

    /// <summary>
    /// Whether the sensitivities left as they were are right. Without it a correction that leaves one in doubt is a 400.
    /// </summary>
    public bool OthersAreRight { get; init; }
}

/// <summary>A change of a hand-entered profile. A value left out stays as it is.</summary>
public record EditProfileRequest
{
    [JsonRequired]
    public string ProfileName { get; init; } = "";

    /// <summary>The id of the settings record the values were read with, so a change made since is not lost.</summary>
    [JsonRequired]
    public Guid VersionId { get; init; }

    /// <summary>"mg/dl" or "mmol": the units of <see cref="Sensitivity"/> and <see cref="TargetRange"/>.</summary>
    [JsonRequired]
    [RegularExpression("^(mg/dl|mmol)$")]
    public string GlucoseUnits { get; init; } = "";

    public List<TherapyEntryInput>? Basal { get; init; }

    public List<TherapyEntryInput>? CarbRatio { get; init; }

    public List<TherapyEntryInput>? Sensitivity { get; init; }

    public List<TargetEntryInput>? TargetRange { get; init; }

    /// <summary>The duration of insulin action in hours, greater than 0 and at most 48.</summary>
    public double? Dia { get; init; }
}

/// <summary>A copy of an uploaded or imported profile, which can be changed in Nocturne.</summary>
public record CopyProfileRequest
{
    [JsonRequired]
    public string ProfileName { get; init; } = "";

    /// <summary>The name of the copy, which no other profile has.</summary>
    [JsonRequired]
    public string NewName { get; init; } = "";

    /// <summary>Whether the copy becomes the default profile.</summary>
    public bool MakeDefault { get; init; }
}
