using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Responses;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Devices;

/// <summary>
/// Where on the body infusion sets, pods, sensors and injections went. List, read, create, change and delete site
/// placements.
/// </summary>
/// <remarks>
/// A placement ends by itself when a later device event says that something else went in or that it came out
/// (<see cref="SiteWear"/>). It is deleted and restored with the record that placed it.
///
/// `devices.read` covers infusion sites and sensors. The site of an injection needs `treatments.read` too: without it
/// none is listed, counted or found, and a request about injections alone is refused. Public share links and guest links are refused.
/// </remarks>
[ApiController]
[System.ComponentModel.DisplayName("Site Placements")]
[Tags("Devices")]
[Route("api/v4/observations/site-placements")]
[RequireScope(Scope.DevicesRead)]
[DenyNoAccountViewer]
[ErrorEnvelope]
[SendsTreatmentsUpstream]
[Produces("application/json")]
[ClientPropertyName("sitePlacements")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class SitePlacementController(
    ISitePlacementRepository placements, IPatientDeviceRepository devices, TimeProvider time)
    : ControllerBase, IWriteScopedController
{
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    /// <inheritdoc/>
    public string WriteScope => Scope.DevicesReadWrite;

    /// <summary>
    /// Lists site placements, the latest first. Each filter that is left out matches all. `from` and `to` are about
    /// when a site was placed.
    /// </summary>
    /// <param name="kind">Only placements of this kind.</param>
    /// <param name="zone">Only placements in this zone, by the name that a placement has it (for example `Back Left Buttock`).</param>
    /// <param name="from">Only sites placed at or after this time.</param>
    /// <param name="to">Only sites placed at or before this time.</param>
    /// <param name="deviceEventId">Only the placement of this device event.</param>
    /// <param name="bolusId">Only the placement of this bolus.</param>
    /// <param name="basalInjectionId">Only the placement of this basal injection.</param>
    /// <param name="limit">Maximum number of placements to return. Defaults to `100`.</param>
    /// <param name="offset">Number of placements to skip. Defaults to `0`.</param>
    /// <param name="sort">`timestamp_desc` (newest first, the default) or `timestamp_asc`.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(PaginatedResponse<SitePlacement>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ScopeDecidedBy(typeof(InjectionSiteReadAccess))]
    public async Task<ActionResult<PaginatedResponse<SitePlacement>>> GetSitePlacements(
        [FromQuery] SitePlacementKind? kind = null, [FromQuery] string? zone = null,
        [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
        [FromQuery] Guid? deviceEventId = null, [FromQuery] Guid? bolusId = null, [FromQuery] Guid? basalInjectionId = null,
        [FromQuery] int limit = 100, [FromQuery] int offset = 0, [FromQuery] string sort = "timestamp_desc",
        CancellationToken ct = default)
    {
        var withInjections = InjectionSiteReadAccess.Allows(HttpContext);
        if (!withInjections && (kind == SitePlacementKind.Injection || bolusId is not null || basalInjectionId is not null))
            return this.ForbiddenForScope(Scope.TreatmentsRead);
        if (this.PrepareListPage(sort, ref limit, ref offset, out var descending) is { } invalid)
            return invalid;
        if (this.RejectDateSpan(from, to) is { } overlong)
            return overlong;

        var bodySite = EnumWireNames<BodySite>.Parse(zone);
        if (!string.IsNullOrEmpty(zone) && bodySite is null)
            return this.BadRequestProblem("zone is not a zone of the body map.");

        var query = new SitePlacementQuery(withInjections, kind, bodySite, from, to, deviceEventId, bolusId, basalInjectionId);
        var data = await placements.GetAsync(query, limit, offset, descending, ct);
        return Ok(new PaginatedResponse<SitePlacement>
        {
            Data = [.. data.Select(Served)],
            Pagination = new PaginationInfo(limit, offset, await placements.CountAsync(query, ct)),
        });
    }

    /// <summary>Returns one site placement.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(SitePlacement), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SitePlacement>> GetSitePlacement(Guid id, CancellationToken ct = default) =>
        await ReadableAsync(id, ct) is { } placement ? Ok(Served(placement)) : NotFound();

    /// <summary>The site with <paramref name="id"/>, or null when there is none that this caller reads.</summary>
    private async Task<SitePlacement?> ReadableAsync(Guid id, CancellationToken ct) =>
        await placements.GetByIdAsync(id, ct) is { } placement && InjectionSiteReadAccess.Allows(HttpContext, placement.Kind)
            ? placement
            : null;

    /// <summary>
    /// Records a site. Name the device event, bolus, basal injection or tracker run it belongs to, or none for something
    /// that went in before it is started. A record that already has a site is refused with `409 Conflict`.
    /// </summary>
    /// <remarks>
    /// Without a record, a change of the same device in the 2 hours before the site, or the next one within 48 hours,
    /// takes it over.
    /// </remarks>
    [HttpPost]
    [RemoteCommand(Invalidates = ["GetSitePlacements"])]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(SitePlacement), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SitePlacement>> CreateSitePlacement(
        [FromBody] CreateSitePlacementRequest request, CancellationToken ct = default)
    {
        if (request.Kind is not { } kind || !Enum.IsDefined(kind))
            return this.BadRequestProblem("kind is required.");
        if (!InjectionSiteReadAccess.Allows(HttpContext, kind))
            return this.ForbiddenForScope(Scope.TreatmentsRead);

        SiteRun? run = null;
        if (request.TrackerInstanceId is { } instance)
        {
            run = TrackerReadAccess.Allows(HttpContext) ? await placements.GetRunAsync(instance, ct) : null;
            if (run is null || run.Kind != kind)
                return this.BadRequestProblem("The tracker was not found, or follows no site of this kind.");
        }

        var ids = new SiteSourceId(request.DeviceEventId ?? run?.DeviceEventId, request.BolusId, request.BasalInjectionId);
        var named = new[] { ids.DeviceEventId, ids.BolusId, ids.BasalInjectionId }.Count(id => id is not null);
        if (named > 1)
            return this.BadRequestProblem("A site belongs to at most one record.");

        // The answer tells when the record was and where it came from, so a dose needs a reader of doses.
        var readsSource = ids.DeviceEventId is not null || HttpContext.HasScope(Scope.TreatmentsRead);
        var source = named == 1 && readsSource ? await placements.GetSourceAsync(ids, ct) : null;
        if (named == 1 && source is null)
            return this.BadRequestProblem("The record the site belongs to was not found.");
        if (source is not null && source.Kind != kind)
            return this.BadRequestProblem("The record cannot have a site of this kind.");
        if ((request.PlacedAt?.UtcDateTime ?? source?.Timestamp ?? run?.StartedAt) is not { } placedAt)
            return this.BadRequestProblem("placedAt is required for a site that belongs to nothing.");
        if (request.PatientDeviceId is { } device && await devices.GetByIdAsync(device, ct) is null)
            return this.BadRequestProblem("The device was not found.");

        var placement = new SitePlacement
        {
            Kind = kind,
            Timestamp = placedAt,
            PlacedAtSetByUser = source is null || !SameTime(placedAt, source.Timestamp),
            DeviceEventId = ids.DeviceEventId,
            BolusId = ids.BolusId,
            BasalInjectionId = ids.BasalInjectionId,
            PatientDeviceId = source?.PatientDeviceId ?? request.PatientDeviceId ?? run?.PatientDeviceId,
            TrackerInstanceId = run?.TrackerInstanceId,
            DataSource = source is null ? DataSources.ManualEntry : source.DataSource,
            CorrelationId = source?.CorrelationId,
            UtcOffset = source?.UtcOffset,
        };
        if (Apply(placement, request) is { } refused)
            return refused;

        return await AnnouncingAsync(placement, () => placements.CreateAsync(placement, ct), ct) is { } created
            ? CreatedAtAction(nameof(GetSitePlacement), new { id = created.Id }, Served(created))
            : Problem("The record already has a site.", statusCode: StatusCodes.Status409Conflict, title: "Conflict");
    }

    /// <summary>
    /// Changes the zone, arrow, times or note of a site. A time that is not the stored one is kept from now on,
    /// whatever later device events say. Send no `removedAt` to let the device events say when the site ended.
    /// </summary>
    [HttpPut("{id:guid}")]
    [RemoteCommand(Invalidates = ["GetSitePlacements"])]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(SitePlacement), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SitePlacement>> UpdateSitePlacement(
        Guid id, [FromBody] UpdateSitePlacementRequest request, CancellationToken ct = default)
    {
        if (await ReadableAsync(id, ct) is not { } placement)
            return NotFound();

        if (request.PlacedAt?.UtcDateTime is { } placedAt && !SameTime(placedAt, placement.Timestamp))
            (placement.Timestamp, placement.PlacedAtSetByUser) = (placedAt, true);
        if (Apply(placement, request) is { } refused)
            return refused;

        return await AnnouncingAsync(placement, () => placements.UpdateAsync(placement, ct), ct) is { } updated
            ? Ok(Served(updated))
            : NotFound();
    }

    /// <summary>Deletes a site. The device event, bolus or injection it belongs to stays.</summary>
    [HttpDelete("{id:guid}")]
    [RemoteCommand(Invalidates = ["GetSitePlacements"])]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DeleteSitePlacement(Guid id, CancellationToken ct = default)
    {
        if (await ReadableAsync(id, ct) is not { } placement)
            return NotFound();

        return await AnnouncingAsync(placement, () => placements.DeleteAsync(id, ct), ct) ? NoContent() : NotFound();
    }

    /// <summary>Writes the fields a create and an update share onto <paramref name="placement"/>, or says why they are refused.</summary>
    private ObjectResult? Apply(SitePlacement placement, UpdateSitePlacementRequest request)
    {
        if (request.Zone is not { } zone || !Enum.IsDefined(zone))
            return this.BadRequestProblem("zone is required.");
        if (request.Arrow is { } arrow && (placement.Kind == SitePlacementKind.Injection || !Enum.IsDefined(arrow)))
            return this.BadRequestProblem("arrow is not valid here.");

        var latest = time.GetUtcNow().UtcDateTime + FutureTolerance;
        if (placement.PlacedAtSetByUser && placement.Timestamp > latest)
            return this.BadRequestProblem("placedAt cannot be in the future.");

        if (placement.Kind == SitePlacementKind.Injection)
        {
            placement.RemovedAt = placement.Timestamp;
        }
        else if (request.RemovedAt?.UtcDateTime is not { } removedAt)
        {
            (placement.RemovedAt, placement.RemovedAtSetByUser) = (null, false);
        }
        else if (placement.RemovedAt is not { } stored || !SameTime(removedAt, stored))
        {
            if (removedAt > latest)
                return this.BadRequestProblem("removedAt cannot be in the future.");
            (placement.RemovedAt, placement.RemovedAtSetByUser, placement.ClosedByDeviceEventId) = (removedAt, true, null);
        }

        if (placement.RemovedAt < placement.Timestamp)
            return this.BadRequestProblem("removedAt cannot be before placedAt.");

        // A zone the map does not have keeps the name the app gave it until a person picks another zone.
        if (zone != placement.BodySite)
            (placement.BodySite, placement.RawBodySite) = (zone, null);
        if (request.Arrow is not null || placement.RawArrow is null)
            (placement.Arrow, placement.RawArrow) = (request.Arrow, null);
        placement.Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
        placement.EditedByUser = true;
        return null;
    }

    /// <summary>
    /// Runs <paramref name="write"/> so that v1 and v3 clients, and a followed Nightscout, are told of the treatments
    /// whose <c>location</c> and <c>arrow</c> it changes.
    /// </summary>
    private async Task<T> AnnouncingAsync<T>(SitePlacement placement, Func<Task<T>> write, CancellationToken ct)
    {
        var written = await this.AnnouncingRowsAsync(typeof(DeviceEvent), () => placements.GetEventsServingAsync(placement, ct), write, ct);
        var upstream = HttpContext.RequestServices?.GetService<IV4TreatmentWrites>();
        foreach (var deviceEvent in new[] { placement.DeviceEventId, (written as SitePlacement)?.DeviceEventId }.OfType<Guid>().Distinct())
            upstream?.SiteWritten(deviceEvent);
        return written;
    }

    /// <summary>
    /// <paramref name="placement"/> as this caller may see it. A site takes its source from its event, which for a
    /// caller limited to recent history can be that of a record they may not see.
    /// </summary>
    private SitePlacement Served(SitePlacement placement)
    {
        if (HttpContext.IsCallerHistoryClamped())
            placement.DataSource = null;
        return placement;
    }

    private static bool SameTime(DateTime one, DateTime other) => RecordTime.AtMillisecond(one) == RecordTime.AtMillisecond(other);
}

/// <summary>The parts of a site a person can change.</summary>
public class UpdateSitePlacementRequest
{
    public BodySite? Zone { get; set; }

    /// <summary>An arrow: a place within the zone, or the way a pod points. Nocturne does not know which. Not for an injection.</summary>
    public SiteArrow? Arrow { get; set; }

    /// <summary>When it went in. Left out, the time stays, or is that of the record a new site belongs to.</summary>
    public DateTimeOffset? PlacedAt { get; set; }

    /// <summary>When it came out. Left out, the device events say when. An injection takes none.</summary>
    public DateTimeOffset? RemovedAt { get; set; }

    /// <summary>What to remember about the site, at most 1000 characters.</summary>
    public string? Notes { get; set; }
}

/// <summary>A new site.</summary>
public class CreateSitePlacementRequest : UpdateSitePlacementRequest
{
    public SitePlacementKind? Kind { get; set; }

    /// <summary>The registered device it belongs to. A site with a record takes the device of the record, when it has one.</summary>
    public Guid? PatientDeviceId { get; set; }

    /// <summary>The device event that put it in.</summary>
    public Guid? DeviceEventId { get; set; }

    /// <summary>The tracker run that follows it. The site then belongs to the device event the run started with, if it has one.</summary>
    public Guid? TrackerInstanceId { get; set; }

    /// <summary>The bolus that was injected there.</summary>
    public Guid? BolusId { get; set; }

    /// <summary>The basal injection that went in there.</summary>
    public Guid? BasalInjectionId { get; set; }
}
