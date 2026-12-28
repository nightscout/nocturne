using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// Where a trusted series' line starts a new run, the longest interval a reading added after it may
/// follow its last one by without starting one, and the shortest limit any interval of the series is
/// judged by, null where there is no interval to judge.
/// </summary>
public sealed record GlucoseRuns(bool[] Starts, double LimitMinutes, double? ShortestLimitMinutes);

/// <summary>
/// Where a glucose line must break: between two trusted readings of one stream that are further
/// apart than <see cref="GapCadences"/> of the stream's local cadence there
/// (<see cref="GlucoseCadence.LocalCadenceMinutes"/>), so a window that mixes cadences judges each
/// stretch by its own. Readings the sensor marked invalid are not in the series, so they neither
/// bridge a gap nor close one.
/// </summary>
public static class GlucoseGaps
{
    private const int GapCadences = 3;

    /// <summary>
    /// How far before a window to look for the reading its first one is judged against: no
    /// interval longer than this is excused by any cadence, so a reading further back always
    /// leaves a gap, and the seam of two windows is marked where they merge.
    /// </summary>
    public const double LookBackMinutes = GapCadences * GlucoseCadence.MaxCadenceMinutes;

    /// <summary>
    /// For each reading of the time-ordered trusted series <paramref name="sortedTrusted"/>,
    /// whether it starts a run, judged against the reading before it, and for the first reading
    /// against <paramref name="before"/>, the stream's last trusted reading before the series
    /// (none starts no run). The limit is <see cref="GapCadences"/> times the local cadence at the
    /// end of the series.
    /// </summary>
    public static GlucoseRuns Mark(IList<SensorGlucose> sortedTrusted, SensorGlucose? before = null)
    {
        var series = before is null ? sortedTrusted : [before, .. sortedTrusted];
        var intervals = GlucoseCadence.ReadingIntervals(series);
        var offset = before is null ? 0 : 1;

        double? shortestLimit = null;
        var starts = new bool[sortedTrusted.Count];
        for (var i = 0; i < starts.Length; i++)
        {
            var interval = i + offset - 1;
            if (interval < 0)
                continue;

            var limit = LimitMinutes(intervals, interval);
            starts[i] = intervals[interval] > limit;
            shortestLimit = Math.Min(shortestLimit ?? limit, limit);
        }

        return new GlucoseRuns(
            starts,
            LimitMinutes(intervals, intervals.Length),
            shortestLimit);
    }

    /// <summary>
    /// The longest that interval <paramref name="index"/> of a series may be without being a gap; an index past
    /// the last one is judged by the end of the series.
    /// </summary>
    internal static double LimitMinutes(double[] intervals, int index) =>
        GapCadences * GlucoseCadence.LocalCadenceMinutes(intervals, index);

    /// <summary>
    /// For each reading <paramref name="runs"/> marks, whether it still starts a run once the series is thinned to
    /// buckets of <paramref name="bucketMills"/>: the gap before it is at least as long as a bucket. Such a reading is
    /// the first of its bucket, so the bucket's point starts a run when its first reading does. A shorter gap is no
    /// break between points a bucket apart, wherever the bucket's edge falls in it.
    /// </summary>
    public static bool[] StartsAcrossBuckets(IList<SensorGlucose> sortedTrusted, GlucoseRuns runs, long bucketMills) =>
        [.. runs.Starts.Select((starts, i) =>
            starts && i > 0 && sortedTrusted[i].Mills - sortedTrusted[i - 1].Mills >= bucketMills)];
}
