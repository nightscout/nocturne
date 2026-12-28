using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class GlucoseGapsTests
{
    private const long Start = 1_700_000_000_000L;

    private static SensorGlucose Reading(double minutes) => new()
    {
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Start + (long)(minutes * 60000)).UtcDateTime,
        Mgdl = 100,
    };

    private static List<SensorGlucose> Series(params double[] minutesFromStart) =>
        [.. minutesFromStart.Select(Reading)];

    private static double[] Steps(double from, double step, int count) =>
        [.. Enumerable.Range(0, count).Select(i => from + i * step)];

    private static int[] StartIndexes(GlucoseRuns runs) =>
        [.. runs.Starts.Select((start, i) => (start, i)).Where(p => p.start).Select(p => p.i)];

    [Fact]
    public void TheLimitIsThreeCadencesAtTheEndOfTheSeries()
    {
        GlucoseGaps.Mark(Series(Steps(0, 5, 12))).LimitMinutes.Should().Be(15);
        GlucoseGaps.Mark(Series(Steps(0, 1, 30))).LimitMinutes.Should().Be(3);
    }

    [Fact]
    public void TheShortestLimitIsThatOfTheFastestStretch()
    {
        double[] minutes = [.. Steps(0, 5, 12), .. Steps(56, 1, 30), .. Steps(90, 5, 12)];

        var runs = GlucoseGaps.Mark(Series(minutes));

        runs.LimitMinutes.Should().Be(15);
        runs.ShortestLimitMinutes.Should().Be(3);
        GlucoseGaps.Mark(Series(Steps(0, 5, 12))).ShortestLimitMinutes.Should().Be(15);
    }

    [Fact]
    public void TheShortestLimitIsOnlyOfIntervalsInTheSeries()
    {
        GlucoseGaps.Mark(Series(0)).ShortestLimitMinutes.Should().BeNull();

        var two = GlucoseGaps.Mark(Series(0, 1));
        two.LimitMinutes.Should().Be(3);
        two.ShortestLimitMinutes.Should().Be(15);
    }

    [Fact]
    public void AGapOfMoreThanThreeCadencesStartsARun()
    {
        var readings = Series(0, 5, 10, 15, 20, 35.5, 40, 45);

        StartIndexes(GlucoseGaps.Mark(readings)).Should().Equal(5);
    }

    [Fact]
    public void AGapOfExactlyThreeCadencesDoesNotStartARun()
    {
        var readings = Series(0, 5, 10, 15, 20, 35, 40, 45);

        GlucoseGaps.Mark(readings).Starts.Should().OnlyContain(start => !start);
    }

    [Fact]
    public void EachStreamIsJudgedByItsOwnCadence()
    {
        var fiveMinute = Series(0, 5, 10, 15, 20, 25, 40);
        var oneMinute = Series(0, 1, 2, 3, 4, 5, 9);

        GlucoseGaps.Mark(fiveMinute).Starts.Last().Should().BeFalse();
        GlucoseGaps.Mark(oneMinute).Starts.Last().Should().BeTrue();
    }

    [Fact]
    public void FifteenMinuteReadingsAfterOneMinuteOnesInOneWindowStartNoRunButAHoleInThemDoes()
    {
        double[] minutes = [.. Steps(0, 1, 60), .. Steps(74, 15, 8)];
        var readings = Series(minutes);

        GlucoseGaps.Mark(readings).Starts.Should().OnlyContain(start => !start);

        double[] withHole = [.. Steps(0, 1, 60), .. Steps(74, 15, 8), .. Steps(74 + 7 * 15 + 60, 15, 4)];
        StartIndexes(GlucoseGaps.Mark(Series(withHole))).Should().Equal(68);
    }

    [Fact]
    public void ASwitchFromAOneMinuteSensorToAFiveMinuteOneInOneWindowIsJudgedByEachOwnCadence()
    {
        double[] minutes = [.. Steps(0, 1, 30), .. Steps(34, 5, 20)];
        GlucoseGaps.Mark(Series(minutes)).Starts.Should().OnlyContain(start => !start);

        double[] holeInFiveMinute = [.. Steps(0, 1, 30), .. Steps(34, 5, 10), .. Steps(34 + 9 * 5 + 30, 5, 10)];
        StartIndexes(GlucoseGaps.Mark(Series(holeInFiveMinute))).Should().Equal(40);

        double[] holeInOneMinute = [.. Steps(0, 1, 15), .. Steps(19, 1, 15), .. Steps(38, 5, 10)];
        StartIndexes(GlucoseGaps.Mark(Series(holeInOneMinute))).Should().Equal(15);
    }

    [Fact]
    public void TheFirstReadingIsJudgedAgainstTheOneBeforeTheSeries()
    {
        var readings = Series(30, 35, 40);

        GlucoseGaps.Mark(readings, Reading(0)).Starts[0].Should().BeTrue();
        GlucoseGaps.Mark(readings, Reading(28)).Starts[0].Should().BeFalse();
        GlucoseGaps.Mark(readings).Starts[0].Should().BeFalse();
    }

    [Fact]
    public void OnlyAGapAsLongAsABucketStartsARunInAThinnedSeries()
    {
        var readings = Series(0, 5, 10, 30, 35, 40, 100, 105, 110);
        var runs = GlucoseGaps.Mark(readings);
        StartIndexes(runs).Should().Equal(3, 6);

        int[] StartsAt(double bucketMinutes) =>
            [.. GlucoseGaps.StartsAcrossBuckets(readings, runs, (long)(bucketMinutes * 60000)).Select((s, i) => (s, i)).Where(p => p.s).Select(p => p.i)];

        StartsAt(20).Should().Equal(3, 6);
        StartsAt(21).Should().Equal(6);
        StartsAt(61).Should().BeEmpty();
    }
}
