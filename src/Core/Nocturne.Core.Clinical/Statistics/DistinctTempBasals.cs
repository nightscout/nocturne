using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// The temp basals behind delivered pieces (<see cref="StatisticsService.ClipOverlappingTempBasals"/>), each once
/// however many pieces it runs in and however many devices reported it. Clipping cuts one record in two around
/// another device's, and leaves the end of a late copy.
/// </summary>
/// <remarks>
/// Records of different streams and one <see cref="Kind"/> that start within
/// <see cref="StatisticsService.MirrorSkewTolerance"/> of each other are copies of one temp basal, the closest starts
/// first, and two of one stream never are. They are matched as recorded, not as delivered: a copy that clipping left
/// no piece of would otherwise free its place for the next temp of its device.
/// </remarks>
internal static class DistinctTempBasals
{
    private enum Kind { Temp, NoDelivery, Schedule, ScheduleFill, ExtendedBolus }

    private readonly record struct RecordKey(Guid Id, long Start, string Stream);

    /// <summary>The pieces of each temp basal, never empty.</summary>
    /// <param name="pieces">The delivered pieces to count. One of no record given, as a suspension's, is its own.</param>
    /// <param name="records">The records the pieces were clipped from.</param>
    public static List<List<TempBasal>> Of(IEnumerable<TempBasal> pieces, IEnumerable<TempBasal> records)
    {
        var firstCopy = new Dictionary<RecordKey, RecordKey>();
        foreach (var kind in records.Where(t => t.EndMills != t.StartMills).GroupBy(KindOf))
            Match([.. kind.Select(KeyOf).Distinct().OrderBy(r => r.Start).ThenBy(r => r.Stream, StringComparer.Ordinal).ThenBy(r => r.Id)], firstCopy);

        return [.. pieces.GroupBy(p => firstCopy.GetValueOrDefault(KeyOf(p), KeyOf(p))).Select(g => g.ToList())];
    }

    private static void Match(List<RecordKey> records, Dictionary<RecordKey, RecordKey> firstCopy)
    {
        var tolerance = (long)StatisticsService.MirrorSkewTolerance.TotalMilliseconds;
        var pairs = new List<(long Skew, int Earlier, int Later)>();
        for (var i = 0; i < records.Count; i++)
        {
            for (var j = i + 1; j < records.Count && records[j].Start - records[i].Start <= tolerance; j++)
            {
                if (records[i].Stream != records[j].Stream)
                    pairs.Add((records[j].Start - records[i].Start, i, j));
            }
        }

        var copies = records.Select((_, i) => new List<int> { i }).ToArray();
        foreach (var (_, earlier, later) in pairs.Order())
        {
            var (into, from) = (copies[earlier], copies[later]);
            if (into == from
                || into.Any(a => from.Any(b =>
                    records[a].Stream == records[b].Stream || Math.Abs(records[a].Start - records[b].Start) > tolerance)))
                continue;
            into.AddRange(from);
            foreach (var record in from)
                copies[record] = into;
        }

        for (var i = 0; i < records.Count; i++)
            firstCopy[records[i]] = records[copies[i].Min()];
    }

    private static RecordKey KeyOf(TempBasal temp) =>
        new(temp.Id, temp.RecordStartMills, StatisticsService.TempBasalStreamKey(temp));

    private static Kind KindOf(TempBasal record) => record.Origin switch
    {
        _ when record.Device == StatisticsService.ScheduledBasalFillDevice => Kind.ScheduleFill,
        TempBasalOrigin.Scheduled or TempBasalOrigin.Inferred => Kind.Schedule,
        TempBasalOrigin.ExtendedBolus => Kind.ExtendedBolus,
        TempBasalOrigin.Suspended => Kind.NoDelivery,
        _ => record.DeliveredRate() == 0 ? Kind.NoDelivery : Kind.Temp,
    };
}
