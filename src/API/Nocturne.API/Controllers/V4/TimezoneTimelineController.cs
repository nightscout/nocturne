using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Models;
using Nocturne.API.RateLimiting;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.Timezones;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4;

/// <summary>
/// The timezones the person lived in, over time. Read the timeline, add or replace entries, delete an entry,
/// and re-import data for a changed period. Read the device clock diagnostics.
/// </summary>
/// <remarks>
/// The ordered record of which IANA zone the person was in over time. Connectors that store
/// local-wall-clock-stamped-as-UTC data use it to convert timestamps to true UTC, honouring daylight
/// saving and travel/relocation.
/// </remarks>
/// <seealso cref="ITimezoneTimelineService"/>
[ApiController]
[Route("api/v4/timezone-timeline")]
[Tags("Profiles")]
[Authorize]
public class TimezoneTimelineController : ControllerBase, IWriteScopedController
{
    /// <summary>
    /// The OAuth scope every write action on this controller requires. The timeline is patient
    /// clinical configuration in the same sense as the timezone on <c>patient_records</c>, which
    /// <c>PatientRecordController</c> gates on <c>therapy.readwrite</c>, and V1/V3 profile writes
    /// require the same scope. <see cref="Recorrect"/> additionally triggers connector re-imports; the
    /// records it rewrites are written by the connector's own publish path, so the scope here bounds
    /// who may request the re-correction, not what the connector may write. The class-level
    /// <c>[Authorize]</c> alone is satisfied by read-only credentials such as a guest-link session.
    /// </summary>
    public string WriteScope => Scope.TherapyReadWrite;

    private static readonly string GlookoConnectorId =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(GlookoConnectorConfiguration)).ConnectorId;

    private readonly ITimezoneTimelineService _timeline;
    private readonly ITimezoneRecorrectionService _recorrections;

    public TimezoneTimelineController(ITimezoneTimelineService timeline, ITimezoneRecorrectionService recorrections)
    {
        _timeline = timeline;
        _recorrections = recorrections;
    }

    /// <summary>Get the tenant's timezone timeline, ordered by effective date.</summary>
    [HttpGet]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    public async Task<ActionResult<IReadOnlyList<TimezoneTimelineEntry>>> GetTimeline(CancellationToken cancellationToken)
    {
        var entries = await _timeline.GetTimelineAsync(cancellationToken);
        return Ok(entries);
    }

    /// <summary>
    /// The question the timeline has about the zone it starts with, if any. Updating the entry to one of the choices
    /// (<see cref="Upsert"/>) answers it.
    /// </summary>
    [HttpGet("question")]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    public async Task<ActionResult<TimezoneCheck>> GetQuestion(
        [FromServices] IPatientRecordRepository patientRecords,
        [FromServices] TimeProvider time,
        CancellationToken cancellationToken)
    {
        var entries = await _timeline.GetTimelineAsync(cancellationToken);
        var setupTimezone = (await patientRecords.GetAsync(cancellationToken))?.Timezone;
        return Ok(new TimezoneCheck(TimezoneQuestion.Of(entries, setupTimezone, time.GetUtcNow())));
    }

    /// <summary>
    /// Create or update a timeline entry. <c>EffectiveFrom</c> is a local wall-clock date/time (the
    /// moment, in local terms, that the zone took effect). A trip is two entries (out + return); a
    /// move is a single entry; the origin entry covers all earlier history.
    /// </summary>
    [HttpPut]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetTimeline", "GetQuestion", "GetRecorrection"])]
    public async Task<ActionResult<TimezoneTimelineEntry>> Upsert(
        [FromBody] UpsertTimezoneEntryRequest request,
        [FromServices] TimeProvider time,
        CancellationToken cancellationToken)
    {
        var saved = await _timeline.UpsertAsync(
            new TimezoneTimelineEntry
            {
                Id = request.Id ?? Guid.Empty,
                EffectiveFrom = request.EffectiveFrom,
                Timezone = request.Timezone,
                ConfirmedAt = time.GetUtcNow().UtcDateTime,
            },
            cancellationToken);

        return Ok(saved);
    }

    /// <summary>Delete a timeline entry.</summary>
    [HttpDelete("{id:guid}")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetTimeline", "GetQuestion", "GetRecorrection"])]
    public async Task<ActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var deleted = await _timeline.DeleteAsync(id, cancellationToken);
        return deleted ? NoContent() : NotFound();
    }

    /// <summary>
    /// The tenant's enabled connectors that read local clock time through the timeline under their
    /// configuration, so a change to it moves their imported data.
    /// </summary>
    [HttpGet("connectors")]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    public async Task<ActionResult<IReadOnlyList<TimelineConnector>>> GetConnectors(CancellationToken cancellationToken)
    {
        var readers = await _recorrections.ListConnectorsAsync(cancellationToken);
        return Ok(readers.Select(r => new TimelineConnector(r.ConnectorId, r.DisplayName, r.LeavesDataBefore)).ToList());
    }

    /// <summary>
    /// Re-correct already-imported data after a timeline change by re-pulling the affected window from
    /// each connector <see cref="GetConnectors"/> lists, one after another, in the background. Records re-flow the
    /// normal publish path, and the stored rows of every type that path would skip take the times the source now
    /// reads, so timestamps move without duplicating. MyFitnessPal moves only the entries already stored: it
    /// adds and withdraws none. A connector another sync holds waits for that sync to end. While a re-import is
    /// running, no other starts, and the running one is returned. Read its progress with <see cref="GetRecorrection"/>.
    /// </summary>
    /// <param name="request">Optional UTC lower bound for every connector. When null, each starts from its own re-correction start.</param>
    /// <param name="limiter">Bounds the syncs a delegated credential starts.</param>
    /// <param name="tenant">The tenant whose allowance the syncs count against.</param>
    /// <param name="cancellationToken">Cancels the start, not the re-import.</param>
    [HttpPost("recorrect")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetRecorrection"])]
    public async Task<ActionResult<Recorrection>> Recorrect(
        [FromBody] RecorrectRequest request,
        [FromServices] DelegatedConnectorSyncLimiter limiter,
        [FromServices] ITenantAccessor tenant,
        CancellationToken cancellationToken)
    {
        if (RequireInteractiveSessionAttribute.Refuses(HttpContext)
            && limiter.Refuses(
                tenant.TenantId,
                (await _recorrections.ListConnectorsAsync(cancellationToken)).Select(r => r.ConnectorId)) is { } refused)
            return refused;

        return Ok(ConnectorStateReadScopeGuard.Redact(await _recorrections.StartAsync(request.From, cancellationToken), HttpContext));
    }

    /// <summary>
    /// The re-import that is running, or else the last one, with how far each connector is or how it ended.
    /// </summary>
    [HttpGet("recorrect")]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    public async Task<ActionResult<Recorrection>> GetRecorrection(CancellationToken cancellationToken) =>
        Ok(ConnectorStateReadScopeGuard.Redact(await _recorrections.GetLatestAsync(cancellationToken), HttpContext));

    /// <summary>
    /// Diagnostic view of the device-clock evidence behind automatic corrections: the stored
    /// observations and the deviation segments they currently derive. Read-only; segments are a pure
    /// function of the observations, so this never changes anything.
    /// </summary>
    [HttpGet("device-clock")]
    [RequireScope(Scope.TherapyRead)]
    public async Task<ActionResult<DeviceClockDiagnostics>> GetDeviceClock(
        [FromServices] IDeviceClockService deviceClock,
        CancellationToken cancellationToken)
    {
        var observations = await deviceClock.GetObservationsAsync(connector: null, cancellationToken);
        var segments = await deviceClock.GetSegmentsAsync(GlookoConnectorId, cancellationToken: cancellationToken);
        return Ok(new DeviceClockDiagnostics(observations, segments));
    }
}

/// <summary>Device-clock evidence and what it currently derives.</summary>
/// <param name="Observations">Stored offset evidence, oldest first.</param>
/// <param name="Segments">Deviation segments the evidence confirms right now.</param>
public record DeviceClockDiagnostics(
    IReadOnlyList<DeviceClockObservation> Observations,
    IReadOnlyList<DeviceClockSegment> Segments);

/// <summary>A look at the timeline for what a person has to decide.</summary>
/// <param name="Question">The open question, or null when there is none.</param>
public record TimezoneCheck(TimezoneQuestion? Question);

/// <summary>Request to create or update a timezone timeline entry.</summary>
/// <param name="Id">Existing entry id to update, or null to create.</param>
/// <param name="EffectiveFrom">Local wall-clock instant from which the zone takes effect.</param>
/// <param name="Timezone">IANA timezone id (e.g. "Australia/Sydney").</param>
public record UpsertTimezoneEntryRequest(Guid? Id, DateTime EffectiveFrom, string Timezone);

/// <summary>Request to re-correct imported data after a timeline change.</summary>
/// <param name="From">Optional UTC lower bound for the re-pull window.</param>
public record RecorrectRequest(DateTime? From);

/// <summary>A connector that reads local clock time through the timeline.</summary>
/// <param name="ConnectorId">The connector's id.</param>
/// <param name="DisplayName">The connector's brand name.</param>
/// <param name="LeavesDataBefore">
/// About where a re-correction of its data starts (<see cref="ConnectorTimelineReader.LeavesDataBefore"/>).
/// Null when a re-correction covers all its stored data.
/// </param>
public record TimelineConnector(string ConnectorId, string DisplayName, DateTime? LeavesDataBefore = null);
