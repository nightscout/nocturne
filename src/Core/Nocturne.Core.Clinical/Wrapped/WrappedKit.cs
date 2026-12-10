using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

/// <param name="Sensors">New sensors started in the window.</param>
/// <param name="Sites">Infusion site, cannula or pod changes in the window.</param>
public sealed record WrappedKitResult(int Sensors, int Sites);

/// <summary>The sensors and infusion sites of the year, counted from device events as the event-response report counts them.</summary>
public static class WrappedKit
{
    public const int MinimumSensors = 1;

    /// <summary>The device events that mark a site change, as Loop Analysis reads them.</summary>
    public static readonly IReadOnlyCollection<DeviceEventType> SiteChangeTypes =
        [DeviceEventType.SiteChange, DeviceEventType.CannulaChange, DeviceEventType.PodChange, DeviceEventType.PodActivated];

    /// <summary>
    /// A sensor is a run of session events (<see cref="SensorSessionInference.DistinctSessions"/>, which includes the
    /// starts the inference wrote) merged as <see cref="EventAnchors.SensorStarts"/> merges them; a site is a change
    /// merged as <see cref="EventAnchors.Merged"/> merges them. Each is counted where its first record falls in
    /// <c>[from, to)</c>. Null with fewer than <see cref="MinimumSensors"/> sensors.
    /// </summary>
    public static WrappedKitResult? Calculate(IEnumerable<DeviceEvent> events, long from, long to)
    {
        var list = events.ToList();
        var sensors = EventAnchors.SensorStarts(SensorSessionInference.DistinctSessions(list).Select(e => e.Mills))
            .Count(a => a.Mills >= from && a.Mills < to);
        var sites = EventAnchors.Merged(list.Where(e => SiteChangeTypes.Contains(e.EventType)).Select(e => e.Mills), EventAnchorKind.SiteChange)
            .Count(a => a.Mills >= from && a.Mills < to);
        return sensors >= MinimumSensors ? new WrappedKitResult(sensors, sites) : null;
    }
}
