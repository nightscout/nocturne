using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.ClientDevices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.ClientDevices;

namespace Nocturne.API.Controllers.V4.ClientDevices;

/// <summary>
/// The client apps installed on a caller's devices, such as Prelude and the desktop Companion. A
/// caller can register a device, list its devices, rename a device, revoke a device and list a
/// device's active intents. The capabilities operation returns the fixed list of actions a device
/// can offer.
/// </summary>
/// <remarks>
/// Registered installs can be alert-engine actuation targets. Distinct from <c>api/v4/devices</c>,
/// the telemetry device catalog.
/// </remarks>
/// <seealso cref="IClientDeviceService"/>
[ApiController]
[Tags("Identity")]
[Route("api/v4/client-devices")]
public class ClientDevicesController : ControllerBase
{
    private readonly IClientDeviceService _deviceService;
    private readonly IAlertAcknowledgementService _acknowledgementService;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly ILogger<ClientDevicesController> _logger;

    /// <summary>Initializes a new instance of the <see cref="ClientDevicesController"/> class.</summary>
    public ClientDevicesController(
        IClientDeviceService deviceService,
        IAlertAcknowledgementService acknowledgementService,
        ITenantAccessor tenantAccessor,
        ILogger<ClientDevicesController> logger)
    {
        _deviceService = deviceService;
        _acknowledgementService = acknowledgementService;
        _tenantAccessor = tenantAccessor;
        _logger = logger;
    }

    /// <summary>
    /// Register or refresh this device. Idempotent upsert keyed on the install id — apps call it on
    /// every startup to keep their advertised capabilities and last-seen time current.
    /// </summary>
    [HttpPost]
    [Authorize]
    [DenyRemoteSession]
    [RequireScope(Scope.DeviceNotify, Scope.DeviceActuate)]
    [ProducesResponseType(typeof(ClientDeviceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ClientDeviceDto>> Register(
        [FromBody] RegisterDeviceRequest request,
        CancellationToken cancellationToken)
    {
        var subjectId = HttpContext.GetSubjectId();
        if (subjectId is null)
        {
            return Unauthorized();
        }

        var device = await _deviceService.RegisterAsync(
            subjectId.Value,
            request,
            HttpContext.GetGrantedScopes(),
            HttpContext.GetGrantId(),
            cancellationToken);

        _logger.LogDebug(
            "Subject {SubjectId} registered device {DeviceId} (install {InstallId}).",
            subjectId, device.Id, device.InstallId);

        return Ok(device);
    }

    /// <summary>
    /// The static device-action capability catalog (kinds + capabilities) that drives the rule
    /// builder's device-action authoring UI. Static metadata, so no device scope is required.
    /// </summary>
    [HttpGet("capabilities")]
    [RemoteQuery]
    [Authorize]
    [ProducesResponseType(typeof(DeviceCapabilityCatalog), StatusCodes.Status200OK)]
    public ActionResult<DeviceCapabilityCatalog> GetCapabilityCatalog()
        => Ok(DeviceCapabilities.BuildCatalog());

    /// <summary>Lists the devices registered by the current user, most-recently-seen first.</summary>
    [HttpGet]
    [RemoteQuery]
    [Authorize]
    [RequireScope(Scope.DeviceNotify, Scope.DeviceActuate)]
    [ProducesResponseType(typeof(List<ClientDeviceDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<List<ClientDeviceDto>>> GetDevices(CancellationToken cancellationToken)
    {
        var subjectId = HttpContext.GetSubjectId();
        if (subjectId is null)
        {
            return Unauthorized();
        }

        var devices = await _deviceService.GetForSubjectAsync(subjectId.Value, cancellationToken);
        return Ok(devices.ToList());
    }

    /// <summary>Rename a device you own.</summary>
    [HttpPatch("{id:guid}")]
    [RemoteCommand(Invalidates = ["GetDevices", "Services_GetConnections"])]
    [Authorize]
    [RequireScope(Scope.DeviceNotify, Scope.DeviceActuate)]
    [ProducesResponseType(typeof(ClientDeviceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ClientDeviceDto>> Rename(
        Guid id,
        [FromBody] RenameDeviceRequest request,
        CancellationToken cancellationToken)
    {
        var subjectId = HttpContext.GetSubjectId();
        if (subjectId is null)
        {
            return Unauthorized();
        }

        var updated = await _deviceService.RenameAsync(id, subjectId.Value, request.Label, cancellationToken);
        return updated is null ? NotFound() : Ok(updated);
    }

    /// <summary>
    /// Revoke (remove) a device you own. Its future registrations start fresh. Removing an alert screen, such as
    /// a TV, also ends its access. Only you, signed in, or the screen itself can do that: any other app gets 403.
    /// </summary>
    [HttpDelete("{id:guid}")]
    [RemoteCommand(Invalidates = ["GetDevices", "Services_GetConnections"])]
    [Authorize]
    [RequireScope(Scope.DeviceNotify, Scope.DeviceActuate)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Revoke(Guid id, CancellationToken cancellationToken)
    {
        var subjectId = HttpContext.GetSubjectId();
        if (subjectId is null)
        {
            return Unauthorized();
        }

        var removal = await _deviceService.DeleteAsync(
            id,
            subjectId.Value,
            HttpContext.GetGrantId(),
            isAccountHolder: !RequireInteractiveSessionAttribute.Refuses(HttpContext),
            cancellationToken);

        return removal switch
        {
            DeviceRemoval.Removed => NoContent(),
            DeviceRemoval.NotFound => NotFound(),
            _ when RequireInteractiveSessionAttribute.IsHandedOff(HttpContext) =>
                RequireInteractiveSessionAttribute.SignInRequired(HttpContext),
            _ => Forbid(),
        };
    }

    /// <summary>
    /// The actuation intents currently active for this device — the reconcile snapshot a push-mode
    /// device reads on (re)connect to start anything still active and drop anything resolved. Empty
    /// for a local-engine device or one the caller does not own. Each intent carries
    /// <see cref="DeviceActionIntent.AcknowledgesForEveryone"/> so the device labels its acknowledge
    /// action as the acknowledge endpoint will treat it. Returns 403 to an alert screen, such as a TV, that may
    /// not read alerts, which would otherwise stay quiet as if all were well.
    /// </summary>
    [HttpGet("{id:guid}/active-intents")]
    [Authorize]
    [RequireScope(Scope.DeviceNotify, Scope.DeviceActuate)]
    [ProducesResponseType(typeof(List<DeviceActionIntent>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<List<DeviceActionIntent>>> GetActiveIntents(
        Guid id,
        CancellationToken cancellationToken)
    {
        var subjectId = HttpContext.GetSubjectId();
        if (subjectId is null)
        {
            return Unauthorized();
        }

        var active = await _deviceService.GetActiveIntentsAsync(
            id, subjectId.Value, HttpContext.HasScope(Scope.AlertsRead), cancellationToken);
        if (active is null)
            return this.ForbiddenForScope(Scope.AlertsRead);

        var intents = active.ToList();
        if (intents.Count > 0)
        {
            var forEveryone = await _acknowledgementService.AcknowledgesForEveryoneAsync(
                _tenantAccessor.TenantId, HttpContext.GetAlertAcknowledgementAuthority(), cancellationToken);
            foreach (var intent in intents)
            {
                intent.AcknowledgesForEveryone = forEveryone;
            }
        }

        return Ok(intents);
    }

    /// <summary>
    /// Report that this device drew an alert on its screen, for a device that is an alert screen, such as a
    /// TV. Send it again when the device plays a sound for an alert it first showed without one. The alert's
    /// history shows it. It changes nothing about the alert.
    /// </summary>
    [HttpPost("{id:guid}/alerts/{excursionId:guid}/shown")]
    [Authorize]
    [RequireScope(Scope.DeviceNotify)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> ReportShown(
        Guid id,
        Guid excursionId,
        [FromBody] AlertShownRequest request,
        [FromServices] AlertShowingService showings,
        CancellationToken cancellationToken) =>
        HttpContext.GetSubjectId() is not { } subjectId ? Unauthorized()
        : await showings.RecordShownAsync(id, subjectId, excursionId, request.SoundPlayed, cancellationToken) ? NoContent()
        : NotFound();

    /// <summary>
    /// Report that someone hid an alert on this device, for a device that is an alert screen. Members see
    /// that the alert was seen at the device, with no person named. It does not acknowledge the alert.
    /// </summary>
    [HttpPost("{id:guid}/alerts/{excursionId:guid}/seen")]
    [Authorize]
    [RequireScope(Scope.DeviceNotify)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> ReportSeen(
        Guid id,
        Guid excursionId,
        [FromServices] AlertShowingService showings,
        CancellationToken cancellationToken) =>
        HttpContext.GetSubjectId() is not { } subjectId ? Unauthorized()
        : await showings.RecordSeenAsync(id, subjectId, excursionId, cancellationToken) ? NoContent()
        : NotFound();
}

/// <summary>What an alert screen reports after it draws an alert.</summary>
public class AlertShownRequest
{
    /// <summary>Whether the device played a sound for the alert.</summary>
    public bool SoundPlayed { get; set; }
}
