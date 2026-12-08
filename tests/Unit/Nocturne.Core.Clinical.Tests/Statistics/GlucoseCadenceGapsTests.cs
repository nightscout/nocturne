using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class GlucoseCadenceGapsTests
{
    private const long Start = 1_700_000_000_000L;

    private static List<SensorGlucose> Series(params double[] minutesFromStart) =>
        [.. minutesFromStart.Select(m => new SensorGlucose
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Start + (long)(m * 60000)).UtcDateTime,
            Mgdl = 100,
        })];

    private static List<SensorGlucose> Steady(double cadence, int count) =>
        Series([.. Enumerable.Range(0, count).Select(i => i * cadence)]);

    [Fact]
    public void LimitIsThreeCadencesOfTheSeries()
    {
        GlucoseGaps.LimitMinutes(Steady(5, 12)).Should().Be(15);
        GlucoseGaps.LimitMinutes(Steady(1, 30)).Should().Be(3);
    }

    [Fact]
    public void AGapOfMoreThanThreeCadencesStartsARun()
    {
        var readings = Series(0, 5, 10, 15, 20, 25.5 + 10, 40, 45);
        // Median interval is 5 minutes; 20 to 35.5 is 15.5 minutes, more than 15.
        var limit = GlucoseGaps.LimitMinutes(readings);

        GlucoseGaps.RunStarts(readings, limit).Should().Equal(false, false, false, false, false, true, false, false);
    }

    [Fact]
    public void AGapOfExactlyThreeCadencesDoesNotStartARun()
    {
        var readings = Series(0, 5, 10, 15, 20, 35, 40, 45);

        GlucoseGaps.RunStarts(readings, GlucoseGaps.LimitMinutes(readings)).Should().OnlyContain(start => !start);
    }

    [Fact]
    public void InvalidReadingsLeftOutOfTheSeriesDoNotCloseAGap()
    {
        var trusted = Series(0, 5, 10, 15, 20, 45, 50, 55);

        GlucoseGaps.RunStarts(trusted, GlucoseGaps.LimitMinutes(trusted))
            .Select((start, i) => (start, i)).Where(p => p.start).Select(p => p.i).Should().Equal(5);
    }

    [Fact]
    public void EachStreamIsJudgedByItsOwnCadence()
    {
        var fiveMinute = Series(0, 5, 10, 15, 20, 25, 40);
        var oneMinute = Series(0, 1, 2, 3, 4, 5, 9);

        // The same 15 and 4 minute steps: a gap in the one-minute stream, not in the five-minute one.
        GlucoseGaps.RunStarts(fiveMinute, GlucoseGaps.LimitMinutes(fiveMinute)).Last().Should().BeFalse();
        GlucoseGaps.RunStarts(oneMinute, GlucoseGaps.LimitMinutes(oneMinute)).Last().Should().BeTrue();
    }

    [Fact]
    public void TheFirstReadingIsJudgedAgainstTheOneBeforeTheSeries()
    {
        var readings = Series(30, 35, 40);
        var before = Series(0)[0];
        var recent = Series(28)[0];

        GlucoseGaps.RunStarts(readings, 15, before)[0].Should().BeTrue();
        GlucoseGaps.RunStarts(readings, 15, recent)[0].Should().BeFalse();
        GlucoseGaps.RunStarts(readings, 15)[0].Should().BeFalse();
    }
}
