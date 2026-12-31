using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>Which side of a range a reading is on.</summary>
internal enum RangeSide
{
    Below,
    Within,
    Above,
}

/// <summary>
/// How much time each glucose reading stands for, read off the spacing of the readings
/// themselves.
/// </summary>
internal static class GlucoseCadence
{
    /// <summary>
    /// The cadence assumed where nothing publishes one: a series showing no interval of its own,
    /// or a device the catalogue carries no <see cref="CgmDeviceWindow.CadenceMinutes"/> for.
    /// </summary>
    internal const double DefaultCadenceMinutes = 5;

    /// <summary>
    /// How many intervals either side of a reading its local cadence is taken over. Even, so that
    /// when two uploaders interleave, and short and long intervals alternate, each side holds as
    /// many of one as of the other and the median falls between them. An odd radius gives the
    /// intervals on either side of a long one a majority of short ones, and caps its credit at
    /// twice the short one.
    /// </summary>
    private const int LocalCadenceRadius = 4;

    /// <summary>
    /// The slowest cadence any CGM reports at: fifteen-minute history. No local cadence is taken
    /// to be slower, so an interval longer than twice this is always a gap.
    /// </summary>
    internal const double MaxCadenceMinutes = 15;

    /// <summary>
    /// The longest interval that counts as evidence of a cadence: the slowest cadence plus two
    /// minutes, where fifteen-minute history jitters by seconds. No CGM reports at a longer
    /// spacing, so a longer interval is a dropout, and dropouts next to each other must not set
    /// the cadence that would excuse them.
    /// </summary>
    internal const double MaxCadenceEvidenceMinutes = MaxCadenceMinutes + 2;

    /// <summary>
    /// The shortest interval that counts as evidence of a cadence: three quarters of the fastest
    /// cadence any CGM reports at, one minute. A shorter interval is two uploads of readings
    /// that are not a sensor's consecutive readings, and a series of them would otherwise set a
    /// cadence of seconds and cap every reading's credit there.
    /// </summary>
    private const double MinCadenceEvidenceMinutes = 0.75;

    /// <summary>
    /// How far after the first reading of an instant another reading still belongs to it: half
    /// the fastest cadence, one minute. Two uploaders posting one reading land seconds apart and
    /// fold into one instant, while a one-minute sensor's next reading, even with the few seconds
    /// of jitter uploads show, is twice as far away and never folds. The window is measured from
    /// the instant's first reading rather than chained, so a dense stream cannot fold into one.
    /// </summary>
    private const long InstantWindowMillis = 30_000;

    /// <summary>
    /// One reading per instant of a time-ordered series: readings within
    /// <see cref="InstantWindowMillis"/> of an instant's first reading are one instant. The reading
    /// is chosen the same way whatever order they arrive in: the lowest if any is below range,
    /// otherwise the highest if any is above range, otherwise the lowest. The choice leans towards
    /// the reading that would matter more if it were the true one, which for disagreeing sources
    /// is a low.
    /// </summary>
    internal static List<SensorGlucose> Instants(
        IList<SensorGlucose> sortedEntries,
        GlycemicThresholds thresholds)
    {
        var zones = GlucoseStatistics.ExcludingZones(thresholds);
        return Instants(sortedEntries, reading => (ExcludingZone)zones.Classify(reading.Mgdl) switch
        {
            ExcludingZone.VeryLow or ExcludingZone.Low => RangeSide.Below,
            ExcludingZone.VeryHigh or ExcludingZone.High => RangeSide.Above,
            _ => RangeSide.Within,
        });
    }

    /// <summary>
    /// <see cref="Instants(IList{SensorGlucose}, GlycemicThresholds)"/> where
    /// <paramref name="sideOf"/> says which side of the range a reading is on, for a range that is
    /// not one set of thresholds, such as a schedule that moves through the day.
    /// </summary>
    internal static List<SensorGlucose> Instants(
        IList<SensorGlucose> sortedEntries,
        Func<SensorGlucose, RangeSide> sideOf)
    {
        var instants = new List<SensorGlucose>(sortedEntries.Count);
        for (var first = 0; first < sortedEntries.Count;)
        {
            var last = first;
            while (last + 1 < sortedEntries.Count
                && sortedEntries[last + 1].Mills - sortedEntries[first].Mills <= InstantWindowMillis)
            {
                last++;
            }

            SensorGlucose? lowest = null, highest = null, lowestBelow = null, highestAbove = null;
            for (var j = first; j <= last; j++)
            {
                var reading = sortedEntries[j];
                if (lowest is null || reading.Mgdl < lowest.Mgdl)
                    lowest = reading;
                if (highest is null || reading.Mgdl > highest.Mgdl)
                    highest = reading;

                switch (sideOf(reading))
                {
                    case RangeSide.Below:
                        if (lowestBelow is null || reading.Mgdl < lowestBelow.Mgdl)
                            lowestBelow = reading;
                        break;
                    case RangeSide.Above:
                        if (highestAbove is null || reading.Mgdl > highestAbove.Mgdl)
                            highestAbove = reading;
                        break;
                }
            }

            instants.Add(lowestBelow ?? highestAbove ?? lowest!);
            first = last + 1;
        }

        return instants;
    }

    /// <summary>
    /// The minutes from each reading to the next, in series order; empty for a series of one.
    /// </summary>
    internal static double[] ReadingIntervals(IList<SensorGlucose> sortedEntries)
    {
        var intervals = new double[Math.Max(sortedEntries.Count - 1, 0)];
        for (var i = 1; i < sortedEntries.Count; i++)
            intervals[i - 1] = (sortedEntries[i].Mills - sortedEntries[i - 1].Mills) / 60000.0;

        return intervals;
    }

    /// <summary>
    /// <paramref name="minutes"/> as a percentage of <paramref name="coveredMinutes"/>, the sum of
    /// <see cref="ReadingMinutes"/>; zero when nothing is covered.
    /// </summary>
    internal static double PercentOfCovered(double minutes, double coveredMinutes) =>
        coveredMinutes > 0 ? minutes / coveredMinutes * 100 : 0;

    /// <summary>
    /// The cadence the series reports about itself: the median of its intervals, which a sensor
    /// outage or a warmup cannot drag the way it would a mean. Of two in the middle it is the longer,
    /// as nothing is sent at an interval between two. Intervals shorter than
    /// <see cref="MinCadenceEvidenceMinutes"/> are excluded, and a series with none left falls back
    /// to <see cref="DefaultCadenceMinutes"/>.
    /// </summary>
    internal static double SeriesCadenceMinutes(IEnumerable<double> intervals)
    {
        var elapsed = GlucoseStatistics.Ascending(
            intervals.Where(interval => interval >= MinCadenceEvidenceMinutes));
        return elapsed.Length == 0 ? DefaultCadenceMinutes : elapsed[elapsed.Length / 2];
    }

    /// <summary>
    /// The intervals a source can send at that are longer than the fastest CGM's own, longest first.
    /// </summary>
    private static readonly double[] SourceIntervals = [MaxCadenceMinutes, 5];

    /// <summary>
    /// How much of one of <see cref="SourceIntervals"/> an interval must reach. A poll every five minutes of a sensor that
    /// reads every minute often finds the reading of the fourth.
    /// </summary>
    private const double SourceIntervalShare = 0.75;

    /// <summary>
    /// How many of the sensor's own intervals one must be longer than to be the source's: two are one lost reading:
    /// four minutes for a two-minute sensor.
    /// </summary>
    private const double LostReadingIntervals = 2.25;

    /// <summary>The fewest intervals that show what a source sends at: an hour of fifteen-minute history.</summary>
    private const int MinSourceIntervals = 4;

    /// <summary>
    /// The longest of <see cref="SourceIntervals"/> that three quarters of <paramref name="intervals"/> reach, for a sensor
    /// that reads every <paramref name="sensorMinutes"/>; zero when they reach none, and null when too few of them are
    /// evidence (<see cref="MinCadenceEvidenceMinutes"/> to <see cref="MaxCadenceEvidenceMinutes"/>).
    /// </summary>
    /// <remarks>
    /// Lost readings leave longer intervals beside the usual ones. The median of a series that lost many is the length of
    /// a dropout, and would count the time without readings as covered. The shortest quarter still shows how often the
    /// source sends.
    /// </remarks>
    internal static double? SourceIntervalMinutes(IEnumerable<double> intervals, double sensorMinutes)
    {
        if (ShortestQuarterMinutes(intervals) is not { } shortest)
            return null;

        return shortest < sensorMinutes * LostReadingIntervals
            ? 0
            : SourceIntervals.FirstOrDefault(interval => shortest >= interval * SourceIntervalShare);
    }

    /// <summary>
    /// The interval that a quarter of <paramref name="intervals"/> do not exceed, or null when too few of them are evidence
    /// (<see cref="MinCadenceEvidenceMinutes"/> to <see cref="MaxCadenceEvidenceMinutes"/>).
    /// </summary>
    internal static double? ShortestQuarterMinutes(IEnumerable<double> intervals)
    {
        var shown = GlucoseStatistics.Ascending(
            intervals.Where(interval => interval is >= MinCadenceEvidenceMinutes and <= MaxCadenceEvidenceMinutes));
        return shown.Length < MinSourceIntervals ? null : GlucoseStatistics.Percentile(shown, 25);
    }

    /// <summary>The fewest intervals that show a steady cadence: a few scans or lost readings are one length by chance.</summary>
    private const int MinSteadyIntervals = 8;

    /// <summary>
    /// The cadence of a day that shows a steady one (<see cref="SeriesCadenceMinutes"/>), or null. A quarter of
    /// <paramref name="intervals"/> can be longer: about twice the cadence after a lost reading, and no other length. Scans and
    /// a second app that posts the readings again split an interval in a short one and a long one.
    /// </summary>
    internal static double? SteadyCadenceMinutes(double[] intervals)
    {
        var elapsed = GlucoseStatistics.Ascending(intervals.Where(interval => interval >= MinCadenceEvidenceMinutes));
        var cadence = SeriesCadenceMinutes(elapsed);
        return elapsed.Length >= MinSteadyIntervals
            && cadence <= MaxCadenceEvidenceMinutes
            && GlucoseStatistics.Percentile(elapsed, 25) >= cadence * SourceIntervalShare
            && GlucoseStatistics.Percentile(elapsed, 75) / cadence is <= 1 / SourceIntervalShare or (>= 1.75 and <= LostReadingIntervals)
                ? cadence
                : null;
    }

    /// <summary>
    /// Whether <paramref name="intervals"/> can be those of a source at <paramref name="cadence"/> that scans or a second app
    /// split in two: two in a row then add up to it. Those of a faster source that lost readings do not.
    /// </summary>
    internal static bool CanSplit(double cadence, double[] intervals)
    {
        var shown = intervals.Where(interval => interval is >= MinCadenceEvidenceMinutes and <= MaxCadenceEvidenceMinutes).ToList();
        var pairs = GlucoseStatistics.Ascending(shown.Zip(shown.Skip(1), (one, next) => one + next));
        return GlucoseStatistics.Percentile(pairs, 10) >= cadence * SourceIntervalShare;
    }

    /// <summary>
    /// How many intervals in a row show that the source sent less often for a time. Lost readings leave long intervals too,
    /// but so many of one length in a row hardly ever.
    /// </summary>
    private const int SlowerRunIntervals = 8;

    /// <summary>
    /// How many times the shortest the longest interval of such a run is at most. A poll every five minutes gives four to six
    /// minutes, less half a minute where a second app posts each reading again. A lost reading gives twice the shortest.
    /// </summary>
    private const double SlowerRunSpread = 1.75;

    /// <summary>
    /// Raises <paramref name="minutes"/>, what each reading of a time-ordered series stands for, where the source sent less
    /// often for a part of a day (<see cref="SlowerRunIntervals"/>): to the median interval of that part.
    /// </summary>
    internal static void RaiseSlowerRuns(double[] intervals, double[] minutes)
    {
        for (var first = 0; first < intervals.Length;)
        {
            if (intervals[first] < MinCadenceEvidenceMinutes)
            {
                first++;
                continue;
            }

            var run = new List<double>();
            var (shortest, longest) = (double.MaxValue, 0.0);
            var end = first;
            for (; end < intervals.Length; end++)
            {
                var interval = intervals[end];
                if (interval < MinCadenceEvidenceMinutes)
                    continue;
                (shortest, longest) = (Math.Min(shortest, interval), Math.Max(longest, interval));
                if (interval > MaxCadenceEvidenceMinutes
                    || interval < minutes[end] * LostReadingIntervals
                    || longest > shortest * SlowerRunSpread)
                    break;
                run.Add(interval);
            }

            if (run.Count < SlowerRunIntervals)
            {
                first++;
                continue;
            }

            var sent = SeriesCadenceMinutes(run);
            for (var i = first; i <= end; i++)
                minutes[i] = Math.Max(minutes[i], sent);
            first = end + 1;
        }
    }

    /// <summary>
    /// The minutes each reading of a time-ordered series stands for, and whether a gap follows it.
    /// A reading stands for the interval to the next one, up to twice the cadence of the intervals
    /// around it, unless that interval is a gap: longer than both
    /// <see cref="GlucoseEpisodeDetector.EpisodeMinutes"/> and twice that cadence. A reading before
    /// a gap, like the final reading, stands for one cadence, so time the sensor did not cover is
    /// credited to no zone. The cap makes the credit continuous across the gap boundary: a
    /// five-minute sensor missing two readings credits the reading before them at most ten
    /// minutes whether the interval is a hair under fifteen or a hair over.
    /// <para>
    /// The cadence is local rather than the series median because one window can hold several —
    /// a switch from a one-minute sensor to a five-minute one, or fifteen-minute history among a
    /// device's live readings — and a window-wide median would credit each slower reading a
    /// fraction of the time it stands for, or treat every one of its intervals as a gap. The
    /// fifteen-minute floor keeps any interval an episode could not have been missed in from
    /// counting as a gap, whatever the cadence.
    /// </para>
    /// </summary>
    internal static (double[] Minutes, bool[] GapAfter) ReadingMinutes(IList<SensorGlucose> sortedEntries)
    {
        var minutes = new double[sortedEntries.Count];
        var gapAfter = new bool[sortedEntries.Count];
        var intervals = ReadingIntervals(sortedEntries);

        for (var i = 0; i < sortedEntries.Count; i++)
        {
            var cadence = LocalCadenceMinutes(intervals, i);
            if (i < intervals.Length
                && intervals[i] <= Math.Max(GlucoseEpisodeDetector.EpisodeMinutes, cadence * 2))
            {
                minutes[i] = Math.Min(intervals[i], cadence * 2);
            }
            else
            {
                minutes[i] = cadence;
                gapAfter[i] = i < intervals.Length;
            }
        }

        return (minutes, gapAfter);
    }

    /// <summary>
    /// The median of the intervals within <see cref="LocalCadenceRadius"/> of the interval following
    /// reading <paramref name="index"/> that are evidence of a cadence (between
    /// <see cref="MinCadenceEvidenceMinutes"/> and <see cref="MaxCadenceEvidenceMinutes"/>), capped at <see cref="MaxCadenceMinutes"/>. The
    /// interval itself is excluded so a gap does not vouch for itself. With no evidence nearby,
    /// <see cref="DefaultCadenceMinutes"/>. That includes the first reading of a two-reading series,
    /// whose only nearby interval is its own: on a fifteen-minute sensor it is judged, and
    /// credited, against a five-minute cadence. Longer series give every reading neighbours.
    /// </summary>
    internal static double LocalCadenceMinutes(double[] intervals, int index)
    {
        // Runs for every reading of a report's window, so it must not allocate.
        Span<double> around = stackalloc double[LocalCadenceRadius * 2];
        var count = 0;
        var last = Math.Min(index + LocalCadenceRadius, intervals.Length - 1);
        for (var j = Math.Max(index - LocalCadenceRadius, 0); j <= last; j++)
        {
            var interval = intervals[j];
            if (j == index || interval is not (>= MinCadenceEvidenceMinutes and <= MaxCadenceEvidenceMinutes))
                continue;

            var at = count++;
            for (; at > 0 && around[at - 1] > interval; at--)
                around[at] = around[at - 1];
            around[at] = interval;
        }

        if (count == 0)
            return DefaultCadenceMinutes;

        return Math.Min(GlucoseStatistics.Median(around[..count]), MaxCadenceMinutes);
    }
}
