using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Tidepool.Services;

/// <summary>Which sensor readings of a late upload fill a gap.</summary>
internal static class LateReadings
{
    /// <summary>
    ///     The readings of <paramref name="devices"/> with no time of <paramref name="held"/>, and no reading taken
    ///     from another device, within <paramref name="window"/>. The device with the most readings goes first.
    /// </summary>
    /// <remarks>Readings of one device are not compared with each other: a sensor is read every 5 minutes.</remarks>
    public static List<SensorGlucose> WhereMissing(
        IEnumerable<IReadOnlyList<SensorGlucose>> devices, IEnumerable<DateTime> held, TimeSpan window)
    {
        List<DateTime> times = [.. held.Order()];
        var missing = new List<SensorGlucose>();
        foreach (var readings in devices.OrderByDescending(readings => readings.Count))
        {
            var taken = readings.Where(reading => !HasOneNear(times, reading.Timestamp, window)).ToList();
            missing.AddRange(taken);
            times.AddRange(taken.Select(reading => reading.Timestamp));
            times.Sort();
        }

        return missing;
    }

    private static bool HasOneNear(List<DateTime> sorted, DateTime at, TimeSpan window)
    {
        var index = sorted.BinarySearch(at - window);
        if (index < 0)
            index = ~index;
        return index < sorted.Count && sorted[index] <= at + window;
    }
}
