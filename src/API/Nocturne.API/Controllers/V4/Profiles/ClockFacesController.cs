using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Controllers.V4.Profiles;

/// <summary>
/// Public clock faces that show a tenant's glucose to anyone holding the link. List, read, create, update,
/// and delete faces. Read a face's glucose, and read the starter configuration for a new face.
/// </summary>
/// <remarks>
/// A face serves glucose to anyone holding its link, so creating, changing or deleting one is
/// managing a public link to the tenant and takes <see cref="Scope.SharingManage"/>, as
/// <see cref="Identity.ShareLinkController"/> does. A face belongs to the caller's own subject, so a
/// caller with none (the instance key) is refused rather than saving an ownerless face, and reads
/// an empty list and an empty starter.
/// </remarks>
/// <seealso cref="IClockFaceService"/>
[ApiController]
[Tags("Profiles")]
[Route("api/v4/clockfaces")]
public class ClockFacesController : ControllerBase
{
    /// <summary>
    /// The largest body a face is written or previewed from. A starter face serializes to about 1.5 KB and
    /// one at <see cref="ClockFaceConfig.MaxElements"/> elements with every field set to about 71 KB.
    /// </summary>
    internal const long MaxBodyBytes = 512 * 1024;

    /// <summary>
    /// The <see cref="ProblemCodeExtensions.CodeExtension"/> of a public read of a face that does not
    /// exist. A screen showing the face reads only this as the face gone: a 404 from a proxy or from
    /// tenant resolution carries no code.
    /// </summary>
    public const string FaceNotFoundCode = "clock_face_not_found";

    /// <summary>
    /// Carries the random id a page made for its screen, which only tells two screens on one link apart.
    /// A header, as request logs and traces record a query, and read by hand rather than bound, as the
    /// remote function generator takes no header and an id that does not parse must not cost the clock
    /// its reading.
    /// </summary>
    public const string ScreenHeader = "X-Clock-Screen";

    /// <summary>The 404 a public read of a face answers when no face has the id.</summary>
    internal static ObjectResult FaceNotFound(ControllerBase controller) =>
        controller.ProblemWithCode(
            FaceNotFoundCode, "No clock face has this id.", StatusCodes.Status404NotFound, "Not Found");

    private readonly IClockFaceService _clockFaceService;
    private readonly ISensorGlucoseRepository _sensorGlucoseRepository;
    private readonly ICanonicalGlucoseService _canonicalGlucose;
    private readonly ITenantMemberService _members;
    private readonly ITenantAccessor _tenant;
    private readonly IGlucoseStatusClassifier _statusClassifier;
    private readonly IAlertRepository _alertRepository;
    private readonly ICategoryReadContext _categoryReadContext;
    private readonly TimeProvider _time;
    private readonly ILogger<ClockFacesController> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="ClockFacesController"/>.
    /// </summary>
    /// <param name="clockFaceService">Service for clock face storage and retrieval.</param>
    /// <param name="sensorGlucoseRepository">Repository for the glucose readings a public clock displays.</param>
    /// <param name="canonicalGlucose">Reads the stream behind the newest reading, for its change.</param>
    /// <param name="members">Reads what a face's owner may give, which bounds what the face serves.</param>
    /// <param name="tenant">The host's tenant.</param>
    /// <param name="statusClassifier">Classifies the newest reading, as the summary does.</param>
    /// <param name="alertRepository">Reads the tenant's threshold rules, for a face that reads <c>alerts.read</c> and whose owner may still give it.</param>
    /// <param name="categoryReadContext">Says whether the read is a public share, which classifies against the defaults.</param>
    /// <param name="timeProvider">The clock the classifier measures staleness against.</param>
    /// <param name="logger">Logger instance.</param>
    public ClockFacesController(
        IClockFaceService clockFaceService,
        ISensorGlucoseRepository sensorGlucoseRepository,
        ICanonicalGlucoseService canonicalGlucose,
        ITenantMemberService members,
        ITenantAccessor tenant,
        IGlucoseStatusClassifier statusClassifier,
        IAlertRepository alertRepository,
        ICategoryReadContext categoryReadContext,
        TimeProvider timeProvider,
        ILogger<ClockFacesController> logger)
    {
        _clockFaceService = clockFaceService;
        _sensorGlucoseRepository = sensorGlucoseRepository;
        _canonicalGlucose = canonicalGlucose;
        _members = members;
        _tenant = tenant;
        _statusClassifier = statusClassifier;
        _alertRepository = alertRepository;
        _categoryReadContext = categoryReadContext;
        _time = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Get a clock face configuration by ID (public, no authentication required)
    /// </summary>
    /// <param name="id">Clock face UUID</param>
    /// <returns>Clock face configuration</returns>
    [HttpGet("{id:guid}")]
    [RemoteQuery]
    [AllowAnonymous]
    [ProducesResponseType(typeof(ClockFacePublicDto), 200)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<ClockFacePublicDto>> GetById([CredentialRouteValue] Guid id)
    {
        var clockFace = await _clockFaceService.GetByIdAsync(id, HttpContext.RequestAborted);

        if (clockFace == null)
        {
            return FaceNotFound(this);
        }

        return Ok(new ClockFacePublicDto
        {
            Id = clockFace.Id,
            Config = clockFace.Config
        });
    }

    /// <summary>
    /// Get the latest glucose readings a public clock face displays (public, no authentication required).
    /// The clock id acts as the credential. Only sensor glucose is returned, whatever the tenant's anonymous-read setting.
    /// </summary>
    /// <remarks>
    /// The clock UUID is the capability: a caller must hold a valid clock id for the host-resolved
    /// tenant to get any data, and tenant-isolation RLS scopes the read to that tenant. This endpoint
    /// only ever reads sensor glucose — never treatments, device status, or any other category — so a
    /// clock link grants exactly what the clock shows and nothing more. It is deliberately independent
    /// of the tenant's global anonymous-read setting. It reads as the face's owner may give
    /// (<see cref="ClockFaceOwnerScopes"/>): no readings once the owner may not give
    /// <see cref="ClockFaceReadScopes.Base"/>, and only the last 24 hours when the owner is clamped.
    /// The poll is also the face's heartbeat (<see cref="IClockFaceService.RecordHeartbeatAsync"/>),
    /// written beside the read so it adds no wait to it.
    /// </remarks>
    /// <param name="id">Clock face UUID</param>
    /// <param name="visible">Whether the polling page is showing on its screen. Only the face's public view
    /// sends it, so an omitted value records no heartbeat.</param>
    /// <returns>The current sensor glucose reading (the newest, or the primary CGM's while it sends) with its change, no reading when there is none, or 404 if the clock does not exist.</returns>
    [HttpGet("{id:guid}/glucose")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(ClockGlucoseDto[]), 200)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<ClockGlucoseDto[]>> GetGlucose([CredentialRouteValue] Guid id, [FromQuery] bool? visible = null)
    {
        var clockFace = await _clockFaceService.GetByIdAsync(id, HttpContext.RequestAborted);

        if (clockFace == null)
        {
            return FaceNotFound(this);
        }

        var heartbeat = visible is { } shown
            ? _clockFaceService.RecordHeartbeatAsync(clockFace, ScreenId(), shown, HttpContext.RequestAborted)
            : Task.CompletedTask;
        try
        {
            return Ok(await ReadGlucoseAsync(clockFace));
        }
        finally
        {
            await heartbeat;
        }
    }

    private Guid? ScreenId() =>
        Guid.TryParse(Request.Headers[ScreenHeader], out var screen) ? screen : null;

    private async Task<ClockGlucoseDto[]> ReadGlucoseAsync(ClockFace clockFace)
    {
        var held = await HttpContext.ReadAsOwnerAsync(_members, _tenant.TenantId, clockFace, HttpContext.RequestAborted);
        if (!Scope.Satisfies(held, ClockFaceReadScopes.Base.Scope))
        {
            return [];
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var newest = await _canonicalGlucose.GetPrimaryAsync(now, HttpContext.RequestAborted)
            ?? (await _sensorGlucoseRepository.GetAsync(
            from: null, to: DeviceClockSkew.LatestCredible(now),
            device: null, source: null,
            limit: 1, offset: 0, descending: true, ct: HttpContext.RequestAborted,
            streams: GlucoseStreams.Canonical)).FirstOrDefault();

        if (newest is null)
        {
            return [];
        }

        var mayReadAlertRules = Scope.Satisfies(ClockFaceReadScopes.Served(clockFace.Config, held), Scope.AlertsRead);
        var status = await _statusClassifier.ClassifyForReaderAsync(
            _alertRepository, _categoryReadContext, mayReadAlertRules, newest.Mgdl, newest.Timestamp,
            _time.GetUtcNow().UtcDateTime, _logger, HttpContext.RequestAborted);

        return
        [
            new ClockGlucoseDto
            {
                Mills = newest.Mills,
                ServerMills = _time.GetUtcNow().ToUnixTimeMilliseconds(),
                Mgdl = newest.Mgdl,
                Direction = newest.Direction?.ToString(),
                Delta = await CurrentGlucoseChange.ForAsync(
                    newest, _canonicalGlucose, _logger, HttpContext.RequestAborted),
                DataSource = newest.DataSource,
                Status = status,
                OutsideSensorRange = newest.OutsideSensorRange,
            },
        ];
    }

    /// <summary>
    /// List all clock faces for the current user
    /// </summary>
    /// <remarks>
    /// A session lists the faces, and so does an app the person approved to read glucose, as the desktop app
    /// does to show one. Another token does not.
    /// </remarks>
    /// <returns>List of clock faces</returns>
    [HttpGet]
    [RemoteQuery]
    [Authorize]
    [ProducesResponseType(typeof(ClockFaceListItem[]), 200)]
    [ProducesResponseType(403)]
    public async Task<ActionResult<ClockFaceListItem[]>> List()
    {
        if (HttpContext.GetSubjectIdString() is not { } userId)
        {
            return Ok(Array.Empty<ClockFaceListItem>());
        }

        if (!MayListFaces())
            return Forbid();

        var clockFaces = await _clockFaceService.GetByUserAsync(userId, HttpContext.RequestAborted);

        return Ok(clockFaces.ToArray());
    }

    private bool MayListFaces() => HttpContext.GetAuthContext() switch
    {
        { AuthType: AuthType.PlatformAccess } => true,
        { AuthType: AuthType.OAuthAccessToken, ClientId: not null } => HttpContext.HasScope(Scope.GlucoseRead),
        { AuthType: var authType } => SessionCredentials.IsSession(authType),
        null => false,
    };

    /// <summary>
    /// The layout a new face starts from, with the current user's units and time format
    /// </summary>
    /// <returns>Starter clock face configuration</returns>
    [HttpGet("starter")]
    [RemoteQuery]
    [Authorize]
    [ProducesResponseType(typeof(ClockFaceConfig), 200)]
    public async Task<ActionResult<ClockFaceConfig>> GetStarter()
    {
        if (HttpContext.GetSubjectIdString() is not { } userId)
        {
            return Ok(new ClockFaceConfig());
        }

        return Ok(await _clockFaceService.GetStarterConfigAsync(userId, HttpContext.RequestAborted));
    }

    /// <summary>
    /// Create a new clock face
    /// </summary>
    /// <param name="request">Clock face creation request</param>
    /// <returns>Created clock face</returns>
    [HttpPost]
    [RemoteCommand(Invalidates = ["List"])]
    [RequestSizeLimit(MaxBodyBytes)]
    [Authorize]
    [RequireScope(Scope.SharingManage)]
    [RequireInteractiveSession]
    [ProducesResponseType(typeof(ClockFace), 201)]
    [ScopeDecidedBy(typeof(ClockFacesController), nameof(ReadsWithoutScope))]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(403)]
    public async Task<ActionResult<ClockFace>> Create([FromBody] CreateClockFaceRequest request)
    {
        if (HttpContext.GetSubjectIdString() is not { } userId)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return this.BadRequestProblem("Name is required");
        }

        if (request.Config?.ValidateForSave() is { } configError)
        {
            return this.BadRequestProblem(configError);
        }

        if (ReadsWithoutScope(request.Config) is { } refused)
        {
            return refused;
        }

        var clockFace = await _clockFaceService.CreateAsync(userId, request, HttpContext.RequestAborted);

        return CreatedAtAction(nameof(GetById), new { id = clockFace.Id }, clockFace);
    }

    /// <summary>
    /// Update an existing clock face (owner only)
    /// </summary>
    /// <param name="id">Clock face UUID</param>
    /// <param name="request">Update request</param>
    /// <returns>Updated clock face</returns>
    [HttpPut("{id:guid}")]
    [RemoteCommand(Invalidates = ["List", "GetById"])]
    [RequestSizeLimit(MaxBodyBytes)]
    [Authorize]
    [RequireScope(Scope.SharingManage)]
    [ScopeDecidedBy(typeof(ClockFacesController), nameof(ReadsWithoutScope))]
    [ProducesResponseType(typeof(ClockFace), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<ClockFace>> Update([CredentialRouteValue] Guid id, [FromBody] UpdateClockFaceRequest request)
    {
        if (HttpContext.GetSubjectIdString() is not { } userId)
        {
            return Unauthorized();
        }

        if (request.Config?.ValidateForSave() is { } configError)
        {
            return this.BadRequestProblem(configError);
        }

        // Owner first, so a refusal never tells a caller which parts another member's face has.
        var existing = await _clockFaceService.GetByIdAsync(id, HttpContext.RequestAborted);
        if (existing is null || existing.UserId != userId)
        {
            return NotFound();
        }

        if (ReadsWithoutScope(request.Config, existing.Config) is { } refused)
        {
            return refused;
        }

        var clockFace = await _clockFaceService.UpdateAsync(id, userId, request, HttpContext.RequestAborted);

        if (clockFace == null)
        {
            return NotFound();
        }

        return Ok(clockFace);
    }

    /// <summary>
    /// Refuses a face that adds a part its caller may not give, as <see cref="ClockFaceReadScopes"/>
    /// names them: the face hands that part to anyone holding its link, so it is bounded by what the
    /// caller may give (<see cref="HttpContextExtensions.CallerGrantCeiling"/>), not by what a team lets
    /// them read. Keeping a part the face already had is not adding it, and the face stops serving a
    /// part once its owner loses the scope.
    /// </summary>
    private ObjectResult? ReadsWithoutScope(ClockFaceConfig? config, ClockFaceConfig? before = null) =>
        ClockFaceReadScopes.MissingFor(config, before, HttpContext.ClockFaceGivableScopes()) is { } missing
            ? this.ForbiddenForScope(missing)
            : null;

    /// <summary>
    /// Delete a clock face (owner only)
    /// </summary>
    /// <param name="id">Clock face UUID</param>
    /// <returns>Success status</returns>
    [HttpDelete("{id:guid}")]
    [RemoteCommand(Invalidates = ["List"])]
    [Authorize]
    [RequireScope(Scope.SharingManage)]
    [ProducesResponseType(204)]
    [ProducesResponseType(401)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult> Delete([CredentialRouteValue] Guid id)
    {
        if (HttpContext.GetSubjectIdString() is not { } userId)
        {
            return Unauthorized();
        }

        var deleted = await _clockFaceService.DeleteAsync(id, userId, HttpContext.RequestAborted);

        if (!deleted)
        {
            return NotFound();
        }

        return NoContent();
    }
}
