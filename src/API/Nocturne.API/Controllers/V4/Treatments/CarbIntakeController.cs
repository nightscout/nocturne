using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Treatments;

/// <summary>
/// Carbohydrate intakes. List, read, create (one or in bulk), update and delete carb intakes. List
/// deleted carb intakes and restore them. Delete a carb intake by its data source and sync identifier.
/// </summary>
/// <remarks>
/// Standard V4 CRUD operations via <see cref="V4CrudControllerBase{TModel,TCreateRequest,TUpdateRequest,TRepository}"/>.
/// Every intake a read, update, bulk create or restore returns carries <see cref="CarbIntake.FoodType"/>,
/// read from its food lines, except when the enrichment of a committed write fails (see
/// <see cref="V4ReadOnlyControllerBase{TModel,TRepository}.OnBeforeReturnAsync"/>). Create answers with the
/// intake as stored.
///
/// On update, <see cref="V4RecordBase.LegacyId"/>, <see cref="V4RecordBase.CreatedAt"/> and
/// <see cref="V4RecordBase.AdditionalProperties"/> are preserved from the existing record.
/// <see cref="V4RecordBase.CorrelationId"/> falls back to the existing value if the request does not
/// supply one.
///
/// The food lines of an intake and meals are <see cref="NutritionController"/>.
/// </remarks>
/// <seealso cref="ICarbIntakeRepository"/>
/// <seealso cref="CarbIntake"/>
/// <seealso cref="CreateCarbIntakeRequest"/>
/// <seealso cref="UpdateCarbIntakeRequest"/>
[ApiController]
[System.ComponentModel.DisplayName("Carb Intakes")]
[Tags("Treatments")]
[Route("api/v4/nutrition/carbs")]
[RequireScope(Scope.TreatmentsRead)]
[Produces("application/json")]
[ClearsTenantCache(TenantCacheFamily.Statistics)]
public class CarbIntakeController(
    ICarbIntakeRepository repo, ITreatmentFoodService treatmentFoodService, FoodLogCarbHolds foodLogHolds)
    : V4CrudControllerBase<CarbIntake, CreateCarbIntakeRequest, UpdateCarbIntakeRequest, ICarbIntakeRepository>(repo)
{
    /// <inheritdoc/>
    /// <remarks>Carb intakes are treatments; the legacy equivalent is a v1 carb treatment.</remarks>
    public override string WriteScope => Scope.TreatmentsReadWrite;

    /// <inheritdoc/>
    protected override V4BulkNaming BulkNaming => new("Carb intake", "intakes");

    /// <inheritdoc/>
    protected override bool MintsGroup => true;

    /// <summary>
    /// Lists carb intakes with pagination, optional date range, device, and source filtering. `sort`
    /// is `timestamp_asc` (oldest first) or `timestamp_desc` (newest first, the default). `limit` is
    /// capped at a maximum page size, and a `from`/`to` range wider than the maximum span is rejected
    /// with `400 Bad Request`. `pagination.total` is returned only when `includeTotal` is `true`, or
    /// when a first page shorter than `limit` carries its own length; `includeTotal` counts the records
    /// the same filters match.
    ///
    /// Two sources can report one carb intake, for example an app and a pump. Nocturne lists one of the records and hides the
    /// others, which count nowhere. With `includeCopies`, each carb intake names the records hidden behind it in `hiddenCopies`,
    /// oldest first, also those outside `from` and `to`. Nocturne took these for the same carbs. That is a guess from the time
    /// and the amount. The records, the pages and the total are the same with and without `includeCopies`.
    /// </summary>
    /// <param name="from">Inclusive start of the date range filter.</param>
    /// <param name="to">Inclusive end of the date range filter.</param>
    /// <param name="limit">Maximum number of records to return. Defaults to `100`.</param>
    /// <param name="offset">Number of records to skip for pagination. Defaults to `0`.</param>
    /// <param name="sort">Sort order for results by timestamp. Defaults to `timestamp_desc`.</param>
    /// <param name="device">Optional filter to restrict results to a specific device.</param>
    /// <param name="source">Optional filter to restrict results to a specific data source.</param>
    /// <param name="includeTotal">Count every record the filters match and return it as `pagination.total`. Defaults to `false`.</param>
    /// <param name="includeCopies">Name the hidden copies of each carb intake in `hiddenCopies`. Defaults to `false`.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(PaginatedResponse<CarbIntake>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public Task<ActionResult<PaginatedResponse<CarbIntake>>> GetAll(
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
    public override Task<ActionResult<PaginatedResponse<CarbIntake>>> GetAll(
        DateTime? from, DateTime? to, int limit = 100, int offset = 0, string sort = "timestamp_desc",
        string? device = null, string? source = null, bool includeTotal = false,
        CancellationToken ct = default)
        => GetAll(from, to, limit, offset, sort, device, source, includeTotal, includeCopies: false, ct);

    /// <summary>
    /// Retrieves a single carb intake by its unique identifier, also one that is hidden as a copy of another. With
    /// `includeCopies`, a listed carb intake names the records hidden behind it in `hiddenCopies`, and a hidden one names the
    /// carb intake that is listed in its place in `shownAsId`. Nocturne took these for the same carbs. That is a guess from the
    /// time and the amount.
    /// </summary>
    /// <param name="id">The unique identifier of the carb intake.</param>
    /// <param name="includeCopies">Fill `hiddenCopies` and `shownAsId`. Defaults to `false`.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>Returns `404 Not Found` if no carb intake with the given <paramref name="id"/> exists.</remarks>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(CarbIntake), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<ActionResult<CarbIntake>> GetById(Guid id, [FromQuery] bool includeCopies = false, CancellationToken ct = default)
        => base.GetById(id, ct).NamingCopiesAsync(Repository, includeCopies, ct);

    /// <summary>The base action, withdrawn so the overload with <c>includeCopies</c> is the only route.</summary>
    [NonAction]
    public override Task<ActionResult<CarbIntake>> GetById(Guid id, CancellationToken ct = default)
        => GetById(id, includeCopies: false, ct);

    /// <inheritdoc/>
    /// <remarks>
    /// An edit of the carbs, fat, protein or time of a food log's intake that loops read takes it out of what
    /// they read at once (<see cref="FoodLogCarbHolds"/>): the answer is the held copy, under its new id.
    /// </remarks>
    protected override async Task<ObjectResult?> OnBeforeUpdateAsync(
        CarbIntake model, UpdateCarbIntakeRequest request, CarbIntake existing, CancellationToken ct)
    {
        if (!FoodLogCarbHolds.IsServed(existing) || !FoodLogCarbHolds.EditsTheEntry(existing, model))
            return null;

        if (await foodLogHolds.HoldAsync(existing, model, WriteOrigin.Live, ct) is not { } held)
            return Problem(
                statusCode: StatusCodes.Status409Conflict, title: "Conflict", detail: "The carb entry was changed or deleted meanwhile.");

        TenantCacheWriteFootprint.Of(HttpContext)?.AddRange([existing.Timestamp, held.Timestamp]);
        await EnrichCommittedAsync([held], ct);
        return Ok(held);
    }

    /// <inheritdoc/>
    protected override Task OnBeforeReturnAsync(IReadOnlyCollection<CarbIntake> records, CancellationToken ct)
        => treatmentFoodService.ApplyFoodTypesAsync(records, ct);

    protected override CarbIntake MapCreateToModel(CreateCarbIntakeRequest request) => new CarbIntake
    {
        Carbs = request.Carbs,
        SyncIdentifier = request.SyncIdentifier,
        CarbTime = request.CarbTime,
        AbsorptionTime = request.AbsorptionTime,
        FatGrams = request.FatGrams,
        ProteinGrams = request.ProteinGrams,
        CorrelationId = request.CorrelationId,
    }.WithHeaderFrom(request);

    protected override CarbIntake MapUpdateToModel(Guid id, UpdateCarbIntakeRequest request, CarbIntake existing) => new CarbIntake
    {
        Id = id,
        Carbs = request.Carbs,
        CarbTime = request.CarbTime,
        AbsorptionTime = request.AbsorptionTime,
        FatGrams = request.FatGrams,
        ProteinGrams = request.ProteinGrams,
        CorrelationId = request.CorrelationId ?? existing.CorrelationId,
        LegacyId = existing.LegacyId,
        CreatedAt = existing.CreatedAt,
        AdditionalProperties = existing.AdditionalProperties,
    }.WithHeaderFrom(request);

    /// <inheritdoc/>
    protected override UpdateCarbIntakeRequest StoredAsRequest(CarbIntake stored) => new()
    {
        Timestamp = stored.Timestamp,
        UtcOffset = stored.UtcOffset,
        Device = stored.Device,
        App = stored.App,
        DataSource = stored.DataSource,
        Carbs = stored.Carbs,
        CarbTime = stored.CarbTime,
        AbsorptionTime = stored.AbsorptionTime,
        FatGrams = stored.FatGrams,
        ProteinGrams = stored.ProteinGrams,
    };

    /// <summary>
    /// Delete a carb intake by its external sync identifier (dataSource + syncIdentifier pair).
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

        var repository = Repository;
        var deleted = await this.AnnouncingRowsAsync(
            typeof(CarbIntake),
            async () => await repository.FindBySyncIdentifierAsync(dataSource, syncIdentifier, ct) is { } stored ? [stored.Id] : [],
            () => repository.DeleteBySyncIdentifierAsync(dataSource, syncIdentifier, WriteOrigin.Live, ct), ct);
        return deleted > 0 ? NoContent() : NotFound();
    }

    /// <summary>
    /// Withdraw your own copy of a carb intake, found by its external sync identifier (dataSource + syncIdentifier pair).
    /// </summary>
    /// <remarks>
    /// Use this when another source also reported the same carb intake, for example the pump. Only the record with this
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

        var withdrawn = await this.AnnouncingRowsAsync(
            typeof(CarbIntake),
            async () => await Repository.FindBySyncIdentifierAsync(dataSource, syncIdentifier, ct) is { } stored ? [stored.Id] : [],
            () => Repository.WithdrawBySyncIdentifierAsync(dataSource, syncIdentifier, WriteOrigin.Live, ct), ct);
        return withdrawn > 0 ? NoContent() : NotFound();
    }
}
