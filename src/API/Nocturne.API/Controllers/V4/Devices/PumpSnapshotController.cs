using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Controllers.V4.Devices;

/// <summary>
/// Insulin pump status snapshots, such as the reservoir level, active basal rate, and delivery status at a
/// point in time. List and read snapshots, and create or update them in bulk.
/// </summary>
/// <remarks>
/// Standard V4 read operations via <see cref="V4ReadOnlyControllerBase{TModel,TRepository}"/> plus a bulk
/// create-or-update endpoint for native uploaders (e.g. Trio).
///
/// Pump snapshots capture the reported state of the insulin pump at a point in time
/// (reservoir level, active basal rate, delivery status, etc.). Records are written
/// by connector ingest pipelines or uploaded directly via the bulk endpoint.
/// </remarks>
/// <seealso cref="IPumpSnapshotRepository"/>
/// <seealso cref="PumpSnapshot"/>
/// <seealso cref="UpsertPumpSnapshotRequest"/>
[ApiController]
[System.ComponentModel.DisplayName("Pump Snapshots")]
[Tags("Devices")]
[Route("api/v4/device-status/pump")]
[RequireScope(Scope.DevicesRead)]
[Produces("application/json")]
public class PumpSnapshotController(IPumpSnapshotRepository repo)
    : V4ReadOnlyControllerBase<PumpSnapshot, IPumpSnapshotRepository>(repo)
{
    /// <summary>
    /// Create or update pump snapshots in bulk (max 1000).
    /// A snapshot with both `dataSource` and `syncIdentifier` updates the existing row matching that pair; any other snapshot is inserted. An item whose pair is held by a deleted record is skipped and left out of the response.
    /// A validation failure rejects the whole request with `400 Bad Request` and stores nothing.
    /// Omit `reservoir` when the level is unknown.
    /// </summary>
    /// <remarks>
    /// Array semantics are per-item upsert, not all-or-nothing: each snapshot carrying both
    /// `dataSource` and `syncIdentifier` updates the row already matched by that pair; all others
    /// insert. Validation failures reject the whole request with `400 Bad Request` before anything
    /// is persisted. Omit `reservoir` when the level is unknown rather than sending a sentinel.
    ///
    /// Device attribution is a deliberate scope cut: unlike the legacy decomposer path, records
    /// written here carry no Device/PatientDevice link (snapshots are not <c>IDeviceAttributed</c>,
    /// so the stamper can't take them). Reads that join by <c>correlationId</c> are unaffected.
    /// </remarks>
    [HttpPost]
    [RequireScope(Scope.DevicesReadWrite)]
    [ProducesResponseType(typeof(PumpSnapshot[]), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PumpSnapshot[]>> CreatePumpSnapshots(
        [FromBody] UpsertPumpSnapshotRequest[] requests,
        CancellationToken ct = default)
    {
        if (await this.ValidateBulkAsync(requests, "Pump snapshot", "snapshots", ct) is { } invalid)
            return invalid;

        var models = requests.Select(MapToModel).ToList();
        var persisted = await StoreRefusal.LeaveOutClampRefusalsAsync(
            models, async batch => await Repository.BulkCreateAsync(batch, WriteOrigin.Live, ct));
        return StatusCode(201, persisted.ToArray());
    }

    private static PumpSnapshot MapToModel(UpsertPumpSnapshotRequest request) => new PumpSnapshot
    {
        SyncIdentifier = request.SyncIdentifier,
        CorrelationId = request.CorrelationId,
        Manufacturer = request.Manufacturer,
        Model = request.Model,
        Reservoir = request.Reservoir,
        ReservoirDisplay = request.ReservoirDisplay,
        BatteryPercent = request.BatteryPercent,
        BatteryVoltage = request.BatteryVoltage,
        Bolusing = request.Bolusing,
        Suspended = request.Suspended,
        PumpStatus = request.PumpStatus,
        PumpMode = request.PumpMode,
        Clock = request.Clock,
        Iob = request.Iob,
        BolusIob = request.BolusIob,
        AdditionalProperties = request.AdditionalProperties,
    }.WithHeaderFrom(request);
}
