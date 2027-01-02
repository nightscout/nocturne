using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Devices;
using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Controllers.V4.Treatments;

/// <summary>
/// Long-acting basal insulin injections for multiple daily injection (MDI) therapy. List, read,
/// create (one or in bulk), update and delete injections. List deleted injections and restore them.
/// Delete an injection by its data source and sync identifier.
/// </summary>
/// <remarks>
/// Standard V4 CRUD operations via <see cref="V4CrudControllerBase{TModel,TCreateRequest,TUpdateRequest,TRepository}"/>,
/// with additional validation and idempotent upsert on (<see cref="V4RecordBase.DataSource"/>, <see cref="BasalInjection.SyncIdentifier"/>).
///
/// Both create and update enforce the same rules: <see cref="BasalInjection.Units"/> must be in (0, 500],
/// <see cref="V4RecordBase.Timestamp"/> must be set and no more than five minutes in the future, and —
/// when the request carries a <c>PatientInsulinId</c> — the referenced <see cref="PatientInsulin"/> must
/// exist with role <see cref="InsulinRole.Basal"/> or <see cref="InsulinRole.Both"/> and be active at the
/// injection time (<see cref="PatientDeviceUsage"/>). The server takes a new <see cref="TreatmentInsulinContext"/>
/// snapshot of it, except on an update, or a create sent again, that names the insulin the injection is stored with,
/// or the empty GUID of a snapshot linked to none: that keeps the stored snapshot, also when the insulin is deleted.
/// Its active dates are then checked only for a new time.
///
/// The insulin reference is optional, matching <see cref="BolusController"/>: uploader-style clients that
/// know nothing about the patient's insulin catalog omit it, and the record is stored with a <c>null</c>
/// <see cref="BasalInjection.InsulinContext"/>.
///
/// On update, immutable fields (<see cref="V4RecordBase.LegacyId"/>, <see cref="V4RecordBase.CreatedAt"/>,
/// <see cref="BasalInjection.PatientDeviceId"/>, <see cref="V4RecordBase.AdditionalProperties"/>)
/// are preserved from the existing record. <see cref="V4RecordBase.CorrelationId"/> falls back to the
/// existing value if the request does not supply one.
/// </remarks>
/// <seealso cref="IBasalInjectionRepository"/>
/// <seealso cref="BasalInjection"/>
/// <seealso cref="CreateBasalInjectionRequest"/>
/// <seealso cref="UpdateBasalInjectionRequest"/>
[ApiController]
[System.ComponentModel.DisplayName("Basal Injections")]
[Tags("Treatments")]
[Route("api/v4/insulin/basal-injections")]
[RequireScope(Scope.TreatmentsRead)]
[Produces("application/json")]
[ClearsTenantCache(TenantCacheFamily.Statistics)]
public class BasalInjectionController(
    IBasalInjectionRepository repo,
    IPatientInsulinRepository insulinRepo,
    ISitePlacementRepository sites,
    DeviceDateClockResolver deviceDates)
    : V4CrudControllerBase<BasalInjection, CreateBasalInjectionRequest, UpdateBasalInjectionRequest, IBasalInjectionRepository>(repo)
{
    private const double UnitsHardCeiling = 500.0;
    private const int FutureToleranceMinutes = 5;

    private DeviceDateClock? _clock;

    /// <inheritdoc/>
    /// <remarks>Basal injections are treatments; the legacy equivalent is a v1 insulin treatment.</remarks>
    public override string WriteScope => Scope.TreatmentsReadWrite;

    /// <inheritdoc/>
    protected override V4BulkNaming BulkNaming => new("Basal injection", "injections");

    /// <inheritdoc/>
    protected override bool MintsGroup => true;

    /// <inheritdoc/>
    [ScopeDecidedBy(typeof(SiteWriteScope))]
    public override Task<ActionResult<BasalInjection>> Create([FromBody] CreateBasalInjectionRequest request, CancellationToken ct = default)
        => base.Create(request, ct);

    /// <inheritdoc/>
    [ScopeDecidedBy(typeof(SiteWriteScope))]
    public override Task<ActionResult<BasalInjection[]>> CreateBulk(
        [FromBody] IReadOnlyList<CreateBasalInjectionRequest> requests, CancellationToken ct = default)
        => base.CreateBulk(requests, ct);

    /// <inheritdoc/>
    protected override async Task<ObjectResult?> OnBeforeCreateAsync(
        BasalInjection model, CreateBasalInjectionRequest request, CancellationToken ct)
    {
        if (this.RefuseSite(request.Site) is { } refused)
            return refused;
        if (ValidateUnitsAndFutureTolerance(request.Units, request.Timestamp) is { } unitsOrTsProblem)
            return unitsOrTsProblem;

        // Idempotent upsert: a record already stored under this (DataSource, SyncIdentifier) is
        // returned as a 200 instead of the create the caller asked for.
        if (!string.IsNullOrEmpty(request.DataSource) && !string.IsNullOrEmpty(request.SyncIdentifier)
            && await Repository.FindBySyncIdentifierAsync(request.DataSource, request.SyncIdentifier, ct) is { } existingBySync)
        {
            if (model.InlineSite is { } site)
                await sites.CreateAsync(SitePlacement.OfInjection(existingBySync, site), ct);
            return Ok(existingBySync);
        }

        var stored = request is { IsRepeat: true, RecordId: { } id } ? await Repository.GetByIdAsync(id, ct) : null;
        return await ApplyCreateInsulinAsync(
            model, request, stored, (await HiddenByAsync([model], [request], ct)).GetValueOrDefault(model), ct);
    }

    /// <inheritdoc/>
    protected override Task<ObjectResult?> OnBeforeUpdateAsync(
        BasalInjection model, UpdateBasalInjectionRequest request, BasalInjection existing, CancellationToken ct)
        => ValidateUnitsAndFutureTolerance(request.Units, request.Timestamp) is { } unitsOrTsProblem
            ? Task.FromResult<ObjectResult?>(unitsOrTsProblem)
            : ApplyInsulinContextAsync(model, request.PatientInsulinId, request.Timestamp, existing, ct);

    /// <summary>Maps a <see cref="CreateBasalInjectionRequest"/> to a new <see cref="BasalInjection"/>.</summary>
    /// <param name="request">The inbound create request.</param>
    /// <returns>A new <see cref="BasalInjection"/> with all fields populated. <see cref="BasalInjection.InsulinContext"/> is populated by the caller after PatientInsulin resolution.</returns>
    protected override BasalInjection MapCreateToModel(CreateBasalInjectionRequest request) => new BasalInjection
    {
        SyncIdentifier = request.SyncIdentifier,
        Units = request.Units,
        Notes = request.Notes,
        CorrelationId = request.CorrelationId,
        InlineSite = request.Site?.ForCreate(),
    }.WithHeaderFrom(request);

    /// <summary>Maps an <see cref="UpdateBasalInjectionRequest"/> onto a <see cref="BasalInjection"/>, preserving immutable fields from the existing record.</summary>
    /// <param name="id">The record ID to carry forward.</param>
    /// <param name="request">The inbound update request.</param>
    /// <param name="existing">The existing record; <c>LegacyId</c> and <c>CreatedAt</c> are copied from here, and <c>CorrelationId</c> falls back to it when the request does not supply one.</param>
    /// <returns>A fully-populated <see cref="BasalInjection"/> ready for persistence. <see cref="BasalInjection.InsulinContext"/> is populated by the caller after PatientInsulin resolution.</returns>
    protected override BasalInjection MapUpdateToModel(
        Guid id, UpdateBasalInjectionRequest request, BasalInjection existing) => new BasalInjection
        {
            Id = id,
            Units = request.Units,
            Notes = request.Notes,
            CorrelationId = request.CorrelationId ?? existing.CorrelationId,
            LegacyId = existing.LegacyId,
            CreatedAt = existing.CreatedAt,
            PatientDeviceId = existing.PatientDeviceId,
            AdditionalProperties = existing.AdditionalProperties,
        }.WithHeaderFrom(request);

    /// <inheritdoc/>
    protected override UpdateBasalInjectionRequest StoredAsRequest(BasalInjection stored) => new()
    {
        Timestamp = stored.Timestamp,
        UtcOffset = stored.UtcOffset,
        Device = stored.Device,
        App = stored.App,
        DataSource = stored.DataSource,
        PatientInsulinId = stored.InsulinContext?.PatientInsulinId,
        Units = stored.Units,
        Notes = stored.Notes,
    };

    /// <inheritdoc/>
    protected override async Task<ObjectResult?> OnBeforeBulkCreateAsync(
        IReadOnlyList<BasalInjection> models, IReadOnlyList<CreateBasalInjectionRequest> requests, CancellationToken ct)
    {
        if (this.RefuseSite(requests.Select(r => r.Site)) is { } refused)
            return refused;

        var stored = (await Repository.FindUpsertTargetsAsync(
            [.. models.Where((_, i) => requests[i].PatientInsulinId is not null)], ct))
            .ToDictionary(t => t.Sent, t => t.Stored, ReferenceEqualityComparer.Instance);
        var hidden = await HiddenByAsync(models, requests, ct);
        for (var i = 0; i < models.Count; i++)
        {
            if (ValidateUnitsAndFutureTolerance(requests[i].Units, requests[i].Timestamp) is { } unitsOrTsProblem)
                return unitsOrTsProblem;

            // Resolved per item: the active-at-injection-time window check depends on each
            // item's timestamp, so a per-insulin cache would skip it.
            if (await ApplyCreateInsulinAsync(
                    models[i], requests[i], stored.GetValueOrDefault(models[i]), hidden.GetValueOrDefault(models[i]), ct) is { } insulinProblem
                && !await WillBeSkippedAsync(requests[i], ct))
                return insulinProblem;
        }

        return null;
    }

    /// <summary>The insulin of each stored injection that a create naming one writes onto and the caller may not see.</summary>
    private async Task<Dictionary<object, HiddenInsulin<BasalInjection>>> HiddenByAsync(
        IReadOnlyList<BasalInjection> models, IReadOnlyList<CreateBasalInjectionRequest> requests, CancellationToken ct) =>
        (await Repository.FindHiddenInsulinsAsync(
            [.. models.Where((_, i) => requests[i].PatientInsulinId is not null)], ct))
            .ToDictionary<HiddenInsulin<BasalInjection>, object>(h => h.Sent, ReferenceEqualityComparer.Instance);

    /// <summary>
    /// <see cref="ApplyInsulinContextAsync"/> for a create. One that lands on an injection the caller may not see keeps
    /// the stored insulin where any other is refused: to refuse only the insulins it is not stored with would tell the
    /// caller which one it is.
    /// </summary>
    private async Task<ObjectResult?> ApplyCreateInsulinAsync(
        BasalInjection model, CreateBasalInjectionRequest request,
        BasalInjection? existing, HiddenInsulin<BasalInjection>? hidden, CancellationToken ct)
    {
        var problem = await ApplyInsulinContextAsync(model, request.PatientInsulinId, request.Timestamp, existing, ct);
        if (hidden is null)
            return problem;

        model.KeepsStoredInsulin = problem is not null || request.PatientInsulinId == hidden.PatientInsulinId;
        return null;
    }

    /// <summary>Whether the write leaves the item out, because a record the owner deleted holds its key.</summary>
    private async Task<bool> WillBeSkippedAsync(CreateBasalInjectionRequest request, CancellationToken ct) =>
        !string.IsNullOrEmpty(request.DataSource) && !string.IsNullOrEmpty(request.SyncIdentifier)
        && await Repository.IsRecreationBlockedAsync(request.DataSource, request.SyncIdentifier, ct);

    /// <summary>
    /// Delete a basal injection by its external sync identifier (dataSource + syncIdentifier pair).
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

        var deleted = await Repository.DeleteBySyncIdentifierAsync(dataSource, syncIdentifier, WriteOrigin.Live, ct);
        return deleted > 0 ? NoContent() : NotFound();
    }

    /// <summary>
    /// Withdraw your own record of a basal injection, found by its external sync identifier (dataSource + syncIdentifier pair).
    /// </summary>
    /// <remarks>
    /// Only the record with this `dataSource` and `syncIdentifier` is deleted. Basal injections from two sources are
    /// not linked, so this does the same as `DELETE by-sync-id`. It is here so that an app can withdraw each kind of
    /// dose in one way.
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

        var withdrawn = await Repository.WithdrawBySyncIdentifierAsync(dataSource, syncIdentifier, WriteOrigin.Live, ct);
        return withdrawn > 0 ? NoContent() : NotFound();
    }

    /// <summary>
    /// Enforces the two rules every basal injection write shares: <see cref="BasalInjection.Units"/>
    /// must be in (0, 500], and <see cref="V4RecordBase.Timestamp"/> must be no more than five
    /// minutes in the future.
    /// </summary>
    /// <returns>A <c>400 Bad Request</c> problem naming the rule broken, or <c>null</c> when both hold.</returns>
    private ObjectResult? ValidateUnitsAndFutureTolerance(double units, DateTimeOffset timestamp)
    {
        if (units <= 0 || units > UnitsHardCeiling)
            return this.BadRequestProblem("Units must be > 0 and <= 500.");

        if (timestamp > DateTimeOffset.UtcNow.AddMinutes(FutureToleranceMinutes))
            return this.BadRequestProblem("Timestamp cannot be more than 5 minutes in the future.");

        return null;
    }

    /// <summary>
    /// Resolves the referenced <see cref="PatientInsulin"/> onto
    /// <see cref="BasalInjection.InsulinContext"/>, or leaves it as the mapper left it — unset —
    /// when the request omits the reference. That is not an error, but uploader parity with
    /// <see cref="BolusController"/> for clients that know nothing about the patient's insulin catalog.
    /// </summary>
    /// <param name="model">The mapped injection, enriched in place.</param>
    /// <param name="patientInsulinId">The requested insulin reference, or <c>null</c>.</param>
    /// <param name="timestamp">Injection time, checked against the insulin's active window.</param>
    /// <param name="existing">The stored injection the write changes, or <c>null</c> when it stores a new one.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// <c>null</c> on success; a <c>400 Bad Request</c> problem when a supplied reference is
    /// unknown, is not a basal insulin, or was inactive at <paramref name="timestamp"/>.
    /// </returns>
    private async Task<ObjectResult?> ApplyInsulinContextAsync(
        BasalInjection model, Guid? patientInsulinId, DateTimeOffset timestamp,
        BasalInjection? existing, CancellationToken ct)
    {
        if (patientInsulinId is not { } insulinId)
            return null;

        var kept = existing?.InsulinContext is { } stored && (insulinId == stored.PatientInsulinId || insulinId == Guid.Empty)
            ? stored
            : null;
        if (kept is not null && RecordTime.AtMillisecond(timestamp.UtcDateTime) == RecordTime.AtMillisecond(existing!.Timestamp))
        {
            model.InsulinContext = kept;
            return null;
        }

        var insulin = await insulinRepo.GetByIdAsync(insulinId, ct);
        if (insulin is null)
        {
            model.InsulinContext = kept;
            return kept is null ? this.BadRequestProblem("PatientInsulin not found.") : null;
        }

        if (kept is null && insulin.Role != InsulinRole.Basal && insulin.Role != InsulinRole.Both)
            return this.BadRequestProblem("Referenced insulin is not a basal insulin.");

        if ((insulin.StartDate is not null || insulin.EndDate is not null)
            && !PatientDeviceUsage.Covers(insulin, await LocalDateAsync(model, timestamp, ct)))
            return this.BadRequestProblem("Referenced insulin was not active at injection time.");

        model.InsulinContext = kept ?? TreatmentInsulinContext.From(insulin);

        return null;
    }

    /// <summary>The person's local day of an injection.</summary>
    private async Task<DateOnly> LocalDateAsync(BasalInjection model, DateTimeOffset timestamp, CancellationToken ct)
    {
        var offset = PatientDeviceUsage.PossibleOffset(model.UtcOffset)
            ?? timestamp.WrittenOffsetMinutes();
        if (offset is null)
            _clock ??= await deviceDates.ResolveAsync(ct);

        return PatientDeviceUsage.LocalDate(model.Timestamp, offset, _clock);
    }
}
