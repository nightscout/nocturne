using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

/// <param name="Sensors">New sensors started in the window.</param>
/// <param name="Sites">Infusion site, cannula or pod changes in the window.</param>
public sealed record WrappedKitResult(int Sensors, int Sites);

/// <summary>The sensors and infusion sites of the year, counted from device events as the event-response report counts them.</summary>
public static class WrappedKit
{
    public const int MinimumSensors = 1;

    /// <summary>
    /// Sensors and sites are the changes <see cref="DeviceChanges.Of"/> finds, the sensor starts the inference wrote
    /// included. Each is counted where its first record falls in <c>[from, to)</c>. Null with fewer than <see cref="MinimumSensors"/> sensors.
    /// </summary>
    public static WrappedKitResult? Calculate(IEnumerable<DeviceEvent> events, long from, long to)
    {
        var list = events.ToList();
        var sensors = DeviceChanges.Of(LegacyConsumableKind.Sensor, list).Count(m => m >= from && m < to);
        var sites = DeviceChanges.Of(LegacyConsumableKind.Site, list).Count(m => m >= from && m < to);
        return sensors >= MinimumSensors ? new WrappedKitResult(sensors, sites) : null;
    }
}
