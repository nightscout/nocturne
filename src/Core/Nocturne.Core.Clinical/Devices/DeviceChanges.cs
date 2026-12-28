using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Devices;

/// <param name="AverageDays">The mean elapsed days between a change and the next, null when no interval counts.</param>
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

    /// <summary>The average over every gap between <paramref name="changes"/>, however long.</summary>
    /// <param name="changes">Changes as <see cref="Of"/> gives them.</param>
    public static ChangeInterval AverageInterval(IReadOnlyList<long> changes) => Average(GapDays(changes));

    /// <summary>A gap longer than this many median gaps is a pause in logging.</summary>
    public const double PauseMedianGaps = 2;

    /// <summary>
    /// The average over the gaps between <paramref name="changes"/> that are not a pause in logging
    /// (<see cref="PauseMedianGaps"/>), for deciding how many supplies a time away needs. A break between two
    /// pumps or uploaders would raise the average and give too few supplies. Short gaps always count, since they
    /// only raise the number. Of an even number of gaps the median is the lower middle one, so one ordinary gap
    /// is enough to show a pause.
    /// </summary>
    /// <param name="changes">Changes as <see cref="Of"/> gives them.</param>
    public static ChangeInterval AverageIntervalWithoutPauses(IReadOnlyList<long> changes)
    {
        var gaps = GapDays(changes);
        if (gaps.Count == 0)
            return Average(gaps);

        var longest = PauseMedianGaps * gaps.Order().ElementAt((gaps.Count - 1) / 2);
        return Average([.. gaps.Where(days => days <= longest)]);
    }

    private static List<double> GapDays(IReadOnlyList<long> changes) =>
        [.. changes.Zip(changes.Skip(1), (change, next) => (next - change) / (double)TimeSpan.MillisecondsPerDay)];

    private static ChangeInterval Average(List<double> gaps) =>
        gaps.Count == 0 ? new ChangeInterval(null, 0) : new ChangeInterval(gaps.Average(), gaps.Count);
}
