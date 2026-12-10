using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Services.SetupHub;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Controllers.V4.Identity;

/// <summary>
/// The devices step of setup. A caller can read device suggestions with their evidence, confirm a
/// device, record an insulin or tracker, answer that no insulin is used, and remove an insulin or
/// tracker that setup added. Only the owner can use these endpoints.
/// </summary>
[ApiController]
[Tags("Identity")]
[Route("api/v4/setup-hub/devices")]
[Produces("application/json")]
[Authorize]
public class SetupDevicesController(DeviceSetupService deviceSetup) : ControllerBase
{
    [HttpGet]
    [RequireScope(Scope.FullAccess)]
    [RemoteQuery]
    [ProducesResponseType(typeof(DeviceSetup), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<DeviceSetup>> GetDeviceSetup(CancellationToken ct)
    {
        return Ok(await deviceSetup.GetAsync(ct));
    }

    /// <summary>
    /// The insulin action time Nocturne uses now for insulin on board and predictions, and where it
    /// comes from: an externally managed profile, the primary insulin, the profile, or the default.
    /// </summary>
    [HttpGet("action-time")]
    [RequireScope(Scope.FullAccess)]
    [RemoteQuery]
    [ProducesResponseType(typeof(InsulinActionTime), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<InsulinActionTime>> GetInsulinActionTime(CancellationToken ct)
    {
        return Ok(await deviceSetup.ActionTimeAsync(ct));
    }

    /// <summary>Records a guessed device, or the catalogue model it was swapped for.</summary>
    [DenyDemoSubject]
    [HttpPost("confirm")]
    [RequireScope(true, Scope.FullAccess, Scope.DevicesReadWrite)]
    [RemoteCommand(Invalidates = ["GetDeviceSetup", "GetInsulinActionTime"])]
    [ProducesResponseType(typeof(DeviceSetup), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public Task<ActionResult<DeviceSetup>> ConfirmSetupDevice([FromBody] ConfirmSetupDeviceRequest request, CancellationToken ct) =>
        Write(() => deviceSetup.ConfirmDeviceAsync(request.CatalogId, request.AidAlgorithm, ct), ct);

    [DenyDemoSubject]
    [HttpPost("insulins")]
    [RequireScope(true, Scope.FullAccess, Scope.TherapyReadWrite)]
    [RemoteCommand(Invalidates = ["GetDeviceSetup", "GetInsulinActionTime"])]
    [ProducesResponseType(typeof(DeviceSetup), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public Task<ActionResult<DeviceSetup>> AddSetupInsulin([FromBody] AddSetupInsulinRequest request, CancellationToken ct) =>
        Write(() => deviceSetup.AddInsulinAsync(request.FormulationId, ct), ct);

    /// <summary>Answers the insulin question with "none", or takes that answer back.</summary>
    [DenyDemoSubject]
    [HttpPut("no-insulin")]
    [RequireScope(true, Scope.FullAccess, Scope.TherapyReadWrite)]
    [RemoteCommand(Invalidates = ["GetDeviceSetup", "GetInsulinActionTime"])]
    [ProducesResponseType(typeof(DeviceSetup), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<DeviceSetup>> SetTakesNoInsulin([FromBody] SetTakesNoInsulinRequest request, CancellationToken ct) =>
        Write(() => deviceSetup.SetTakesNoInsulinAsync(request.TakesNoInsulin, ct), ct);

    /// <summary>
    /// Creates an offered tracker with the catalogue's rated wear time, or the kind's typical one
    /// when the catalogue rates none.
    /// </summary>
    [DenyDemoSubject]
    [HttpPost("trackers")]
    [RequireScope(true, Scope.FullAccess, Scope.AlertsReadWrite)]
    [RemoteCommand(Invalidates = ["GetDeviceSetup", "GetInsulinActionTime"])]
    [ProducesResponseType(typeof(DeviceSetup), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public Task<ActionResult<DeviceSetup>> AddSetupTracker([FromBody] AddSetupTrackerRequest request, CancellationToken ct) =>
        Write(() => deviceSetup.AddTrackerAsync(request.Kind, request.Name, HttpContext.GetSubjectIdString()!, ct), ct);

    /// <summary>Takes back an insulin this item added; one that was on record before is refused.</summary>
    [DenyDemoSubject]
    [HttpDelete("insulins/{formulationId}")]
    [RequireScope(true, Scope.FullAccess, Scope.TherapyReadWrite)]
    [RemoteCommand(Invalidates = ["GetDeviceSetup", "GetInsulinActionTime"])]
    [ProducesResponseType(typeof(DeviceSetup), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<DeviceSetup>> RemoveSetupInsulin([FromRoute][MaxLength(64)] string formulationId, CancellationToken ct) =>
        Write(() => deviceSetup.RemoveInsulinAsync(formulationId, ct), ct);

    /// <summary>Deletes a tracker this item created; one the owner had before is refused.</summary>
    [DenyDemoSubject]
    [HttpDelete("trackers/{kind}")]
    [RequireScope(true, Scope.FullAccess, Scope.AlertsReadWrite)]
    [RemoteCommand(Invalidates = ["GetDeviceSetup", "GetInsulinActionTime"])]
    [ProducesResponseType(typeof(DeviceSetup), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<DeviceSetup>> RemoveSetupTracker([FromRoute] TrackerOfferKind kind, CancellationToken ct) =>
        Write(() => deviceSetup.RemoveTrackerAsync(kind, ct), ct);

    private async Task<ActionResult<DeviceSetup>> Write(Func<Task> write, CancellationToken ct)
    {
        try
        {
            await write();
        }
        catch (ArgumentException ex)
        {
            return this.BadRequestProblem(ex.Message);
        }
        catch (DeviceSetupConflictException ex)
        {
            return Problem(detail: ex.Message, statusCode: 409, title: "Conflict");
        }

        return Ok(await deviceSetup.GetAsync(ct));
    }
}

public record ConfirmSetupDeviceRequest
{
    [Required]
    [MaxLength(ColumnLengths.PatientDevice.CatalogId)]
    public string CatalogId { get; init; } = "";

    /// <summary>The AID algorithm to record on a pump; ignored for a CGM.</summary>
    [EnumDataType(typeof(AidAlgorithm))]
    public AidAlgorithm? AidAlgorithm { get; init; }
}

public record AddSetupInsulinRequest
{
    [Required]
    [MaxLength(ColumnLengths.PatientInsulin.FormulationId)]
    public string FormulationId { get; init; } = "";
}

/// <remarks>Nominal: see <see cref="SetPatientRelationshipRequest"/>.</remarks>
public record SetTakesNoInsulinRequest
{
    [JsonRequired]
    public bool TakesNoInsulin { get; init; }
}

public record AddSetupTrackerRequest
{
    [JsonRequired]
    [EnumDataType(typeof(TrackerOfferKind))]
    public TrackerOfferKind Kind { get; init; }

    /// <summary>The tracker's name, in the owner's language.</summary>
    [Required]
    [MaxLength(100)]
    public string Name { get; init; } = "";
}
