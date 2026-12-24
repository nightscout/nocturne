using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// The temp basals behind delivered pieces (<see cref="StatisticsService.ClipOverlappingTempBasals"/>), each once
/// however many pieces it runs in and however many devices reported it. Every figure that counts temp basals counts
/// these, because clipping cuts one record in two around another device's, and leaves the end of a late copy.
/// </summary>
/// <remarks>
/// Records of different streams that start within <see cref="StatisticsService.MirrorSkewTolerance"/> of each other
/// are copies of one temp basal. Two of one stream are two, and so are two of a different <see cref="Kind"/>: a
/// suspension or a stretch of schedule beside a temp is no copy of it.
/// </remarks>
internal static class DistinctTempBasals
{
    private enum Kind { Temp, Schedule, ScheduleFill, Suspension, ExtendedBolus }

    /// <summary>The pieces of each temp basal, never empty, those of its first record first.</summary>
    public static List<List<TempBasal>> Of(IEnumerable<TempBasal> pieces) =>
        [.. pieces.GroupBy(KindOf).SelectMany(OfOneKind)];

    private static List<List<TempBasal>> OfOneKind(IEnumerable<TempBasal> pieces)
    {
        var records = pieces
            .GroupBy(t => (t.Id, t.RecordStartMills, Stream: StatisticsService.TempBasalStreamKey(t)))
            .OrderBy(r => r.Key.RecordStartMills);

        var distinct = new List<(long RecordStart, HashSet<string> Streams, List<TempBasal> Pieces)>();
        foreach (var record in records)
        {
            var (_, recordStart, stream) = record.Key;
            var copied = -1;
            for (var i = distinct.Count - 1;
                i >= 0 && recordStart - distinct[i].RecordStart <= StatisticsService.MirrorSkewTolerance.TotalMilliseconds;
                i--)
            {
                if (!distinct[i].Streams.Contains(stream))
                    copied = i;
            }
            if (copied < 0)
            {
                distinct.Add((recordStart, [stream], [.. record]));
                continue;
            }

            distinct[copied].Streams.Add(stream);
            distinct[copied].Pieces.AddRange(record);
        }

        return [.. distinct.Select(d => d.Pieces)];
    }

    private static Kind KindOf(TempBasal piece) => piece.Origin switch
    {
        _ when piece.Device == StatisticsService.ScheduledBasalFillDevice => Kind.ScheduleFill,
        TempBasalOrigin.Scheduled or TempBasalOrigin.Inferred => Kind.Schedule,
        TempBasalOrigin.Suspended => Kind.Suspension,
        TempBasalOrigin.ExtendedBolus => Kind.ExtendedBolus,
        _ => Kind.Temp,
    };
}
