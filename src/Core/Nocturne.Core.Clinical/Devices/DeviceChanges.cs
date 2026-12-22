using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Devices;

/// <param name="AverageDays">The mean elapsed days between a change and the next, null with fewer than two changes.</param>
/// <param name="Count">How many intervals the mean rests on.</param>
public readonly record struct ChangeInterval(double? AverageDays, int Count);

/// <summary>The changes of a sensor, site, reservoir or pump battery that device events record.</summary>
public static class DeviceChanges
{
    /// <summary>
    /// When <paramref name="kind"/> was changed, in Unix milliseconds, oldest first: the events that renew it
    /// (<see cref="DeviceRenewals"/>), with records of one change counted once, at the first. Sensors
    /// go through <see cref="SensorSessionInference.DistinctSessions"/> and <see cref="EventAnchors.SensorStarts"/>,
    /// every other kind through <see cref="EventAnchors.MergedInstants"/>.
    /// </summary>
    public static IReadOnlyList<long> Of(LegacyConsumableKind kind, IEnumerable<DeviceEvent> events)
    {
        var kinds = DeviceRenewals.Of(kind);
        var renewals = events.Where(e => kinds.Contains(e.EventType));
        return kind == LegacyConsumableKind.Sensor
            ? [.. EventAnchors.SensorStarts(SensorSessionInference.DistinctSessions(renewals).Select(e => e.Mills)).Select(a => a.Mills)]
            : EventAnchors.MergedInstants(renewals.Select(e => e.Mills));
    }

    /// <param name="changes">Changes as <see cref="Of"/> gives them.</param>
    public static ChangeInterval AverageInterval(IReadOnlyList<long> changes)
    {
        if (changes.Count < 2)
            return new ChangeInterval(null, 0);

        var days = changes.Zip(changes.Skip(1), (change, next) => (next - change) / (double)TimeSpan.MillisecondsPerDay);
        return new ChangeInterval(days.Average(), changes.Count - 1);
    }
}
