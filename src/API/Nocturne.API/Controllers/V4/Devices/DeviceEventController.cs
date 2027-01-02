using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Devices;
using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Controllers.V4.Devices;

/// <summary>
/// Device events for consumable and hardware changes, such as site changes, sensor starts and
/// changes, reservoir changes, and battery changes. List, read, create (one or in bulk), update and
/// delete events. List deleted events and restore them. Delete an event by its data source and sync
/// identifier.
/// </summary>
/// <remarks>
/// Standard V4 CRUD operations via <see cref="V4CrudControllerBase{TModel,TCreateRequest,TUpdateRequest,TRepository}"/>.
/// Device events record consumable changes and hardware lifecycle events such as
/// site changes (CAGE), sensor starts/changes (SAGE), reservoir changes (IAGE),
/// and battery changes (BAGE). These records feed the <see cref="DeviceAgeController"/>
/// calculations via <see cref="IDeviceAgeService"/>.
///
/// Create and update use the same <see cref="UpsertDeviceEventRequest"/> shape. On update,
/// the immutable fields <see cref="V4RecordBase.CorrelationId"/>, <see cref="V4RecordBase.LegacyId"/>,
/// <see cref="V4RecordBase.CreatedAt"/>, <see cref="DeviceEvent.SyncIdentifier"/>, and
/// <see cref="V4RecordBase.AdditionalProperties"/> are preserved from the existing record,
/// as are <see cref="DeviceEvent.DeviceId"/> and <see cref="DeviceEvent.PatientDeviceId"/>
/// when the request carries no explicit <c>patientDeviceId</c>.
/// </remarks>
/// <seealso cref="PatientDeviceAttribution"/>
/// <seealso cref="IDeviceEventRepository"/>
/// <seealso cref="DeviceEvent"/>
/// <seealso cref="UpsertDeviceEventRequest"/>
/// <seealso cref="DeviceAgeController"/>
[ApiController]
[System.ComponentModel.DisplayName("Device Events")]
[Tags("Devices")]
[Route("api/v4/observations/device-events")]
[RequireScope(Scope.DevicesRead)]
[Produces("application/json")]
[ClearsTenantCache(TenantCacheFamily.Statistics)]
public class DeviceEventController(
    IDeviceEventRepository repo,
    IPatientDeviceRepository patientDevices,
    IPatientDeviceStamper deviceStamper,
    ITreatmentService treatments)
    : V4CrudControllerBase<DeviceEvent, UpsertDeviceEventRequest, UpsertDeviceEventRequest, IDeviceEventRepository>(repo)
{
    /// <inheritdoc/>
    /// <remarks>
    /// Device events record hardware lifecycle (site/sensor/reservoir/battery changes) and sit under
    /// the <c>devices.read</c> share category, so they follow devices rather than the treatments
    /// category their legacy event types came from.
    /// </remarks>
    public override string WriteScope => Scope.DevicesReadWrite;

    /// <inheritdoc/>
    protected override V4BulkNaming BulkNaming => new("Device event", "events");

    /// <summary>
    /// Lists device events. Adds optional <c>patientDeviceId</c> and <c>eventType</c> filters on top of the
    /// base list surface: <c>patientDeviceId</c> keeps only events linked to that registered device, and
    /// <c>eventType</c> keeps only events of the given types (repeat the parameter for several). An unknown
    /// <c>eventType</c> or a malformed <c>patientDeviceId</c> is rejected with `400 Bad Request`.
    /// `pagination.total` counts the events the same filters match.
    /// </summary>
    /// <remarks>
    /// The base <see cref="V4ReadOnlyControllerBase{TModel, TRepository}.GetAll"/> signature is shared by
    /// every V4 read controller and cannot carry these parameters, so this overload is the routed action and
    /// the base one is withdrawn by <see cref="GetAll(DateTime?, DateTime?, int, int, string, string?, string?, bool, CancellationToken)"/>.
    /// </remarks>
    /// <param name="from">Inclusive start of the date range filter.</param>
    /// <param name="to">Inclusive end of the date range filter.</param>
    /// <param name="limit">Maximum number of records to return. Defaults to `100`.</param>
    /// <param name="offset">Number of records to skip for pagination. Defaults to `0`.</param>
    /// <param name="sort">Sort order for results by timestamp. Defaults to `timestamp_desc`.</param>
    /// <param name="device">Optional filter to restrict results to a specific device.</param>
    /// <param name="source">Optional filter to restrict results to a specific data source.</param>
    /// <param name="includeTotal">Count every record the filters match and return it as `pagination.total`. Defaults to `false`.</param>
    /// <param name="patientDeviceId">Optional filter to restrict results to events linked to this registered device.</param>
    /// <param name="eventType">Optional filter to restrict results to events of any of these types.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType(typeof(PaginatedResponse<DeviceEvent>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PaginatedResponse<DeviceEvent>>> GetAll(
        [FromQuery] DateTime? from, [FromQuery] DateTime? to,
        [FromQuery] int limit = 100, [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        [FromQuery] string? device = null, [FromQuery] string? source = null,
        [FromQuery] bool includeTotal = false,
        [FromQuery] Guid? patientDeviceId = null,
        [FromQuery] DeviceEventType[]? eventType = null,
        CancellationToken ct = default)
    {
        if (PrepareListQuery(from, to, sort, ref limit, ref offset, out var descending) is { } error)
            return error;

        var data = (await Repository.GetAsync(from, to, device, source, limit, offset, descending,
            patientDeviceId: patientDeviceId, eventTypes: eventType, ct: ct)).ToList();
        var pagination = await PaginationInfo.ForPageAsync(limit, offset, data.Count, includeTotal,
            () => Repository.CountAsync(from, to, device, source, patientDeviceId, eventType, ct));
        return Ok(new PaginatedResponse<DeviceEvent> { Data = data, Pagination = pagination });
    }

    /// <summary>
    /// Lists the device events in a range that renew a sensor, site, reservoir or pump battery, oldest
    /// first, each with what it renews. An event that renews nothing is left out.
    /// </summary>
    /// <remarks>
    /// What an event renews is served here and not on <see cref="DeviceEvent"/>, which is also the
    /// response to an upload: an uploader built on an older generated Java SDK throws on a response
    /// field it does not know. `limit` is capped at <see cref="V4ReadLimits.MaxPageSize"/>, and a
    /// `from`/`to` range wider than <see cref="V4ReadLimits.MaxDateSpanDays"/> days is rejected with
    /// `400 Bad Request`.
    /// </remarks>
    /// <param name="from">Inclusive start of the date range filter.</param>
    /// <param name="to">Inclusive end of the date range filter.</param>
    /// <param name="limit">Maximum number of events to return. Defaults to `100`.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("renewals")]
    [ProducesResponseType(typeof(List<DeviceRenewalEvent>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<List<DeviceRenewalEvent>>> GetRenewals(
        [FromQuery] DateTime? from, [FromQuery] DateTime? to,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        var offset = 0;
        if (PrepareListQuery(from, to, "timestamp_asc", ref limit, ref offset, out var descending) is { } error)
            return error;

        var events = await Repository.GetAsync(from, to, device: null, source: null, limit, offset, descending,
            eventTypes: DeviceRenewals.All, ct: ct);
        List<DeviceRenewalEvent> renewals = [];
        foreach (var e in events)
        {
            if (DeviceRenewals.KindOf(e.EventType) is { } renewal)
                renewals.Add(new DeviceRenewalEvent { Id = e.Id, Mills = e.Mills, EventType = e.EventType, Renewal = renewal });
        }
        return Ok(renewals);
    }

    /// <summary>
    /// Gives the average days between changes of the sensor, site, reservoir and pump battery in a range,
    /// one row for each. Records of one change count once. An interval longer than twice the median one is a
    /// pause in logging and is left out.
    /// </summary>
    /// <remarks>
    /// `from` and `to` are required, and a range wider than <see cref="V4ReadLimits.MaxDateSpanDays"/> days is
    /// rejected with `400 Bad Request`. A caller limited to the last 24 hours gets no averages: the changes
    /// they can read are all less than a day apart, so an average over them would say that a sensor lasts hours.
    /// </remarks>
    /// <param name="from">Inclusive start of the date range.</param>
    /// <param name="to">Inclusive end of the date range.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("renewal-intervals")]
    [ProducesResponseType(typeof(List<DeviceRenewalInterval>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<List<DeviceRenewalInterval>>> GetRenewalIntervals(
        [FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken ct = default)
    {
        if (from is null || to is null)
            return this.BadRequestProblem("from and to are required.");
        if (this.RejectDateSpan(from, to) is { } error)
            return error;

        List<DeviceEvent> events = HttpContext.IsCallerHistoryClamped()
            ? []
            : [.. await Repository.GetAsync(from, to, device: null, source: null, limit: int.MaxValue, offset: 0,
                descending: false, eventTypes: DeviceRenewals.All, ct: ct)];

        return Ok(Enum.GetValues<LegacyConsumableKind>().Select(kind =>
        {
            var interval = DeviceChanges.AverageIntervalWithoutPauses(DeviceChanges.Of(kind, events));
            return new DeviceRenewalInterval { Renewal = kind, AverageDays = interval.AverageDays, IntervalCount = interval.Count };
        }).ToList());
    }

    /// <summary>The base list action, withdrawn so the overload with the device event filters is the only route.</summary>
    [NonAction]
    public override Task<ActionResult<PaginatedResponse<DeviceEvent>>> GetAll(
        DateTime? from, DateTime? to, int limit = 100, int offset = 0, string sort = "timestamp_desc",
        string? device = null, string? source = null, bool includeTotal = false,
        CancellationToken ct = default)
        => GetAll(from, to, limit, offset, sort, device, source, includeTotal, null, null, ct);

    /// <inheritdoc/>
    /// <remarks>
    /// V4 REST writes bypass the connector/decomposer ingest paths, so attribution happens here —
    /// otherwise direct API records stay unstamped.
    /// </remarks>
    protected override Task<ObjectResult?> OnBeforeCreateAsync(
        DeviceEvent model, UpsertDeviceEventRequest request, CancellationToken ct)
        => ApplyAttributionAsync(model, request, existing: null, ct);

    /// <inheritdoc/>
    protected override Task<ObjectResult?> OnBeforeUpdateAsync(
        DeviceEvent model, UpsertDeviceEventRequest request, DeviceEvent existing, CancellationToken ct)
        => ApplyAttributionAsync(model, request, existing.PatientDeviceId, ct);

    /// <inheritdoc/>
    protected override Task<DeviceEvent> UpdateRecordAsync(DeviceEvent existing, DeviceEvent model, CancellationToken ct) =>
        treatments.EditPumpEventsAsync([(existing, model)], () => base.UpdateRecordAsync(existing, model, ct));

    /// <inheritdoc/>
    protected override async Task<DeviceEvent> CreateRecordAsync(DeviceEvent model, CancellationToken ct) =>
        await treatments.EditPumpEventsAsync(await StoredAsync([model], ct), () => base.CreateRecordAsync(model, ct));

    /// <inheritdoc/>
    protected override async Task<DeviceEvent[]> WriteBulkAsync(
        IReadOnlyList<UpsertDeviceEventRequest> requests, IReadOnlyList<DeviceEvent> models, CancellationToken ct) =>
        await treatments.EditPumpEventsAsync(await StoredAsync(models, ct), () => base.WriteBulkAsync(requests, models, ct));

    /// <summary>The stored events that a create of <paramref name="models"/> updates, each with the last one sent for it.</summary>
    private async Task<IReadOnlyCollection<(DeviceEvent Stored, DeviceEvent Sent)>> StoredAsync(
        IReadOnlyCollection<DeviceEvent> models, CancellationToken ct) =>
        [.. (await ((IDeviceEventRepository)Repository).FindUpsertTargetsAsync(models, ct)).Select(e => (e.Stored, e.Sent))
            .GroupBy(e => e.Stored.Id).Select(g => g.Last())];

    /// <inheritdoc/>
    protected override async Task DeleteRecordAsync(Guid id, CancellationToken ct)
    {
        await base.DeleteRecordAsync(id, ct);
        await treatments.SettleDeletedPumpEventsAsync([id]);
    }

    /// <inheritdoc/>
    protected override Task OnAfterRestoreAsync(DeviceEvent restored, CancellationToken ct) =>
        treatments.FoldRestoredPumpEventsAsync([restored.Id]);

    protected override DeviceEvent MapCreateToModel(UpsertDeviceEventRequest request) => new DeviceEvent
    {
        EventType = request.EventType,
        Notes = request.Notes,
        SyncIdentifier = request.SyncIdentifier,
        InlineSite = request.Site?.ForCreate(),
    }.WithHeaderFrom(request);

    protected override DeviceEvent MapUpdateToModel(Guid id, UpsertDeviceEventRequest request, DeviceEvent existing) => new DeviceEvent
    {
        Id = id,
        // Preserve the legacy device link across edits; rebuilding the model without this would
        // silently drop it. PatientDeviceId is settled by ApplyAttributionAsync.
        DeviceId = existing.DeviceId,
        EventType = request.EventType,
        Notes = request.Notes,
        CorrelationId = existing.CorrelationId,
        LegacyId = existing.LegacyId,
        CreatedAt = existing.CreatedAt,
        AdditionalProperties = existing.AdditionalProperties,
        InlineSite = request.Site?.ForUpdate(),
    }.WithHeaderFrom(request);

    /// <inheritdoc/>
    protected override UpsertDeviceEventRequest StoredAsRequest(DeviceEvent stored) => new()
    {
        Timestamp = stored.Timestamp,
        UtcOffset = stored.UtcOffset,
        Device = stored.Device,
        App = stored.App,
        DataSource = stored.DataSource,
        EventType = stored.EventType,
        Notes = stored.Notes,
    };

    /// <inheritdoc/>
    /// <remarks>
    /// One stamper pass per distinct category list rather than one for the payload: the categories a
    /// device event can be attributed to are derived from its own event type. There is no batch-level
    /// source for the same reason as the other bulk writers — per-record DataSource drives matching.
    /// </remarks>
    protected override async Task<ObjectResult?> OnBeforeBulkCreateAsync(
        IReadOnlyList<DeviceEvent> models, IReadOnlyList<UpsertDeviceEventRequest> requests, CancellationToken ct)
    {
        // DeviceAttributionCategories.DeviceEvent hands back one of two cached lists, so this is two
        // passes however long the payload is; were it ever to allocate per call, the grouping would
        // degrade to one pass per item rather than becoming wrong.
        var byCategories = models
            .Select((model, i) => (Model: model, requests[i].PatientDeviceId))
            .GroupBy(item => DeviceAttributionCategories.DeviceEvent(item.Model.EventType));

        foreach (var group in byCategories)
        {
            var error = await PatientDeviceAttribution.ApplyManyAsync(
                [.. group.Select(item => ((IDeviceAttributed)item.Model, item.PatientDeviceId))],
                patientDevices, deviceStamper, group.Key, batchSource: null, ct);

            if (error is not null)
                return this.BadRequestProblem(error);
        }

        return null;
    }

    /// <summary>
    /// Settles the event's device attribution from the request. Returns a 400 result when an explicit
    /// id doesn't resolve (tenant scoping makes a cross-tenant id indistinguishable from a nonexistent
    /// one), or <c>null</c> on success.
    /// </summary>
    private async Task<ObjectResult?> ApplyAttributionAsync(DeviceEvent model, UpsertDeviceEventRequest request, Guid? existing, CancellationToken ct)
    {
        var error = await PatientDeviceAttribution.ApplyAsync(
            model, request.PatientDeviceId, existing, patientDevices, deviceStamper, DeviceAttributionCategories.DeviceEvent(model.EventType), ct);

        return error is null ? null : this.BadRequestProblem(error);
    }

    /// <summary>
    /// Delete a device event by its external sync identifier (dataSource + syncIdentifier pair).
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

        var repository = (IDeviceEventRepository)Repository;
        Guid[] ids = await repository.FindBySyncIdentifierAsync(dataSource, syncIdentifier, ct) is { } stored ? [stored.Id] : [];
        var deleted = await this.AnnouncingRowsAsync(
            typeof(DeviceEvent), ids,
            () => repository.DeleteBySyncIdentifierAsync(dataSource, syncIdentifier, WriteOrigin.Live, ct), ct);
        if (deleted > 0)
            await treatments.SettleDeletedPumpEventsAsync(ids);
        return deleted > 0 ? NoContent() : NotFound();
    }
}
