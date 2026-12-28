using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Controllers.V4.Devices;

/// <summary>
/// Loop algorithm snapshots from closed-loop systems. Each snapshot records the output of one closed-loop
/// decision. List and read snapshots, and create or update them in bulk.
/// </summary>
/// <remarks>
/// Standard V4 read operations via <see cref="V4ReadOnlyControllerBase{TModel,TRepository}"/> plus a bulk
/// create-or-update endpoint for native uploaders (e.g. Trio).
///
/// APS snapshots capture the real-time output of loop algorithm calculations (e.g., AAPS oref0/oref1
/// output) recorded at the time of each closed-loop decision. Records are written by connector
/// ingest pipelines or uploaded directly via the bulk endpoint.
/// </remarks>
/// <seealso cref="IApsSnapshotRepository"/>
/// <seealso cref="ApsSnapshot"/>
/// <seealso cref="UpsertApsSnapshotRequest"/>
[ApiController]
[System.ComponentModel.DisplayName("APS Snapshots")]
[Tags("Devices")]
[Route("api/v4/device-status/aps")]
[RequireScope(Scope.DevicesRead)]
[Produces("application/json")]
public class ApsSnapshotController(
    IApsSnapshotRepository repo,
    ILoopClosedLoopStamper closedLoop,
    IEntryService entries,
    ILogger<ApsSnapshotController> logger)
    : V4ReadOnlyControllerBase<ApsSnapshot, IApsSnapshotRepository>(repo)
{
    /// <inheritdoc/>
    protected override Task OnBeforeReturnAsync(IReadOnlyCollection<ApsSnapshot> records, CancellationToken ct) =>
        HttpContext.HasScope(Scope.GlucoseRead)
            ? ForecastEstimate.MarkAsync(entries, records, logger, ct)
            : Task.CompletedTask;

    /// <summary>
    /// Create or update APS snapshots in bulk (max 1000).
    /// A snapshot with both `dataSource` and `syncIdentifier` updates the existing row matching that pair; any other snapshot is inserted. An item whose pair is held by a deleted record is skipped and left out of the response.
    /// A validation failure rejects the whole request with `400 Bad Request` and stores nothing.
    /// A curve in a command's `predBGs` fills the matching `predicted*Json` field when that field is empty; a Loop status's `predicted.values` fills `predictedDefaultJson`.
    /// </summary>
    /// <remarks>
    /// Array semantics are per-item upsert, not all-or-nothing: each snapshot carrying both
    /// `dataSource` and `syncIdentifier` updates the row already matched by that pair; all others
    /// insert. Validation failures reject the whole request with `400 Bad Request` before anything
    /// is persisted.
    ///
    /// A curve a command carries in `predBGs` is moved into the matching `predicted*Json` field when
    /// that field is empty, and a Loop status's `predicted.values` into `predictedDefaultJson`.
    ///
    /// Device attribution is a deliberate scope cut: unlike the legacy decomposer path, records
    /// written here carry no Device/PatientDevice link (snapshots are not <c>IDeviceAttributed</c>,
    /// so the stamper can't take them). Reads that join by <c>correlationId</c> are unaffected.
    /// </remarks>
    [HttpPost]
    [RequireScope(Scope.DevicesReadWrite)]
    [ProducesResponseType(typeof(ApsSnapshot[]), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ApsSnapshot[]>> CreateApsSnapshots(
        [FromBody] UpsertApsSnapshotRequest[] requests,
        CancellationToken ct = default)
    {
        if (await this.ValidateBulkAsync(requests, "APS snapshot", "snapshots", ct) is { } invalid)
            return invalid;

        var models = requests.Select(MapToModel).ToList();
        models.ForEach(ApsSnapshotCurves.Normalize);
        var persisted = (await StoreRefusal.LeaveOutClampRefusalsAsync(
            models, async batch => await Repository.BulkCreateAsync(batch, WriteOrigin.Live, ct))).ToArray();
        await closedLoop.AfterSnapshotsWrittenAsync(persisted, ct);
        return StatusCode(201, persisted);
    }

    private static ApsSnapshot MapToModel(UpsertApsSnapshotRequest request) => new ApsSnapshot
    {
        SyncIdentifier = request.SyncIdentifier,
        CorrelationId = request.CorrelationId,
        AidAlgorithm = request.AidAlgorithm,
        AidVersion = request.AidVersion,
        Iob = request.Iob,
        BasalIob = request.BasalIob,
        BolusIob = request.BolusIob,
        Cob = request.Cob,
        CurrentBg = request.CurrentBg,
        EventualBg = request.EventualBg,
        TargetBg = request.TargetBg,
        RecommendedBolus = request.RecommendedBolus,
        SensitivityRatio = request.SensitivityRatio,
        Enacted = request.Enacted,
        ClosedLoop = request.ClosedLoop,
        EnactedRate = request.EnactedRate,
        EnactedDuration = request.EnactedDuration,
        EnactedBolusVolume = request.EnactedBolusVolume,
        SuggestedJson = request.SuggestedJson,
        EnactedJson = request.EnactedJson,
        PredictedDefaultJson = request.PredictedDefaultJson,
        PredictedIobJson = request.PredictedIobJson,
        PredictedZtJson = request.PredictedZtJson,
        PredictedCobJson = request.PredictedCobJson,
        PredictedUamJson = request.PredictedUamJson,
        PredictedStartTimestamp = request.PredictedStartTimestamp?.UtcDateTime,
        LoopJson = request.LoopJson,
        OverrideJson = request.OverrideJson,
        AdditionalProperties = request.AdditionalProperties,
    }.WithHeaderFrom(request);
}
