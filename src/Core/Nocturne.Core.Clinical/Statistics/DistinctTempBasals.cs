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
/// no piece of would otherwise free its place for the next temp of its device. A cancel, which ends where it starts,
/// is a kind of its own: it is no copy of the temp that starts with it.
/// </remarks>
internal sealed class DistinctTempBasals
{
    private enum Kind { Cancel, Temp, NoDelivery, Schedule, ScheduleFill, ExtendedBolus }

    // No id: clipping leaves one of two records of a stream with one start, and which one depends on their order.
    private readonly record struct RecordKey(Kind Kind, long Start, string Stream);

    private readonly Dictionary<RecordKey, RecordKey> _firstCopy = [];

    /// <param name="records">The records whose delivered pieces are counted.</param>
    public DistinctTempBasals(IEnumerable<TempBasal> records)
    {
        foreach (var kind in records.Select(KeyOf).Distinct().GroupBy(r => r.Kind))
            Match([.. kind.OrderBy(r => r.Start).ThenBy(r => r.Stream, StringComparer.Ordinal)]);
    }

    /// <summary>The pieces of each temp basal, never empty.</summary>
    /// <param name="pieces">Pieces of the records. One of no record, as a suspension's, is its own.</param>
    public List<List<TempBasal>> Of(IEnumerable<TempBasal> pieces) =>
        [.. pieces.GroupBy(p => _firstCopy.GetValueOrDefault(KeyOf(p), KeyOf(p))).Select(g => g.ToList())];

    private void Match(List<RecordKey> records)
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
            _firstCopy[records[i]] = records[copies[i].Min()];
    }

    private static RecordKey KeyOf(TempBasal temp) =>
        new(KindOf(temp), temp.RecordStartMills, StatisticsService.TempBasalStreamKey(temp));

    private static Kind KindOf(TempBasal record) => record.Origin switch
    {
        _ when record.EndMills == record.StartMills => Kind.Cancel,
        _ when record.Device == StatisticsService.ScheduledBasalFillDevice => Kind.ScheduleFill,
        // The rest of a record whose start runs at the schedule, so the two are one record
        _ when record.ContinuesABolus => Kind.Schedule,
        TempBasalOrigin.Scheduled or TempBasalOrigin.Inferred => Kind.Schedule,
        TempBasalOrigin.ExtendedBolus => Kind.ExtendedBolus,
        TempBasalOrigin.Suspended => Kind.NoDelivery,
        _ => GaveNothing(record) ? Kind.NoDelivery : Kind.Temp,
    };

    /// <summary>Of any schedule, -100 percent is nothing, so it says so where no rate is known.</summary>
    private static bool GaveNothing(TempBasal record) =>
        (record.DeliveredRate() ?? (record.Percent <= -100 || record.ReportedPercent <= -100 ? 0 : null)) == 0;
}
