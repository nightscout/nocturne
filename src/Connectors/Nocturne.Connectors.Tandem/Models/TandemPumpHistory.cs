using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Tandem.Models;

/// <summary>The records a set of pump events maps to; <c>null</c> where the set held no event of that kind.</summary>
public sealed record TandemRecords(
    List<SensorGlucose>? SensorGlucose,
    TandemBolusResult? Boluses,
    TandemBasalSpans? Basals,
    List<DeviceEvent> DeviceEvents,
    List<SystemEvent> SystemEvents,
    List<StateSpan>? ExerciseSpans,
    List<DeviceStatus>? DeviceStatuses);

/// <summary>A stretch of a pump's log, the clock it was read with, and the records it maps to.</summary>
/// <param name="Pump">The pump read.</param>
/// <param name="Clock">The clock every time was read with.</param>
/// <param name="Events">Every event read, the clock changes among them included when the log returned them there.</param>
/// <param name="Records">The records, each under the id a sync stores it under.</param>
/// <param name="DailyStatuses">
/// A device status for each daily basal, where <paramref name="Records"/> holds the newest alone as a sync publishes it.
/// </param>
public sealed record TandemPumpHistory(
    TandemBffPump Pump,
    TandemPumpClock Clock,
    IReadOnlyList<TandemPumpEvent> Events,
    TandemRecords Records,
    IReadOnlyList<TandemDailyStatus> DailyStatuses);

/// <summary>A daily basal's device status, and how a status stored earlier is found.</summary>
/// <param name="Status">The status, under the id a sync stores it under.</param>
/// <param name="ZoneTime">
/// Its time read in the zone without the pump's clock changes: the time a status stored before they
/// were read carries, and the only way to find one stored without an id.
/// </param>
/// <param name="IdWithoutPump">The id a status stored before ids named the pump carries.</param>
public sealed record TandemDailyStatus(DeviceStatus Status, DateTime ZoneTime, string IdWithoutPump);
