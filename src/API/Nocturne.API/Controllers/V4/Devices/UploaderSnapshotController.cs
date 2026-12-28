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
/// Status snapshots of the device that runs an uploader app, such as phone battery, connectivity, and app
/// version. List and read snapshots, and create or update them in bulk.
/// </summary>
/// <remarks>
/// Standard V4 read operations via <see cref="V4ReadOnlyControllerBase{TModel,TRepository}"/> plus a bulk
/// create-or-update endpoint for native uploaders (e.g. Trio).
///
/// Uploader snapshots capture the state of the device running the upload software
/// (e.g. phone battery, connectivity status, app version). Records are written by
/// connector ingest pipelines or uploaded directly via the bulk endpoint.
/// </remarks>
/// <seealso cref="IUploaderSnapshotRepository"/>
/// <seealso cref="UploaderSnapshot"/>
/// <seealso cref="UpsertUploaderSnapshotRequest"/>
[ApiController]
[System.ComponentModel.DisplayName("Uploader Snapshots")]
[Tags("Devices")]
[Route("api/v4/device-status/uploader")]
[RequireScope(Scope.DevicesRead)]
[Produces("application/json")]
public class UploaderSnapshotController(IUploaderSnapshotRepository repo)
    : V4ReadOnlyControllerBase<UploaderSnapshot, IUploaderSnapshotRepository>(repo)
{
    /// <summary>
    /// Create or update uploader snapshots in bulk (max 1000).
    /// A snapshot with both `dataSource` and `syncIdentifier` updates the existing row matching that pair; any other snapshot is inserted. An item whose pair is held by a deleted record is skipped and left out of the response.
    /// A validation failure rejects the whole request with `400 Bad Request` and stores nothing.
    /// </summary>
    /// <remarks>
    /// Array semantics are per-item upsert, not all-or-nothing: each snapshot carrying both
    /// `dataSource` and `syncIdentifier` updates the row already matched by that pair; all others
    /// insert. Validation failures reject the whole request with `400 Bad Request` before anything
    /// is persisted.
    ///
    /// Device attribution is a deliberate scope cut: unlike the legacy decomposer path, records
    /// written here carry no Device/PatientDevice link (snapshots are not <c>IDeviceAttributed</c>,
    /// so the stamper can't take them). Reads that join by <c>correlationId</c> are unaffected.
    /// </remarks>
    [HttpPost]
    [RequireScope(Scope.DevicesReadWrite)]
    [ProducesResponseType(typeof(UploaderSnapshot[]), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<UploaderSnapshot[]>> CreateUploaderSnapshots(
        [FromBody] UpsertUploaderSnapshotRequest[] requests,
        CancellationToken ct = default)
    {
        if (await this.ValidateBulkAsync(requests, "Uploader snapshot", "snapshots", ct) is { } invalid)
            return invalid;

        var models = requests.Select(MapToModel).ToList();
        var persisted = await StoreRefusal.LeaveOutClampRefusalsAsync(
            models, async batch => await Repository.BulkCreateAsync(batch, WriteOrigin.Live, ct));
        return StatusCode(201, persisted.ToArray());
    }

    private static UploaderSnapshot MapToModel(UpsertUploaderSnapshotRequest request) => new UploaderSnapshot
    {
        SyncIdentifier = request.SyncIdentifier,
        CorrelationId = request.CorrelationId,
        Name = request.Name,
        Battery = request.Battery,
        BatteryVoltage = request.BatteryVoltage,
        IsCharging = request.IsCharging,
        Temperature = request.Temperature,
        Type = request.Type,
        AdditionalProperties = request.AdditionalProperties,
    }.WithHeaderFrom(request);
}
