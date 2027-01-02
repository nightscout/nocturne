using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Controllers.V4.Base;

/// <summary>
/// Base controller for CRUD V4 API endpoints, extending <see cref="V4ReadOnlyControllerBase{TModel, TRepository}"/>
/// with create, update, and delete operations.
/// </summary>
/// <typeparam name="TModel">The V4 domain model type, must implement <see cref="IV4Record"/>.</typeparam>
/// <typeparam name="TCreateRequest">The request DTO type for creating records.</typeparam>
/// <typeparam name="TUpdateRequest">The request DTO type for updating records.</typeparam>
/// <typeparam name="TRepository">The repository interface, must implement <see cref="IV4Repository{TModel}"/>.</typeparam>
/// <remarks>
/// Derived controllers must implement <see cref="MapCreateToModel"/> and <see cref="MapUpdateToModel"/>
/// to map request DTOs to domain models. The <see cref="OnAfterCreateAsync"/> hook allows
/// post-creation side effects (e.g., alert evaluation).
/// Create and update methods are annotated with <see cref="RemoteFormAttribute"/>;
/// delete uses <see cref="RemoteCommandAttribute"/>.
/// Every write action is gated on <see cref="WriteScope"/>, which derived controllers must declare.
/// A derived controller whose records feed a cache the repositories do not clear (statistics,
/// eHbA1c) names it with <see cref="ClearsTenantCacheAttribute"/>; the write actions record their
/// timestamps in the request's <see cref="TenantCacheWriteFootprint"/> when it has one.
/// </remarks>
/// <seealso cref="V4ReadOnlyControllerBase{TModel, TRepository}"/>
/// <seealso cref="IV4Record"/>
/// <seealso cref="IV4Repository{TModel}"/>
/// <seealso cref="RequireDeclaredWriteScopeAttribute"/>
[SendsTreatmentsUpstream]
public abstract class V4CrudControllerBase<TModel, TCreateRequest, TUpdateRequest, TRepository>(TRepository repository)
    : V4ReadOnlyControllerBase<TModel, TRepository>(repository), IWriteScopedController
    where TModel : class, IV4Record
    where TCreateRequest : class, IBulkUpsertRequest
    where TUpdateRequest : class
    where TRepository : IV4Repository<TModel>, IBulkCreateRepository<TModel>
{
    /// <summary>
    /// The OAuth readwrite scope for this controller's data category (see <see cref="Scope"/>),
    /// required by every write action. Abstract so a new V4 CRUD controller cannot ship without
    /// declaring one: the class-level <c>[Authorize]</c> is satisfied by read-only credentials
    /// (guest links, follower and public-share grants), which must not be able to write.
    /// </summary>
    public abstract string WriteScope { get; }

    /// <summary>
    /// How <see cref="CreateBulk"/> names this controller's records when it rejects a payload.
    /// </summary>
    protected abstract V4BulkNaming BulkNaming { get; }

    /// <summary>
    /// The clock a write of this controller's records is refused by when it is dated past
    /// <see cref="FutureDatedReadings.Margin"/>. Null for a type whose dates have no such limit.
    /// </summary>
    protected virtual TimeProvider? FutureDatedClock => null;

    /// <summary>
    /// Whether a created record that names no group gets a <see cref="IV4Record.CorrelationId"/> of its own, so
    /// that a later record can join it.
    /// </summary>
    protected virtual bool MintsGroup => false;

    /// <summary>
    /// Maps a create request DTO to the domain model.
    /// </summary>
    /// <param name="request">The create request DTO.</param>
    /// <returns>A new <typeparamref name="TModel"/> instance populated from the request.</returns>
    protected abstract TModel MapCreateToModel(TCreateRequest request);

    /// <summary>
    /// Maps an update request DTO to the domain model, preserving immutable fields from the existing record.
    /// </summary>
    /// <param name="id">The record ID being updated.</param>
    /// <param name="request">The update request DTO.</param>
    /// <param name="existing">The existing record from the database.</param>
    /// <returns>A <typeparamref name="TModel"/> instance with updated fields.</returns>
    protected abstract TModel MapUpdateToModel(Guid id, TUpdateRequest request, TModel existing);

    /// <summary>
    /// The update request that would leave <paramref name="stored"/> as it is, whose fields an
    /// <see cref="IStatesUnchanged"/> request takes for those it did not change. A field whose absence keeps the stored
    /// value is left out. Every controller of such a request has one.
    /// </summary>
    protected virtual TUpdateRequest StoredAsRequest(TModel stored) =>
        throw new NotSupportedException($"{GetType().Name} does not read unchanged fields.");

    /// <summary>The fields of an update request that are kept or changed as one (<see cref="UnchangedFields.Keep{TRequest}"/>).</summary>
    protected virtual IReadOnlyList<string[]> FieldsTogether => [];

    /// <summary>
    /// Creates a new record and returns it with a `Location` header pointing to the created resource.
    /// A request with no `Timestamp` is rejected with `400 Bad Request`. A record whose
    /// `(dataSource, syncIdentifier)` is held by a record the owner deleted is refused with
    /// `409 Conflict`; restore the deleted record instead. Where the request takes a `recordId`, a create whose
    /// answer was lost can be sent again with the same `recordId` and `isRepeat`, and stores no second record.
    /// </summary>
    /// <param name="request">The data used to create the record.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// On success, responds with `201 Created` and a `Location` header containing the URL of the newly created record.
    ///
    /// A `recordId` that a deleted record, or a record the caller cannot reach, holds is refused with `409 Conflict`.
    ///
    /// A record whose `(dataSource, syncIdentifier)` is held by a record the owner deleted is
    /// refused with `409 Conflict` — deleting a record stops that record's source from
    /// re-uploading it. Restore it from `GET deleted` instead.
    ///
    /// A credential limited to the last 24 hours is refused with `409 Conflict` when the pair is held by
    /// a record older than that and the request would move the record into the last 24 hours.
    /// </remarks>
    [HttpPost]
    [RemoteForm]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public virtual async Task<ActionResult<TModel>> Create([FromBody] TCreateRequest request, CancellationToken ct = default)
    {
        var model = MapCreateToModel(request);
        var once = request is IRepeatableCreateRequest { RecordId: not null } repeatable ? repeatable : null;
        TModel? repeated = null;
        if (once is not null)
        {
            model.Id = once.RecordId!.Value;
            repeated = once.IsRepeat ? await Repository.GetByIdAsync(model.Id, ct) : null;
            model.CorrelationId ??= repeated?.CorrelationId;
        }
        await MintGroupsAsync([model], ct);

        if (FutureDatedProblem([model]) is { } futureDated)
            return futureDated;
        if (await OnBeforeCreateAsync(model, request, ct) is { } result)
            return result;

        var footprint = TenantCacheWriteFootprint.Of(HttpContext);
        await RecordUpsertTargetsAsync(footprint, [model], ct);
        if (repeated is not null)
            footprint?.Add(repeated.Timestamp);
        Task<TModel> CreateOnceAsync() =>
            ((IRepeatableCreateRepository<TModel>)Repository).CreateOnceAsync(model, once.IsRepeat, WriteOrigin.Live, ct);
        var created = once is null ? await CreateRecordAsync(model, ct)
            : repeated is null ? await CreateOnceAsync()
            : await this.AnnouncingRowsAsync(typeof(TModel), [repeated.Id], CreateOnceAsync, ct, joins: model.CorrelationId);
        footprint?.Add(created.Timestamp);
        if (repeated is not null && repeated.CorrelationId != created.CorrelationId)
            HttpContext?.RequestServices?.GetService<IV4TreatmentWrites>()?.Regrouped(created, repeated.CorrelationId);
        created = await OnAfterCreateAsync(created, ct);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
    }

    /// <summary>
    /// Creates or updates many records in one request, and returns them. Each item's outcome is
    /// decided on its own. For types that upsert, an item carrying both `dataSource` and `syncIdentifier` updates
    /// the matching record in place, and an item whose pair is held by a deleted record is skipped;
    /// other types, and items without both fields, insert. An empty body, too many items, an item
    /// with no `timestamp`, an item with `syncIdentifier` but no `dataSource`, or an item that fails
    /// validation fails the whole request with `400 Bad Request` before anything is saved.
    /// </summary>
    /// <param name="requests">The records to write, at most 1000 of them.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Array semantics are per-item, not all-or-nothing. Of the types reachable here, boluses, carb
    /// intakes, basal injections, sensor glucose, notes, device events, BG checks and temp basals upsert on the sync key: an item
    /// carrying both `dataSource` and `syncIdentifier` updates in place the row already matched by
    /// that pair, and an item whose pair is held by a record the owner deleted is skipped. Every other
    /// type — calibrations, meter readings and bolus calculations — inserts, as does any item not
    /// carrying both halves of the pair.
    ///
    /// A credential limited to the last 24 hours cannot move an older record into them: such an
    /// item is left out, and a request that writes nothing because of it is refused with `409 Conflict`.
    ///
    /// The payload is validated as a whole — an empty body, more than the cap, an item with an unset
    /// `timestamp`, an item supplying `syncIdentifier` without `dataSource`, or an item any registered
    /// validator rejects, all fail the request with `400 Bad Request` before anything is persisted.
    ///
    /// On success, responds with `201 Created` and the written records.
    /// </remarks>
    [HttpPost("bulk")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public virtual async Task<ActionResult<TModel[]>> CreateBulk(
        [FromBody] IReadOnlyList<TCreateRequest> requests, CancellationToken ct = default)
    {
        var naming = BulkNaming;
        if (await this.ValidateBulkAsync(requests, naming.Subject, naming.Plural, ct) is { } invalid)
            return invalid;
        if (requests.Any(r => r is IRepeatableCreateRequest { RecordId: not null }))
            return this.BadRequestProblem("An item of a bulk create cannot have a recordId. Use dataSource and syncIdentifier.");

        var models = new List<TModel>(requests.Count);
        foreach (var request in requests)
            models.Add(MapCreateToModel(request));
        await MintGroupsAsync(models, ct);

        if (FutureDatedProblem(models, bulk: true) is { } futureDated)
            return futureDated;
        if (await OnBeforeBulkCreateAsync(models, requests, ct) is { } error)
            return error;

        var footprint = TenantCacheWriteFootprint.Of(HttpContext);
        await RecordUpsertTargetsAsync(footprint, models, ct);
        var written = await WriteBulkAsync(requests, models, ct);
        footprint?.AddRange(written.Select(w => w.Timestamp));
        var returned = await OnAfterBulkCreateAsync(written, ct);
        await EnrichCommittedAsync(returned, ct);
        return StatusCode(StatusCodes.Status201Created, returned);
    }

    /// <summary>
    /// Updates an existing record by ID and returns the updated record. Returns `404 Not Found` if
    /// the record does not exist, and `400 Bad Request` if the request has no `Timestamp`.
    /// </summary>
    /// <param name="id">The unique identifier of the record to update.</param>
    /// <param name="request">The data to apply to the existing record.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Returns `404 Not Found` if no record with the given <paramref name="id"/> exists.
    /// </remarks>
    [HttpPut("{id:guid}")]
    [RemoteForm]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public virtual Task<ActionResult<TModel>> Update(Guid id, [FromBody] TUpdateRequest request, CancellationToken ct = default) =>
        request is IStatesUnchanged { Unchanged: not null }
            ? RowsAsRead.WritingOverAsync(() => WriteUpdateAsync(id, request, ct))
            : WriteUpdateAsync(id, request, ct);

    private async Task<ActionResult<TModel>> WriteUpdateAsync(Guid id, TUpdateRequest request, CancellationToken ct)
    {
        var existing = await Repository.GetByIdAsync(id, ct);
        if (existing is null)
            return NotFound();
        if (request is IStatesUnchanged { Unchanged: { } unchanged } && await KeepUnchangedAsync(request, unchanged, existing, ct) is { } refused)
            return refused;

        var model = MapUpdateToModel(id, request, existing);

        if (FutureDatedProblem([model]) is { } futureDated)
            return futureDated;
        if (await OnBeforeUpdateAsync(model, request, existing, ct) is { } result)
            return result;

        try
        {
            var updated = await this.AnnouncingRowsAsync(
                typeof(TModel), [id], () => UpdateRecordAsync(existing, model, ct), ct, joins: model.CorrelationId);
            if (existing.CorrelationId != updated.CorrelationId)
                HttpContext?.RequestServices?.GetService<IV4TreatmentWrites>()?.Regrouped(updated, existing.CorrelationId);
            TenantCacheWriteFootprint.Of(HttpContext)?.AddRange([existing.Timestamp, updated.Timestamp]);
            await EnrichCommittedAsync([updated], ct);
            return Ok(updated);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Gives the unchanged fields of <paramref name="request"/> what <paramref name="stored"/> holds, and refuses a
    /// record the two do not make together.
    /// </summary>
    private async Task<ObjectResult?> KeepUnchangedAsync(
        TUpdateRequest request, IReadOnlyList<string> unchanged, TModel stored, CancellationToken ct)
    {
        if (UnchangedFields.UnknownIn<TUpdateRequest>(unchanged).Any())
            return this.BadRequestProblem("unchanged names a field that this request does not have.");

        UnchangedFields.Keep(request, StoredAsRequest(stored), unchanged, FieldsTogether);
        return await this.ValidateEachAsync([request], BulkNaming.Subject, ct);
    }

    /// <summary>Deletes a record by ID.</summary>
    /// <param name="id">The unique identifier of the record to delete.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>Returns `204 No Content` on success, or `404 Not Found` if no record with the given <paramref name="id"/> exists.</remarks>
    [HttpDelete("{id:guid}")]
    [RemoteCommand]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public virtual async Task<ActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        try
        {
            await this.AnnouncingRowsAsync(typeof(TModel), [id], async () =>
            {
                await DeleteRecordAsync(id, ct);
                return true;
            }, ct);
            return NoContent();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Creates the record, or updates the one its sync key names. Override where the write reaches further than the repository.
    /// </summary>
    protected virtual Task<TModel> CreateRecordAsync(TModel model, CancellationToken ct) =>
        Repository.CreateAsync(model, WriteOrigin.Live, ct);

    /// <summary>
    /// Writes <paramref name="model"/> onto <paramref name="existing"/>. Override where the write reaches further than the
    /// repository.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No live record has the id.</exception>
    protected virtual Task<TModel> UpdateRecordAsync(TModel existing, TModel model, CancellationToken ct) =>
        Repository.UpdateAsync(existing.Id, model, WriteOrigin.Live, ct);

    /// <summary>
    /// Deletes the record. Override where the delete reaches further than the repository.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No live record has the id.</exception>
    protected virtual Task DeleteRecordAsync(Guid id, CancellationToken ct) =>
        Repository.DeleteAsync(id, WriteOrigin.Live, ct);

    /// <summary>
    /// Lists soft-deleted records available for restoration, ordered by deletion date (newest
    /// first). Needs write access, not only read access, and is refused to read-only credentials
    /// such as a public share link.
    /// </summary>
    /// <param name="limit">Maximum number of records to return. Defaults to `100`.</param>
    /// <param name="offset">Number of records to skip for pagination. Defaults to `0`.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Gated on the write scope although it reads: the recycle bin exists to feed
    /// <see cref="Restore"/>, and records the owner deleted must not be enumerable by
    /// read-only credentials — in particular the anonymous public-share principal, which
    /// satisfies the class-level category read gate.
    /// </remarks>
    [HttpGet("deleted")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public virtual async Task<ActionResult<PaginatedResponse<TModel>>> ListDeleted(
        [FromQuery] int limit = 100, [FromQuery] int offset = 0,
        CancellationToken ct = default)
    {
        limit = V4ReadLimits.ClampLimit(limit);
        offset = V4ReadLimits.ClampOffset(offset);

        var data = (await Repository.GetDeletedAsync(limit, offset, ct)).ToList();
        await OnBeforeReturnAsync(data, ct);
        var total = await Repository.CountDeletedAsync(ct);
        return Ok(new PaginatedResponse<TModel> { Data = data, Pagination = new PaginationInfo(limit, offset, total) });
    }

    /// <summary>
    /// Restores a soft-deleted record by ID. Returns `404 Not Found` if no soft-deleted record has
    /// the ID. A record whose legacy id or `(dataSource, syncIdentifier)` is now held by a live
    /// record is refused with `409 Conflict` and stays deleted. The answer does not say whether lists
    /// show the record; `hidden` of the bulk restore does.
    /// </summary>
    /// <param name="id">The unique identifier of the soft-deleted record.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Returns `200 OK` with the restored record, or `404 Not Found` if no soft-deleted record with the given <paramref name="id"/> exists.
    ///
    /// A record whose legacy id or `(dataSource, syncIdentifier)` is now held by a live record is
    /// refused with `409 Conflict` and stays deleted: a newer version of it exists, and a restore
    /// never replaces it.
    /// </remarks>
    [HttpPost("{id:guid}/restore")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public virtual async Task<ActionResult<TModel>> Restore(Guid id, CancellationToken ct = default)
    {
        try
        {
            var restored = await this.AnnouncingRowsAsync(
                typeof(TModel), [id], () => Repository.RestoreAsync(id, WriteOrigin.Live, ct), ct);
            TenantCacheWriteFootprint.Of(HttpContext)?.Add(restored.Timestamp);
            await OnAfterRestoreAsync(restored, ct);
            await EnrichCommittedAsync([restored], ct);
            return Ok(restored);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Restores multiple soft-deleted records by their IDs. IDs that match no soft-deleted record
    /// are ignored. A record left deleted because a live record holds its key is listed in
    /// `conflicts`; the rest of the batch is still restored. A restored record that lists do not show,
    /// because they already show another copy of it, is listed in `hidden`. If a live record
    /// takes one of those keys while the batch is saving, nothing is restored and the request is
    /// refused with `409 Conflict`.
    /// </summary>
    /// <param name="ids">The unique identifiers of the soft-deleted records.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Returns `200 OK` with the restored records in `restored`. IDs that don't match a soft-deleted
    /// record are silently ignored. IDs left deleted per <see cref="BulkRestoreResult{T}.Conflicts"/>
    /// are listed in `conflicts`; the rest of the batch is still restored. Restored records that lists
    /// do not show, per <see cref="BulkRestoreResult{T}.Hidden"/>, are listed in `hidden`. If a live
    /// record takes one of those keys while the batch is being saved, the whole batch stays deleted and
    /// the request is refused with `409 Conflict`.
    /// </remarks>
    [HttpPost("restore")]
    [RemoteCommand]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public virtual async Task<ActionResult<BulkRestoreResult<TModel>>> BulkRestore(
        [FromBody] Guid[] ids, CancellationToken ct = default)
    {
        var result = await this.AnnouncingRowsAsync(
            typeof(TModel), ids, () => Repository.BulkRestoreAsync(ids, WriteOrigin.Live, ct), ct);
        TenantCacheWriteFootprint.Of(HttpContext)?.AddRange(result.Restored.Select(r => r.Timestamp));
        foreach (var restored in result.Restored)
            await OnAfterRestoreAsync(restored, ct);
        await EnrichCommittedAsync([.. result.Restored], ct);
        return Ok(result);
    }

    /// <summary>
    /// Runs <see cref="V4ReadOnlyControllerBase{TModel, TRepository}.OnBeforeReturnAsync"/> for an action
    /// that has already committed its write, and logs a failure of it instead of throwing.
    /// </summary>
    /// <param name="records">The records the action returns.</param>
    /// <param name="ct">Cancellation token. A cancellation of the request is not swallowed.</param>
    protected Task EnrichCommittedAsync(IReadOnlyCollection<TModel> records, CancellationToken ct)
        => CommittedWriteEnrichment.RunAsync(this, records, () => OnBeforeReturnAsync(records, ct), ct);

    /// <summary>
    /// A 400 when a record is dated past the margin of <see cref="FutureDatedClock"/>, naming the first
    /// such item of a bulk payload. A V4 write is refused whole, as for any item that fails validation.
    /// </summary>
    private ObjectResult? FutureDatedProblem(IReadOnlyList<TModel> models, bool bulk = false)
    {
        if (FutureDatedClock?.GetUtcNow().UtcDateTime is not { } now)
            return null;

        for (var i = 0; i < models.Count; i++)
        {
            if (FutureDatedReadings.IsRefused(models[i].Timestamp, now))
                return this.BadRequestProblem(bulk
                    ? $"{BulkNaming.Subject} at index {i} is invalid: Timestamp: {FutureDatedReadings.Message}"
                    : FutureDatedReadings.Message);
        }

        return null;
    }

    /// <summary>
    /// Gives each of <paramref name="models"/> that names no group one of its own (<see cref="MintsGroup"/>). A record
    /// sent again by its sync key stays without one: it says nothing of its group, so the stored row keeps the one it
    /// is in, with what a person added to it.
    /// </summary>
    private async Task MintGroupsAsync(IReadOnlyCollection<TModel> models, CancellationToken ct)
    {
        if (!MintsGroup || models.Where(m => m.CorrelationId is null).ToList() is not { Count: > 0 } unnamed)
            return;

        var stored = Repository is ISyncKeyedRepository<TModel> keyed
            ? (await keyed.OfStoredGroupsAsync(unnamed, ct)).ToHashSet(ReferenceEqualityComparer.Instance)
            : [];
        foreach (var model in unnamed.Where(m => !stored.Contains(m)))
            model.CorrelationId = Guid.CreateVersion7();
    }

    /// <summary>
    /// Records in <paramref name="footprint"/> the stored timestamps of the rows a create of
    /// <paramref name="models"/> will move, for a type whose creates upsert on the sync key.
    /// </summary>
    private async Task RecordUpsertTargetsAsync(
        TenantCacheWriteFootprint? footprint, IReadOnlyCollection<TModel> models, CancellationToken ct)
    {
        if (footprint is not null && Repository is ISyncKeyedRepository<TModel> keyed)
            footprint.AddRange(await keyed.GetUpsertTargetTimestampsAsync(models, ct));
    }

    /// <summary>
    /// Hook called after a record is successfully created. Override to add post-creation side effects
    /// such as alert evaluation or SignalR broadcasting.
    /// </summary>
    /// <param name="created">The newly created record.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The record, potentially enriched by the hook.</returns>
    protected virtual Task<TModel> OnAfterCreateAsync(TModel created, CancellationToken ct) => Task.FromResult(created);

    /// <summary>
    /// Hook called once a create request has mapped and cleared the timestamp guard, and before it
    /// persists. Override to enrich or attribute the record, mutating <paramref name="model"/> in place.
    /// </summary>
    /// <param name="model">The mapped record.</param>
    /// <param name="request">The inbound request, for the fields the domain model does not carry.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// <c>null</c> to persist, or a result that is returned to the caller verbatim in place of the
    /// write. That is usually a problem rejecting the request, but it may equally be a success
    /// result standing in for the create — an idempotent upsert answering with the record it
    /// already holds, say.
    /// </returns>
    protected virtual Task<ObjectResult?> OnBeforeCreateAsync(TModel model, TCreateRequest request, CancellationToken ct)
        => Task.FromResult<ObjectResult?>(null);

    /// <summary>
    /// Hook called once an update request has mapped and cleared the timestamp guard, and before it
    /// persists. Override to enrich or attribute the record, mutating <paramref name="model"/> in place.
    /// </summary>
    /// <param name="model">The mapped record.</param>
    /// <param name="request">The inbound request, for the fields the domain model does not carry.</param>
    /// <param name="existing">The stored record this update replaces.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// <c>null</c> to persist, or a result that is returned to the caller verbatim in place of the
    /// write. That is usually a problem rejecting the request, but it may equally be a success
    /// result standing in for the update.
    /// </returns>
    protected virtual Task<ObjectResult?> OnBeforeUpdateAsync(TModel model, TUpdateRequest request, TModel existing, CancellationToken ct)
        => Task.FromResult<ObjectResult?>(null);

    /// <summary>
    /// Hook called once a bulk payload has mapped and before it persists. Override to enrich or
    /// attribute the batch in one pass, mutating <paramref name="models"/> in place.
    /// </summary>
    /// <remarks>
    /// An override that needs the same work <see cref="OnBeforeCreateAsync"/> does per item should
    /// call it in a loop rather than keep a second copy — unless the work has a batch form, as device
    /// attribution does in <see cref="Services.Devices.PatientDeviceAttribution.ApplyManyAsync"/>,
    /// where one pass for the payload is the point of the endpoint.
    /// </remarks>
    /// <param name="models">The mapped records, positionally aligned with <paramref name="requests"/>.</param>
    /// <param name="requests">The inbound requests, for the fields the domain model does not carry.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A problem result rejecting the whole request, or <c>null</c> to persist.</returns>
    protected virtual Task<ObjectResult?> OnBeforeBulkCreateAsync(
        IReadOnlyList<TModel> models, IReadOnlyList<TCreateRequest> requests, CancellationToken ct)
        => Task.FromResult<ObjectResult?>(null);

    /// <summary>
    /// Persists a validated, mapped bulk payload. The default writes every model in one
    /// <see cref="IBulkCreateRepository{TRecord}.BulkCreateAsync"/>. Override where the items must be
    /// written in an order of their own, or where an item is not a create.
    /// </summary>
    /// <remarks>
    /// <see cref="CreateBulk"/> has already validated the payload and run <see cref="OnBeforeBulkCreateAsync"/>,
    /// and goes on to record the write footprint, run <see cref="OnAfterBulkCreateAsync"/> and enrich the
    /// result, so an override owns only the write.
    /// </remarks>
    /// <param name="requests">The inbound requests, positionally aligned with <paramref name="models"/>.</param>
    /// <param name="models">The mapped records, one per request, whatever the request asks for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Every record the write persisted or changed. Each one, created or changed, then runs
    /// <see cref="OnAfterCreateAsync"/> through <see cref="OnAfterBulkCreateAsync"/>.
    /// </returns>
    protected virtual async Task<TModel[]> WriteBulkAsync(
        IReadOnlyList<TCreateRequest> requests, IReadOnlyList<TModel> models, CancellationToken ct)
        => [.. await StoreRefusal.LeaveOutClampRefusalsAsync(
            models, async batch => await Repository.BulkCreateAsync(batch, WriteOrigin.Live, ct))];

    /// <summary>
    /// Hook called after a bulk create. Runs <see cref="OnAfterCreateAsync"/> once per written record,
    /// so a per-record side effect fires exactly as often as it would through <see cref="Create"/>.
    /// Override where the effect is batch-wide rather than per-record.
    /// </summary>
    /// <param name="written">The records as persisted.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The records, potentially enriched by the hook.</returns>
    protected virtual async Task<TModel[]> OnAfterBulkCreateAsync(TModel[] written, CancellationToken ct)
    {
        for (var i = 0; i < written.Length; i++)
            written[i] = await OnAfterCreateAsync(written[i], ct);

        return written;
    }

    /// <summary>
    /// Hook called after a record is restored. Override to add post-restore side effects
    /// such as SignalR broadcasting.
    /// </summary>
    /// <param name="restored">The restored record.</param>
    /// <param name="ct">Cancellation token.</param>
    protected virtual Task OnAfterRestoreAsync(TModel restored, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// The refusal a delete by sync identifier answers when either half of the pair is empty,
    /// or null when both are present.
    /// </summary>
    /// <param name="dataSource">The uploader's data source.</param>
    /// <param name="syncIdentifier">The record's id within that source.</param>
    protected ActionResult? SyncIdentifierRefusal(string? dataSource, string? syncIdentifier) =>
        string.IsNullOrEmpty(dataSource) || string.IsNullOrEmpty(syncIdentifier)
            ? this.BadRequestProblem("dataSource and syncIdentifier are required")
            : null;
}
