using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Devices;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;
using OpenApi.Remote.Attributes;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.API.Controllers.V4.Treatments;

/// <summary>
/// Insulin bolus doses. List, read, create (one or in bulk), update and delete boluses. List
/// deleted boluses and restore them. Delete a bolus by its data source and sync identifier.
/// </summary>
/// <remarks>
/// Standard V4 CRUD operations via <see cref="V4CrudControllerBase{TModel,TCreateRequest,TUpdateRequest,TRepository}"/>.
///
/// On update, immutable fields (<see cref="Bolus.BolusType"/>,
/// <see cref="V4RecordBase.LegacyId"/>, <see cref="V4RecordBase.CreatedAt"/>, <see cref="Bolus.PumpRecordId"/>,
/// <see cref="Bolus.DeviceId"/>, and <see cref="V4RecordBase.AdditionalProperties"/>) are preserved from the
/// existing record. <see cref="V4RecordBase.CorrelationId"/> falls back to the existing value if the request
/// does not supply one. A request that names the insulin the bolus is stored with, or one that does not exist (the
/// empty GUID of a snapshot linked to none), keeps the stored <see cref="Bolus.InsulinContext"/> and its insulin's
/// name, as <see cref="TreatmentInsulinContext"/> requires; a request without an insulin clears the snapshot.
/// </remarks>
/// <seealso cref="IBolusRepository"/>
/// <seealso cref="Bolus"/>
/// <seealso cref="CreateBolusRequest"/>
/// <seealso cref="UpdateBolusRequest"/>
/// <seealso cref="PatientDeviceAttribution"/>
[ApiController]
[System.ComponentModel.DisplayName("Boluses")]
[Tags("Treatments")]
[Route("api/v4/insulin/boluses")]
[RequireScope(Scope.TreatmentsRead)]
[Produces("application/json")]
[ClearsTenantCache(TenantCacheFamily.Statistics)]
public class BolusController(
    IBolusRepository repo,
    IPatientInsulinRepository insulinRepo,
    IPatientDeviceRepository patientDevices,
    IPatientDeviceStamper deviceStamper)
    : V4CrudControllerBase<Bolus, CreateBolusRequest, UpdateBolusRequest, IBolusRepository>(repo)
{
    /// <inheritdoc/>
    /// <remarks>Boluses are treatments; the legacy equivalent is a v1 insulin treatment.</remarks>
    public override string WriteScope => Scope.TreatmentsReadWrite;

    /// <inheritdoc/>
    protected override V4BulkNaming BulkNaming => new("Bolus", "boluses");

    /// <inheritdoc/>
    protected override bool MintsGroup => true;

    /// <summary>
    /// Lists boluses with pagination, optional date range, device, and source filtering. `sort`
    /// is `timestamp_asc` (oldest first) or `timestamp_desc` (newest first, the default). `limit` is
    /// capped at a maximum page size, and a `from`/`to` range wider than the maximum span is rejected
    /// with `400 Bad Request`. `pagination.total` is returned only when `includeTotal` is `true`, or
    /// when a first page shorter than `limit` carries its own length; `includeTotal` counts the records
    /// the same filters match.
    ///
    /// Two sources can report one bolus, for example an app and a pump. Nocturne lists one of the records and hides the
    /// others, which count nowhere. With `includeCopies`, each bolus names the records hidden behind it in `hiddenCopies`,
    /// oldest first, also those outside `from` and `to`. Nocturne took these for the same dose. That is a guess from the time
    /// and the amount. The records, the pages and the total are the same with and without `includeCopies`.
    /// </summary>
    /// <remarks>
    /// Never cached, per <see cref="Profiles.ProfileController.GetProfileSummary"/>: a just-entered
    /// bolus must not be invisible until a cached list body expires.
    /// </remarks>
    /// <param name="from">Inclusive start of the date range filter.</param>
    /// <param name="to">Inclusive end of the date range filter.</param>
    /// <param name="limit">Maximum number of records to return. Defaults to `100`.</param>
    /// <param name="offset">Number of records to skip for pagination. Defaults to `0`.</param>
    /// <param name="sort">Sort order for results by timestamp. Defaults to `timestamp_desc`.</param>
    /// <param name="device">Optional filter to restrict results to a specific device.</param>
    /// <param name="source">Optional filter to restrict results to a specific data source.</param>
    /// <param name="includeTotal">Count every record the filters match and return it as `pagination.total`. Defaults to `false`.</param>
    /// <param name="includeCopies">Name the hidden copies of each bolus in `hiddenCopies`. Defaults to `false`.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [RemoteQuery]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(PaginatedResponse<Bolus>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public Task<ActionResult<PaginatedResponse<Bolus>>> GetAll(
        [FromQuery] DateTime? from, [FromQuery] DateTime? to,
        [FromQuery] int limit = 100, [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        [FromQuery] string? device = null, [FromQuery] string? source = null,
        [FromQuery] bool includeTotal = false,
        [FromQuery] bool includeCopies = false,
        CancellationToken ct = default)
        => base.GetAll(from, to, limit, offset, sort, device, source, includeTotal, ct).NamingCopiesAsync(Repository, includeCopies, ct);

    /// <summary>The base list action, withdrawn so the overload with <c>includeCopies</c> is the only route.</summary>
    [NonAction]
    public override Task<ActionResult<PaginatedResponse<Bolus>>> GetAll(
        DateTime? from, DateTime? to, int limit = 100, int offset = 0, string sort = "timestamp_desc",
        string? device = null, string? source = null, bool includeTotal = false,
        CancellationToken ct = default)
        => GetAll(from, to, limit, offset, sort, device, source, includeTotal, includeCopies: false, ct);

    /// <summary>
    /// Retrieves a single bolus by its unique identifier, also one that is hidden as a copy of another. With
    /// `includeCopies`, a listed bolus names the records hidden behind it in `hiddenCopies`, and a hidden one names the
    /// bolus that is listed in its place in `shownAsId`. Nocturne took these for the same dose. That is a guess from the
    /// time and the amount.
    /// </summary>
    /// <param name="id">The unique identifier of the bolus.</param>
    /// <param name="includeCopies">Fill `hiddenCopies` and `shownAsId`. Defaults to `false`.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>Returns `404 Not Found` if no bolus with the given <paramref name="id"/> exists.</remarks>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(Bolus), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<ActionResult<Bolus>> GetById(Guid id, [FromQuery] bool includeCopies = false, CancellationToken ct = default)
        => base.GetById(id, ct).NamingCopiesAsync(Repository, includeCopies, ct);

    /// <summary>The base action, withdrawn so the overload with <c>includeCopies</c> is the only route.</summary>
    [NonAction]
    public override Task<ActionResult<Bolus>> GetById(Guid id, CancellationToken ct = default)
        => GetById(id, includeCopies: false, ct);

    /// <inheritdoc/>
    [ScopeDecidedBy(typeof(SiteWriteScope))]
    public override Task<ActionResult<Bolus>> Create([FromBody] CreateBolusRequest request, CancellationToken ct = default)
        => base.Create(request, ct);

    /// <inheritdoc/>
    [ScopeDecidedBy(typeof(SiteWriteScope))]
    public override Task<ActionResult<Bolus[]>> CreateBulk(
        [FromBody] IReadOnlyList<CreateBolusRequest> requests, CancellationToken ct = default)
        => base.CreateBulk(requests, ct);

    /// <inheritdoc/>
    /// <remarks>
    /// V4 REST writes bypass the connector/decomposer ingest paths, so attribution happens here —
    /// otherwise direct API records stay unstamped and only ever surface as pseudo-devices.
    /// </remarks>
    protected override async Task<ObjectResult?> OnBeforeCreateAsync(Bolus model, CreateBolusRequest request, CancellationToken ct)
    {
        if (this.RefuseSite(request.Site) is { } refused)
            return refused;

        await ApplyInsulinAsync(
            model, request.PatientInsulinId, await StoredByAsync(request, ct),
            (await HiddenByAsync([model], [request], ct)).GetValueOrDefault(model), ct);
        return await ApplyAttributionAsync(model, request.PatientDeviceId, existing: null, ct);
    }

    /// <inheritdoc/>
    protected override async Task<ObjectResult?> OnBeforeUpdateAsync(
        Bolus model, UpdateBolusRequest request, Bolus existing, CancellationToken ct)
    {
        await ApplyInsulinAsync(model, request.PatientInsulinId, existing, hidden: null, ct);
        return await ApplyAttributionAsync(model, request.PatientDeviceId, existing.PatientDeviceId, ct);
    }

    /// <summary>Maps a <see cref="CreateBolusRequest"/> to a new <see cref="Bolus"/> domain model.</summary>
    /// <param name="request">The inbound create request.</param>
    /// <returns>A new <see cref="Bolus"/> with all fields populated from the request.</returns>
    protected override Bolus MapCreateToModel(CreateBolusRequest request) => new Bolus
    {
        Insulin = request.Insulin,
        Programmed = request.Programmed,
        Delivered = request.Delivered,
        BolusType = request.BolusType,
        Kind = request.Kind,
        Automatic = request.Automatic,
        Duration = request.Duration,
        ImmediateInsulin = request.ImmediateInsulin,
        SyncIdentifier = request.SyncIdentifier,
        InsulinType = request.InsulinType,
        Unabsorbed = request.Unabsorbed,
        BolusCalculationId = request.BolusCalculationId,
        ApsSnapshotId = request.ApsSnapshotId,
        CorrelationId = request.CorrelationId,
        InlineSite = request.Site?.ForCreate(),
    }.WithHeaderFrom(request);

    /// <summary>Maps an <see cref="UpdateBolusRequest"/> onto a <see cref="Bolus"/> domain model, preserving immutable fields from the existing record.</summary>
    /// <param name="id">The bolus ID to carry forward.</param>
    /// <param name="request">The inbound update request.</param>
    /// <param name="existing">The existing <see cref="Bolus"/> record; immutable fields (<c>BolusType</c>, <c>LegacyId</c>, <c>CreatedAt</c>, <c>PumpRecordId</c>, <c>DeviceId</c>, <c>AdditionalProperties</c>) are copied from here.</param>
    /// <returns>A fully-populated <see cref="Bolus"/> ready for persistence.</returns>
    protected override Bolus MapUpdateToModel(Guid id, UpdateBolusRequest request, Bolus existing) => new Bolus
    {
        Id = id,
        Insulin = request.Insulin,
        Programmed = request.Programmed,
        Delivered = request.Delivered,
        BolusType = existing.BolusType,
        ImmediateInsulin = existing.BolusType is BolusType.Dual
            ? request.ImmediateInsulin ?? existing.ImmediateInsulin
            : existing.ImmediateInsulin,
        Kind = request.Automatic switch
        {
            true => BolusKind.Algorithm,
            false => BolusKind.Manual,
            null => existing.Kind,
        },
        Duration = request.Duration,
        InsulinType = request.InsulinType,
        Unabsorbed = request.Unabsorbed,
        BolusCalculationId = request.BolusCalculationId,
        ApsSnapshotId = request.ApsSnapshotId,
        CorrelationId = request.CorrelationId ?? existing.CorrelationId,
        LegacyId = existing.LegacyId,
        CreatedAt = existing.CreatedAt,
        PumpRecordId = existing.PumpRecordId,
        DeviceId = existing.DeviceId,
        AdditionalProperties = BolusUploadedFields.AfterEdit(existing, request.Duration),
    }.WithHeaderFrom(request);

    /// <inheritdoc/>
    protected override UpdateBolusRequest StoredAsRequest(Bolus stored) => new()
    {
        Timestamp = stored.Timestamp,
        UtcOffset = stored.UtcOffset,
        Device = stored.Device,
        App = stored.App,
        DataSource = stored.DataSource,
        Insulin = stored.Insulin,
        Programmed = stored.Programmed,
        Delivered = stored.Delivered,
        Duration = stored.Duration,
        InsulinType = stored.InsulinType,
        PatientInsulinId = stored.InsulinContext?.PatientInsulinId,
        Unabsorbed = stored.Unabsorbed,
        BolusCalculationId = stored.BolusCalculationId,
        ApsSnapshotId = stored.ApsSnapshotId,
    };

    /// <inheritdoc/>
    protected override IReadOnlyList<string[]> FieldsTogether { get; } =
        [[nameof(UpdateBolusRequest.InsulinType), nameof(UpdateBolusRequest.PatientInsulinId)]];

    /// <inheritdoc/>
    protected override async Task<ObjectResult?> OnBeforeBulkCreateAsync(
        IReadOnlyList<Bolus> models, IReadOnlyList<CreateBolusRequest> requests, CancellationToken ct)
    {
        if (this.RefuseSite(requests.Select(r => r.Site)) is { } refused)
            return refused;

        var stored = (await ((IBolusRepository)Repository).FindUpsertTargetsAsync(
            [.. models.Where((_, i) => requests[i].PatientInsulinId is not null)], ct))
            .ToDictionary(t => t.Sent, t => t.Stored, ReferenceEqualityComparer.Instance);
        var hidden = await HiddenByAsync(models, requests, ct);
        for (var i = 0; i < models.Count; i++)
            await ApplyInsulinAsync(models[i], requests[i].PatientInsulinId, stored.GetValueOrDefault(models[i]), hidden.GetValueOrDefault(models[i]), ct);

        var error = await PatientDeviceAttribution.ApplyManyAsync(
            [.. models.Select((m, i) => ((IDeviceAttributed)m, requests[i].PatientDeviceId))],
            patientDevices, deviceStamper, DeviceAttributionCategories.Bolus, batchSource: null, ct);

        return error is null ? null : this.BadRequestProblem(error);
    }

    /// <summary>
    /// Delete a bolus by its external sync identifier (dataSource + syncIdentifier pair).
    /// </summary>
    [HttpDelete("by-sync-id")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> DeleteBySyncIdentifier(
        [FromQuery] string dataSource,
        [FromQuery] string syncIdentifier,
        CancellationToken ct = default)
    {
        if (SyncIdentifierRefusal(dataSource, syncIdentifier) is { } refusal)
            return refusal;

        var repository = (IBolusRepository)Repository;
        var deleted = await this.AnnouncingRowsAsync(
            typeof(Bolus),
            async () => await repository.FindBySyncIdentifierAsync(dataSource, syncIdentifier, ct) is { } stored ? [stored.Id] : [],
            () => repository.DeleteBySyncIdentifierAsync(dataSource, syncIdentifier, WriteOrigin.Live, ct), ct);
        return deleted > 0 ? NoContent() : NotFound();
    }

    /// <summary>
    /// Withdraw your own copy of a bolus, found by its external sync identifier (dataSource + syncIdentifier pair).
    /// </summary>
    /// <remarks>
    /// Use this when another source also reported the same bolus, for example the pump. Only the record with this
    /// `dataSource` and `syncIdentifier` is deleted. A copy from another source stays, is listed, and counts.
    /// `DELETE by-sync-id` deletes every copy.
    ///
    /// A withdrawn record does not come back: a create with the same key returns `409`.
    /// </remarks>
    [HttpDelete("by-sync-id/own")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> WithdrawBySyncIdentifier(
        [FromQuery] string dataSource,
        [FromQuery] string syncIdentifier,
        CancellationToken ct = default)
    {
        if (SyncIdentifierRefusal(dataSource, syncIdentifier) is { } refusal)
            return refusal;

        var repository = (IBolusRepository)Repository;
        var withdrawn = await this.AnnouncingRowsAsync(
            typeof(Bolus),
            async () => await repository.FindBySyncIdentifierAsync(dataSource, syncIdentifier, ct) is { } stored ? [stored.Id] : [],
            () => repository.WithdrawBySyncIdentifierAsync(dataSource, syncIdentifier, WriteOrigin.Live, ct), ct);
        return withdrawn > 0 ? NoContent() : NotFound();
    }

    /// <summary>
    /// Settles the bolus's device attribution from the request. Returns a 400 result when an explicit
    /// id doesn't resolve (tenant scoping makes a cross-tenant id indistinguishable from a nonexistent
    /// one), or <c>null</c> on success.
    /// </summary>
    private async Task<ObjectResult?> ApplyAttributionAsync(Bolus model, Guid? requested, Guid? existing, CancellationToken ct)
    {
        var error = await PatientDeviceAttribution.ApplyAsync(
            model, requested, existing, patientDevices, deviceStamper,
            DeviceAttributionCategories.Bolus, ct);

        return error is null ? null : this.BadRequestProblem(error);
    }

    /// <summary>The stored bolus that a create writes onto, or null when it stores a new one or names no insulin.</summary>
    private async Task<Bolus?> StoredByAsync(CreateBolusRequest request, CancellationToken ct)
    {
        if (request.PatientInsulinId is null)
            return null;
        if (request.RecordId is { } id)
            return request.IsRepeat ? await Repository.GetByIdAsync(id, ct) : null;
        return !string.IsNullOrEmpty(request.DataSource) && !string.IsNullOrEmpty(request.SyncIdentifier)
            ? await ((IBolusRepository)Repository).FindBySyncIdentifierAsync(request.DataSource, request.SyncIdentifier, ct)
            : null;
    }

    /// <summary>The insulin of each stored bolus that a create naming one writes onto and the caller may not see.</summary>
    private async Task<Dictionary<object, HiddenInsulin<Bolus>>> HiddenByAsync(
        IReadOnlyList<Bolus> models, IReadOnlyList<CreateBolusRequest> requests, CancellationToken ct) =>
        (await ((IBolusRepository)Repository).FindHiddenInsulinsAsync(
            [.. models.Where((_, i) => requests[i].PatientInsulinId is not null)], ct))
            .ToDictionary<HiddenInsulin<Bolus>, object>(h => h.Sent, ReferenceEqualityComparer.Instance);

    private async Task ApplyInsulinAsync(
        Bolus model, Guid? requested, Bolus? existing, HiddenInsulin<Bolus>? hidden, CancellationToken ct)
    {
        if (requested is not { } insulinId)
            return;

        var stored = existing?.InsulinContext;
        var insulin = stored?.PatientInsulinId == insulinId ? null : await insulinRepo.GetByIdAsync(insulinId, ct);
        if (insulin is not null)
        {
            model.InsulinContext = TreatmentInsulinContext.From(insulin);
            model.InsulinType = insulin.Name;
        }
        else if (stored is not null)
        {
            model.InsulinContext = stored;
            model.InsulinType = Bolus.KeptInsulinType(model.InsulinType, existing!.InsulinType, stored);
        }

        model.KeepsStoredInsulin = hidden is not null && (insulin is null || hidden.PatientInsulinId == insulinId);
    }
}
