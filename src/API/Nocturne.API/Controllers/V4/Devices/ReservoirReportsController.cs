using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Controllers.V4.Devices;

/// <summary>
/// Reservoir levels reported by hand, for pumps whose uploads do not carry a usable level. Create a reservoir
/// level report. A fill report also records a reservoir change.
/// </summary>
/// <remarks>
/// Omnipod Dash only reports exact levels below 50 units, and the Ypsopump never
/// reports one — a user reading the pump screen (or an uploader sniffing a pump
/// notification) is the only source of an exact value. A report is stored as a
/// manual-source <see cref="PumpSnapshot"/> so it flows through the same alert
/// enrichment and realtime broadcast paths as uploaded device status. A
/// <see cref="ReservoirReportKind.Fill"/> report additionally records a
/// <see cref="DeviceEventType.ReservoirChange"/> device event, resetting
/// reservoir-age (IAGE) tracking.
/// </remarks>
/// <seealso cref="IPumpSnapshotRepository"/>
/// <seealso cref="IDeviceEventRepository"/>
/// <seealso cref="CreateReservoirReportRequest"/>
[ApiController]
[Tags("Devices")]
[Route("api/v4/reservoir/reports")]
[Authorize]
[Produces("application/json")]
[SendsTreatmentsUpstream]
public class ReservoirReportsController(
    IPumpSnapshotRepository pumpSnapshots,
    IDeviceEventRepository deviceEvents) : ControllerBase
{
    /// <summary>
    /// Report a known reservoir value: a spot reading of the pump's current level,
    /// or the amount just filled into a fresh reservoir/pod.
    /// A fill report also records a reservoir-change device event, which resets reservoir-age (IAGE) tracking.
    /// Requires the devices read-write scope.
    /// </summary>
    /// <param name="request">The reservoir report.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored pump snapshot carrying the reported value.</returns>
    /// <remarks>
    /// Writes <c>pump_snapshots</c> and, for a fill, <c>device_events</c> — both the devices category
    /// in <see cref="ShareDataCategories.GovernedTables"/>, matching the scope
    /// <c>PumpSnapshotController</c> and <c>DeviceEventController</c> require. The class-level
    /// <c>[Authorize]</c> alone is satisfied by read-only credentials such as a guest-link session.
    /// </remarks>
    [HttpPost]
    [RequireScope(Scope.DevicesReadWrite)]
    [RemoteCommand]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PumpSnapshot>> Create(
        [FromBody] CreateReservoirReportRequest request,
        CancellationToken ct = default)
    {
        // Taking the change back would also delete the pump's own record of it, once the two are linked.
        if (request is { Kind: not ReservoirReportKind.Fill, RecordId: { } id, IsRepeat: true }
            && await deviceEvents.GetByIdAsync(id, ct) is not null)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Conflict",
                detail: "The first try is stored as a fresh fill. Delete that reservoir change, then report the level again.");
        }

        var timestamp = (request.Timestamp ?? DateTimeOffset.UtcNow).UtcDateTime;
        var utcOffset = request.UtcOffset ?? request.Timestamp?.WrittenOffsetMinutes();

        var snapshot = await StoreAsync(pumpSnapshots, new PumpSnapshot
        {
            Timestamp = timestamp,
            UtcOffset = utcOffset,
            Device = request.Device,
            App = request.App,
            DataSource = DataSources.ManualEntry,
            Reservoir = request.Units,
        }, request, ct);

        if (request.Kind == ReservoirReportKind.Fill)
        {
            await StoreAsync(deviceEvents, new DeviceEvent
            {
                Timestamp = timestamp,
                UtcOffset = utcOffset,
                Device = request.Device,
                App = request.App,
                DataSource = DataSources.ManualEntry,
                EventType = DeviceEventType.ReservoirChange,
            }, request, ct);
        }

        return Ok(snapshot);
    }

    /// <summary>Both records of a report take its <see cref="IRepeatableCreateRequest.RecordId"/>.</summary>
    private static async Task<T> StoreAsync<T>(
        IV4Repository<T> repository, T model, IRepeatableCreateRequest request, CancellationToken ct)
        where T : class, IV4Record
    {
        if (request.RecordId is not { } id)
            return await repository.CreateAsync(model, WriteOrigin.Live, ct);

        model.Id = id;
        return await ((IRepeatableCreateRepository<T>)repository).CreateOnceAsync(model, request.IsRepeat, WriteOrigin.Live, ct);
    }
}
