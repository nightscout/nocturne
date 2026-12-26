using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Controllers.V4.Health;

/// <summary>
/// The patient record: diabetes type, diagnosis date, date of birth, sex and name, with the time
/// zone, the devices and the insulins of the person. This is identifying health data. Callers can
/// read and change each part.
/// </summary>
/// <remarks>
/// Three resource types are exposed under <c>/api/v4/patient-record</c>:
/// <list type="bullet">
///   <item><description><b>Records</b> — top-level patient health record via <see cref="IPatientRecordRepository"/>.</description></item>
///   <item><description><b>Devices</b> — devices (pumps, CGMs) linked to the patient record via <see cref="IPatientDeviceRepository"/>.</description></item>
///   <item><description><b>Insulins</b> — insulin types configured for the patient via the insulin catalog and patient insulin repository.</description></item>
/// </list>
///
/// Write actions span two data categories, so each carries its own <see cref="RequireScopeAttribute"/>
/// rather than one controller-wide declaration: the patient record and its insulin configuration
/// (DIA, peak, curve — the inputs to the IOB calculation) are therapy settings, while the patient
/// device registry is the devices category. The class-level <c>[Authorize]</c> alone is satisfied by
/// read-only credentials such as a guest-link session.
/// </remarks>
/// <seealso cref="IPatientRecordRepository"/>
/// <seealso cref="IPatientDeviceRepository"/>
[ApiController]
[Tags("Health")]
[Route("api/v4/patient-record")]
[Authorize]
[Produces("application/json")]
public class PatientRecordController : ControllerBase
{
    private readonly IPatientRecordRepository _recordRepo;
    private readonly IPatientDeviceRepository _deviceRepo;
    private readonly IPrimaryCgm _primaryCgm;
    private readonly IPatientInsulinRepository _insulinRepo;
    private readonly IDeviceService _deviceService;
    private readonly ISensorGlucoseRepository _sensorGlucoseRepo;
    private readonly IDeviceReattributionService _reattribution;
    private readonly ISensorSessionInferenceRunner _sessionInference;
    private readonly IDeviceTrackerProvisioner _trackerProvisioner;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly ITenantCache _tenantCache;
    private readonly ILogger<PatientRecordController> _logger;

    public PatientRecordController(
        IPatientRecordRepository recordRepo,
        IPatientDeviceRepository deviceRepo,
        IPrimaryCgm primaryCgm,
        IPatientInsulinRepository insulinRepo,
        IDeviceService deviceService,
        ISensorGlucoseRepository sensorGlucoseRepo,
        IDeviceReattributionService reattribution,
        ISensorSessionInferenceRunner sessionInference,
        IDeviceTrackerProvisioner trackerProvisioner,
        ITenantAccessor tenantAccessor,
        ITenantCache tenantCache,
        ILogger<PatientRecordController> logger)
    {
        _recordRepo = recordRepo;
        _deviceRepo = deviceRepo;
        _primaryCgm = primaryCgm;
        _insulinRepo = insulinRepo;
        _deviceService = deviceService;
        _sensorGlucoseRepo = sensorGlucoseRepo;
        _reattribution = reattribution;
        _sessionInference = sessionInference;
        _trackerProvisioner = trackerProvisioner;
        _tenantAccessor = tenantAccessor;
        _tenantCache = tenantCache;
        _logger = logger;
    }

    /// <summary>Window scanned for "discovered sources" — distinct unattributed streams seen recently.</summary>
    private static readonly TimeSpan DiscoveredSourceWindow = TimeSpan.FromDays(30);

    #region Patient Record

    /// <summary>
    /// Get or create the patient record
    /// </summary>
    [HttpGet]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(PatientRecord), StatusCodes.Status200OK)]
    public async Task<ActionResult<PatientRecord>> GetPatientRecord(CancellationToken cancellationToken = default)
    {
        var record = await _recordRepo.GetOrCreateAsync(cancellationToken);
        return Ok(record);
    }

    /// <summary>
    /// Update the patient record
    /// </summary>
    [HttpPut]
    [RequireScope(Scope.TherapyReadWrite)]
    [RemoteForm(Invalidates = ["GetPatientRecord", "TenantSettings_GetPatientRelationship"])]
    [ProducesResponseType(typeof(PatientRecord), StatusCodes.Status200OK)]
    public async Task<ActionResult<PatientRecord>> UpdatePatientRecord(
        [FromBody] PatientRecord model,
        CancellationToken cancellationToken = default)
    {
        var updated = await _recordRepo.UpdateAsync(model, WriteOrigin.Live, cancellationToken);
        return Ok(updated);
    }

    /// <summary>
    /// The carbs absorbed per hour the tenant set outside the therapy profile. COB uses it when the
    /// active profile sets no rate; a synced profile never carries it.
    /// </summary>
    [HttpGet("carb-absorption-rate")]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(CarbAbsorptionRateSetting), StatusCodes.Status200OK)]
    public async Task<ActionResult<CarbAbsorptionRateSetting>> GetCarbAbsorptionRate(CancellationToken cancellationToken = default) =>
        Ok(new CarbAbsorptionRateSetting { GramsPerHour = await _recordRepo.GetCarbAbsorptionRateAsync(cancellationToken) });

    /// <summary>Sets the carbs absorbed per hour, or clears it with null.</summary>
    [HttpPut("carb-absorption-rate")]
    [RequireScope(Scope.TherapyReadWrite)]
    [RemoteCommand(Invalidates = ["GetCarbAbsorptionRate", "SetupHub_GetSetupHub"])]
    [ProducesResponseType(typeof(CarbAbsorptionRateSetting), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<CarbAbsorptionRateSetting>> SetCarbAbsorptionRate(
        [FromBody] CarbAbsorptionRateSetting request,
        CancellationToken cancellationToken = default)
    {
        await _recordRepo.SetCarbAbsorptionRateAsync(request.GramsPerHour, cancellationToken);
        return Ok(request);
    }

    /// <summary>
    /// The population whose consensus targets the person's review, flags and band edges are judged against (the
    /// default group when the person chose none, never inferred from age or diabetes type), with the groups they may
    /// choose. Report data, so a report reader may read it as well as a therapy reader.
    /// </summary>
    [HttpGet("target-group")]
    [RequireScope(Scope.TherapyRead, Scope.ReportsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(TargetGroupState), StatusCodes.Status200OK)]
    public async Task<ActionResult<TargetGroupState>> GetTargetGroup(CancellationToken cancellationToken = default) =>
        Ok(await TargetGroupStateAsync(cancellationToken));

    /// <summary>
    /// Sets the target group, or clears it with null so the person is judged as the default group. The statistics
    /// reads judged against the group are refreshed with it.
    /// </summary>
    [HttpPut("target-group")]
    [RequireScope(Scope.TherapyReadWrite)]
    [RemoteCommand(
        Invalidates = [
            "GetTargetGroup",
            "Statistics_GetRangeAnalytics",
            "Statistics_GetMultiPeriodStatistics",
        ]
    )]
    [ProducesResponseType(typeof(TargetGroupState), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TargetGroupState>> SetTargetGroup(
        [FromBody] TargetGroupSetting request,
        CancellationToken cancellationToken = default)
    {
        await _recordRepo.SetTargetGroupAsync(request.Group, cancellationToken);
        await _tenantCache.RemoveFamilyAsync(TenantCacheFamily.Statistics, cancellationToken);
        return Ok(await TargetGroupStateAsync(cancellationToken));
    }

    private async Task<TargetGroupState> TargetGroupStateAsync(CancellationToken cancellationToken) => new()
    {
        Group = await _recordRepo.GetTargetPopulationAsync(cancellationToken),
        Default = TargetGroups.Default,
        Choices = [.. TargetGroups.Choices.Select(group => new TargetGroupChoice(group, ClinicalTargets.ForPopulation(group)))],
    };

    #endregion

    #region Devices

    /// <summary>
    /// Get all patient devices
    /// </summary>
    [HttpGet("devices")]
    [RequireScope(Scope.DevicesRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(IEnumerable<PatientDevice>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<PatientDevice>>> GetDevices(CancellationToken cancellationToken = default)
    {
        var devices = await _deviceRepo.GetAllAsync(cancellationToken);
        return Ok(devices);
    }

    /// <summary>
    /// Lists distinct <c>(DataSource, Device)</c> combinations seen in recent unattributed readings —
    /// candidate streams the user can register as devices from the settings UI.
    /// </summary>
    [HttpGet("devices/discovered-sources")]
    [RequireScope(Scope.DevicesRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(IReadOnlyList<DiscoveredSource>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<DiscoveredSource>>> GetDiscoveredSources(CancellationToken cancellationToken = default)
    {
        var since = DateTime.UtcNow - DiscoveredSourceWindow;
        var sources = await _sensorGlucoseRepo.GetDiscoveredSourcesAsync(since, cancellationToken);
        return Ok(sources);
    }

    /// <summary>
    /// Get the CGM named the primary, what it is doing now, and the CGMs in use that can be named
    /// </summary>
    [HttpGet("devices/primary-cgm")]
    [RequireScope(Scope.DevicesRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(PrimaryCgmStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<PrimaryCgmStatus>> GetPrimaryCgm(CancellationToken cancellationToken = default) =>
        Ok(await _primaryCgm.GetStatusAsync(cancellationToken));

    /// <summary>
    /// Name a CGM in use the primary, in place of any other
    /// </summary>
    /// <remarks>
    /// While it sends, alerts and the current glucose on Nocturne's own screens read it, even when another CGM has a newer
    /// reading. It moves before every other CGM in the priority order, so charts and statistics read it too, past days
    /// included.
    /// </remarks>
    [HttpPut("devices/primary-cgm")]
    [RequireScope(Scope.DevicesReadWrite)]
    [RemoteCommand(Invalidates = ["GetDevices", "GetPrimaryCgm"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> SetPrimaryCgm(
        [FromBody] SetPrimaryCgmRequest request, CancellationToken cancellationToken = default) =>
        await _primaryCgm.NameAsync(request.PatientDeviceId, WriteOrigin.Live, cancellationToken)
            ? NoContent()
            : this.BadRequestProblem("Only a CGM that is in use can be the primary.");

    /// <summary>
    /// Name no CGM the primary. The priority order stays as it is.
    /// </summary>
    [HttpDelete("devices/primary-cgm")]
    [RequireScope(Scope.DevicesReadWrite)]
    [RemoteCommand(Invalidates = ["GetPrimaryCgm"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult> ClearPrimaryCgm(CancellationToken cancellationToken = default)
    {
        await _primaryCgm.NameAsync(null, WriteOrigin.Live, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Create a new patient device
    /// </summary>
    [HttpPost("devices")]
    [RequireScope(Scope.DevicesReadWrite)]
    [RemoteForm(Invalidates = ["GetDevices", "GetDiscoveredSources", "GetPrimaryCgm"])]
    [ProducesResponseType(typeof(PatientDevice), StatusCodes.Status201Created)]
    public async Task<ActionResult<PatientDevice>> CreateDevice(
        [FromBody] PatientDevice model,
        CancellationToken cancellationToken = default)
    {
        await ResolveDeviceIdAsync(model, cancellationToken);
        var created = await _deviceRepo.CreateAsync(model, WriteOrigin.Live, cancellationToken);
        await _primaryCgm.KeepFirstAsync(WriteOrigin.Live, cancellationToken);
        // Back-stamp existing unattributed records this device now explains.
        await _reattribution.ReattributeForDeviceAsync(created, cancellationToken);
        if (created.DeviceCategory == DeviceCategory.CGM)
            await InferSensorSessionHistoryAsync(created, cancellationToken);
        if (HttpContext.GetSubjectIdString() is { } userId)
            await _trackerProvisioner.ProvisionAsync(created, userId, cancellationToken);
        return CreatedAtAction(nameof(GetDevices), created);
    }

    /// <summary>
    /// Update a patient device
    /// </summary>
    [HttpPut("devices/{id:guid}")]
    [RequireScope(Scope.DevicesReadWrite)]
    [RemoteForm(Invalidates = ["GetDevices", "GetPrimaryCgm"])]
    [ProducesResponseType(typeof(PatientDevice), StatusCodes.Status200OK)]
    public async Task<ActionResult<PatientDevice>> UpdateDevice(
        Guid id,
        [FromBody] PatientDevice model,
        CancellationToken cancellationToken = default)
    {
        await ResolveDeviceIdAsync(model, cancellationToken);
        var previous = await _deviceRepo.GetByIdAsync(id, cancellationToken);
        var updated = await _deviceRepo.UpdateAsync(id, model, WriteOrigin.Live, cancellationToken);
        if (await _primaryCgm.KeepFirstAsync(WriteOrigin.Live, cancellationToken) is { } moved && moved.Id == id)
            updated = moved;
        if (previous is not null && ChangesWhatItExplains(previous, updated))
        {
            await _reattribution.ReattributeForDeviceAsync(updated, cancellationToken);
            if (previous?.DeviceCategory == DeviceCategory.CGM || updated.DeviceCategory == DeviceCategory.CGM)
                await InferSensorSessionHistoryAsync(updated, cancellationToken);
        }
        return Ok(updated);
    }

    /// <summary>
    /// Delete a patient device
    /// </summary>
    [HttpDelete("devices/{id:guid}")]
    [RequireScope(Scope.DevicesReadWrite)]
    [RemoteCommand(Invalidates = ["GetDevices", "GetPrimaryCgm"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult> DeleteDevice(Guid id, CancellationToken cancellationToken = default)
    {
        if (await _deviceRepo.GetByIdAsync(id, cancellationToken) is { DeviceCategory: DeviceCategory.CGM } cgm)
            await RunSensorSessionInferenceAsync(cgm, (inference, token) => inference.ForgetDeviceAsync(cgm, token), cancellationToken);
        await _deviceRepo.DeleteAsync(id, WriteOrigin.Live, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Reassigns device priority in a single batch. Drag-to-reorder in the UI sends the full ordered
    /// list; each entry's position becomes its <see cref="PatientDevice.Rank"/>. One round trip instead
    /// of one PUT per device. The CGM named the primary stays before every other CGM.
    /// An imperative command (no HTML form), mirroring the delete/restore surface.
    /// </summary>
    [HttpPost("devices/reorder")]
    [RequireScope(Scope.DevicesReadWrite)]
    [RemoteCommand(Invalidates = ["GetDevices", "GetPrimaryCgm"])]
    [ProducesResponseType(typeof(IEnumerable<PatientDevice>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IEnumerable<PatientDevice>>> ReorderDevices(
        [FromBody] IReadOnlyList<DeviceRankAssignment> ranks,
        CancellationToken cancellationToken = default)
    {
        if (await this.ValidateEachAsync(ranks, "Device rank", cancellationToken) is { } rejected)
            return rejected;

        var changed = await _deviceRepo.ReorderAsync(
            ranks.Select(r => (r.Id, r.Rank)).ToList(), WriteOrigin.Live, cancellationToken);
        if (await _primaryCgm.KeepFirstAsync(WriteOrigin.Live, cancellationToken) is { } moved)
            changed = [.. changed.Where(d => d.Id != moved.Id), moved];
        return Ok(changed);
    }

    /// <summary>
    /// Whether an edit changes which records the device explains, so its attribution and sensor
    /// session history are worth redoing. A rename, a note or a reorder is not.
    /// </summary>
    private static bool ChangesWhatItExplains(PatientDevice previous, PatientDevice updated) =>
        previous.DeviceCategory != updated.DeviceCategory
        || previous.CatalogId != updated.CatalogId
        || previous.StartDate != updated.StartDate
        || previous.EndDate != updated.EndDate
        || previous.Manufacturer != updated.Manufacturer
        || previous.SerialNumber != updated.SerialNumber;

    /// <summary>
    /// Gives a registered or edited CGM its sensor session history
    /// (<see cref="ISensorSessionInferenceService.InferHistoryAsync"/>). The device is already saved,
    /// so a failure here is logged rather than failing the request.
    /// </summary>
    private Task InferSensorSessionHistoryAsync(PatientDevice device, CancellationToken ct)
        => RunSensorSessionInferenceAsync(device, (inference, token) => inference.InferHistoryAsync(device, token), ct);

    private async Task RunSensorSessionInferenceAsync(
        PatientDevice device, Func<ISensorSessionInferenceService, CancellationToken, Task> work, CancellationToken ct)
    {
        if (_tenantAccessor.Context is not { } tenant)
            return;

        try
        {
            await _sessionInference.RunAsync(tenant, work, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Sensor session inference failed for device {DeviceId}", device.Id);
        }
    }

    private async Task ResolveDeviceIdAsync(PatientDevice model, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(model.SerialNumber))
        {
            model.DeviceId = await _deviceService.ResolveAsync(
                model.DeviceCategory,
                model.Manufacturer + " " + model.Model,
                model.SerialNumber,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ct);
        }
    }

    #endregion

    #region Insulins

    /// <summary>
    /// Get all patient insulins
    /// </summary>
    [HttpGet("insulins")]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(IEnumerable<PatientInsulin>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<PatientInsulin>>> GetInsulins(CancellationToken cancellationToken = default)
    {
        var insulins = await _insulinRepo.GetAllAsync(cancellationToken);
        return Ok(insulins);
    }

    /// <summary>
    /// Create a new patient insulin. It is primary when sent as primary, or when it is current, has an
    /// action time and no current primary insulin shares its role.
    /// </summary>
    [HttpPost("insulins")]
    [RequireScope(Scope.TherapyReadWrite)]
    [RemoteForm(Invalidates = ["GetInsulins", "Profile_GetProfileSummary"])]
    [ProducesResponseType(typeof(PatientInsulin), StatusCodes.Status201Created)]
    public async Task<ActionResult<PatientInsulin>> CreateInsulin(
        [FromBody] PatientInsulin model,
        CancellationToken cancellationToken = default)
    {
        model.IsPrimary = model.IsPrimary
            || model.TakesPrimaryAmong(await _insulinRepo.GetCurrentAsync(cancellationToken));
        var created = await _insulinRepo.CreateAsync(model, WriteOrigin.Live, cancellationToken);
        if (created.IsPrimary)
            await _insulinRepo.SetPrimaryAsync(created.Id, cancellationToken);
        return CreatedAtAction(nameof(GetInsulins), created);
    }

    /// <summary>
    /// Update a patient insulin
    /// </summary>
    [HttpPut("insulins/{id:guid}")]
    [RequireScope(Scope.TherapyReadWrite)]
    [RemoteForm(Invalidates = ["GetInsulins", "Profile_GetProfileSummary"])]
    [ProducesResponseType(typeof(PatientInsulin), StatusCodes.Status200OK)]
    public async Task<ActionResult<PatientInsulin>> UpdateInsulin(
        Guid id,
        [FromBody] PatientInsulin model,
        CancellationToken cancellationToken = default)
    {
        var updated = await _insulinRepo.UpdateAsync(id, model, WriteOrigin.Live, cancellationToken);
        if (updated.IsPrimary)
            await _insulinRepo.SetPrimaryAsync(updated.Id, cancellationToken);
        return Ok(updated);
    }

    /// <summary>
    /// Delete a patient insulin
    /// </summary>
    [HttpDelete("insulins/{id:guid}")]
    [RequireScope(Scope.TherapyReadWrite)]
    [RemoteCommand(Invalidates = ["GetInsulins", "Profile_GetProfileSummary"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult> DeleteInsulin(Guid id, CancellationToken cancellationToken = default)
    {
        await _insulinRepo.DeleteAsync(id, WriteOrigin.Live, cancellationToken);
        return NoContent();
    }

    #endregion
}

/// <summary>A single device→rank assignment in a <see cref="PatientRecordController.ReorderDevices"/> batch.</summary>
/// <param name="Id">The patient device identifier.</param>
/// <param name="Rank">Its new priority (lower = higher priority).</param>
public sealed record DeviceRankAssignment(Guid Id, int Rank);

/// <param name="PatientDeviceId">The CGM to name the primary.</param>
public sealed record SetPrimaryCgmRequest(Guid PatientDeviceId);
