using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// Where a glucose line must break: between two trusted readings of one stream that are further
/// apart than <see cref="GapCadences"/> of that stream's cadence (<see cref="GlucoseCadence"/>).
/// Readings the sensor marked invalid are not in the series, so they neither bridge a gap nor
/// close one.
/// </summary>
public static class GlucoseGaps
{
    /// <summary>How many cadences apart two consecutive readings may be before the line breaks.</summary>
    public const int GapCadences = 3;

    /// <summary>
    /// The longest interval between two readings of the time-ordered trusted series
    /// <paramref name="sortedTrusted"/> that does not break the line: <see cref="GapCadences"/> times
    /// the series' cadence.
    /// </summary>
    public static double LimitMinutes(IList<SensorGlucose> sortedTrusted) =>
        GapCadences * GlucoseCadence.SeriesCadenceMinutes(GlucoseCadence.ReadingIntervals(sortedTrusted));

    /// <summary>
    /// For each reading of <paramref name="sortedTrusted"/>, whether it starts a new run: its
    /// previous reading is more than <paramref name="limitMinutes"/> earlier. The first reading
    /// is judged against <paramref name="before"/>, the stream's last trusted reading before the
    /// series, and starts no run when there is none.
    /// </summary>
    public static bool[] RunStarts(IList<SensorGlucose> sortedTrusted, double limitMinutes, SensorGlucose? before = null)
    {
        var limitMillis = limitMinutes * 60000.0;
        var starts = new bool[sortedTrusted.Count];
        for (var i = 0; i < sortedTrusted.Count; i++)
        {
            var previousMills = i > 0 ? sortedTrusted[i - 1].Mills : before?.Mills;
            starts[i] = previousMills is { } previous && sortedTrusted[i].Mills - previous > limitMillis;
        }

        return starts;
    }
}
