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
    List<DeviceStatus>? DeviceStatuses)
{
    /// <summary>The records that start at or after <paramref name="from"/>.</summary>
    public TandemRecords Since(DateTime from) => new(
        SensorGlucose?.FindAll(record => record.Timestamp >= from),
        Boluses?.Since(from),
        Basals is { } basals
            ? basals with
            {
                Spans = basals.Spans.FindAll(span => span.StartTimestamp >= from),
                UnclosedFrom = basals.UnclosedFrom >= from ? basals.UnclosedFrom : null,
            }
            : null,
        DeviceEvents.FindAll(record => record.Timestamp >= from),
        SystemEvents.FindAll(record => record.Mills >= from.ToMills()),
        ExerciseSpans?.FindAll(span => span.StartTimestamp >= from),
        DeviceStatuses?.FindAll(status => status.Mills >= from.ToMills()));
}

/// <summary>A stretch of a pump's log, the clock it was read with, and the records it maps to.</summary>
/// <param name="Pump">The pump read.</param>
/// <param name="Clock">The clock every time was read with.</param>
/// <param name="PumpDates">The pump dates read: those asked for, then those of each stretch logged with its date set wrong.</param>
/// <param name="Events">Every event read, the clock changes among them included when the log returned them there.</param>
/// <param name="Records">The records, each under the id a sync stores it under.</param>
/// <param name="ZoneRecords">The same records with every time read in the zone, as a sync that reads no clock change reads them.</param>
/// <param name="DailyStatuses">
/// A device status for each daily basal, where <paramref name="Records"/> holds the newest alone as a sync publishes it.
/// </param>
/// <param name="Unanswered">The windows that were not answered: the pump dates read less these are what the history holds.</param>
public sealed record TandemPumpHistory(
    TandemBffPump Pump,
    TandemPumpClock Clock,
    IReadOnlyList<(DateOnly From, DateOnly To)> PumpDates,
    IReadOnlyList<TandemPumpEvent> Events,
    TandemRecords Records,
    TandemRecords ZoneRecords,
    IReadOnlyList<TandemDailyStatus> DailyStatuses,
    IReadOnlyList<TandemUnansweredWindow> Unanswered);

/// <summary>A window of pump dates read from the pump-logs API.</summary>
/// <param name="From">The first pump date.</param>
/// <param name="To">The last pump date.</param>
/// <param name="Events">The events the window returned.</param>
/// <param name="Answered">Whether the window was answered.</param>
public sealed record TandemWindowRead(DateOnly From, DateOnly To, int Events, bool Answered = true);

/// <summary>A daily basal's device status, and how a status stored earlier is found.</summary>
/// <param name="Status">The status, under the id a sync stores it under.</param>
/// <param name="ZoneTime">
/// Its time read in the zone without the pump's clock changes: the time a status stored before they
/// were read carries, and the only way to find one stored without an id.
/// </param>
/// <param name="IdWithoutPump">The id a status stored before ids named the pump carries, or <c>null</c> for a pump that never wrote one.</param>
public sealed record TandemDailyStatus(DeviceStatus Status, DateTime ZoneTime, string? IdWithoutPump);
