using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.Wrapped.SyntheticGlucose;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class GlucoseCoincidenceFactsTests
{
    private static readonly WrappedWindow FirstHalf = Window(Date(1, 1), Date(6, 30));

    private static List<SensorGlucose> DateReadings(params (int Month, int Day)[] dates) =>
        dates.Select(date => At(new DateTime(2026, date.Month, date.Day, 12, 0, 0), Mmol(date.Day + date.Month / 10.0))).ToList();

    [Fact]
    public void DateMatch_CountsDaysAReadingShowedTheDate_InMmol()
    {
        var readings = DateReadings((1, 1), (2, 2), (3, 3), (4, 4), (5, 7));

        var match = Compute(readings, FirstHalf, GlucoseUnit.Mmol).DateMatch;

        match.Should().NotBeNull();
        match!.Count.Should().Be(5);
        match.Days.Should().Equal(0, 32, 61, 93, 126);
        match.Days.Should().Contain(match.Example.Day);
        var date = Date(1, 1).AddDays(match.Example.Day);
        match.Example.Value.Should().Be((date.Day * 10 + date.Month) / 10.0);
    }

    [Fact]
    public void DateMatch_CountsADayOnce()
    {
        var readings = DateReadings((1, 1), (2, 2), (3, 3), (4, 4));
        readings.Add(At(new DateTime(2026, 4, 4, 12, 5, 0), Mmol(4.4)));

        Compute(readings, FirstHalf, GlucoseUnit.Mmol).DateMatch.Should().BeNull();
    }

    [Fact]
    public void DateMatch_IsMmolOnly()
    {
        var readings = DateReadings((1, 1), (2, 2), (3, 3), (4, 4), (5, 7));

        Compute(readings, FirstHalf, GlucoseUnit.MgDl).DateMatch.Should().BeNull();
    }

    [Fact]
    public void DateMatch_LeavesOutOctoberToDecember()
    {
        var readings = Enumerable.Range(1, 5)
            .Select(day => At(new DateTime(2026, 10, day, 12, 0, 0), Mmol(day + 1.0)))
            .ToList();

        Compute(readings, Year, GlucoseUnit.Mmol).DateMatch.Should().BeNull();
    }

    [Fact]
    public void ClockMatch_InMmol_ReadsTheHourAndTensOfMinutes()
    {
        var readings = Enumerable.Range(1, 5)
            .Select(day => At(new DateTime(2026, 1, day, 12, 30 + day, 0), Mmol(12.3)))
            .Append(At(new DateTime(2026, 1, 6, 12, 40, 0), Mmol(12.3)))
            .ToList();

        var match = Compute(readings, Window(Date(1, 1), Date(1, 31)), GlucoseUnit.Mmol).ClockMatch;

        match.Should().NotBeNull();
        match!.Count.Should().Be(5);
        match.Matches.Should().OnlyContain(m => m.Value == 12.3 && m.Minute / 10 == 75);
        match.Matches.Should().Contain(match.Example);
    }

    [Fact]
    public void ClockMatch_InMgdl_ReadsTheTwelveHourTime()
    {
        var readings = new[]
        {
            At(new DateTime(2026, 1, 1, 13, 23, 0), 123),
            At(new DateTime(2026, 1, 2, 1, 23, 0), 123),
            At(new DateTime(2026, 1, 3, 14, 5, 0), 205),
            At(new DateTime(2026, 1, 4, 12, 59, 0), 159),
            At(new DateTime(2026, 1, 5, 3, 0, 0), 300),
            At(new DateTime(2026, 1, 6, 13, 23, 0), 133),
            At(new DateTime(2026, 1, 7, 17, 55, 0), 555),
        };

        var match = Compute(readings, Window(Date(1, 1), Date(1, 31))).ClockMatch;

        match.Should().NotBeNull();
        match!.Count.Should().Be(5);
        match.Matches.Select(m => m.Value).Should().Equal(123, 123, 205, 300, 555);
        match.Matches.Select(m => m.Minute).Should().Equal(13 * 60 + 23, 60 + 23, 14 * 60 + 5, 3 * 60, 17 * 60 + 55);
    }

    [Fact]
    public void ClockMatch_NeedsFive()
    {
        var readings = new[]
        {
            At(new DateTime(2026, 1, 1, 13, 23, 0), 123),
            At(new DateTime(2026, 1, 2, 1, 23, 0), 123),
            At(new DateTime(2026, 1, 3, 14, 5, 0), 205),
            At(new DateTime(2026, 1, 4, 12, 59, 0), 159),
        };

        Compute(readings, Window(Date(1, 1), Date(1, 31))).ClockMatch.Should().BeNull();
    }

    private static List<SensorGlucose> NoonMidnight(int days, double midnight, double noon) =>
        Enumerable.Range(0, days)
            .SelectMany(day => new[]
            {
                At(new DateTime(2026, 1, 1 + day, 0, 2, 0), midnight),
                At(new DateTime(2026, 1, 1 + day, 12, 0, 0), noon),
            })
            .ToList();

    [Fact]
    public void NoonMidnight_CountsDaysThatShowedTheSameValueAtBoth()
    {
        var readings = NoonMidnight(5, 120, 120);
        readings.Add(At(new DateTime(2026, 1, 9, 23, 57, 0), 150));
        readings.Add(At(new DateTime(2026, 1, 10, 12, 4, 0), 150));
        readings.Add(At(new DateTime(2026, 1, 20, 0, 0, 0), 120));
        readings.Add(At(new DateTime(2026, 1, 20, 12, 0, 0), 130));

        var match = Compute(readings, Window(Date(1, 1), Date(1, 31))).NoonMidnight;

        match.Should().NotBeNull();
        match!.Count.Should().Be(6);
        match.MatchedDays.Should().Equal(0, 1, 2, 3, 4, 9);
        match.Pairs.Should().HaveCount(7);
        match.Pairs.Should().ContainEquivalentOf(new NoonMidnightPair(19, 120, 130));
    }

    [Fact]
    public void NoonMidnight_ComparesDisplayedValues()
    {
        var readings = NoonMidnight(5, 120, 121);

        Compute(readings, Window(Date(1, 1), Date(1, 31)), GlucoseUnit.Mmol).NoonMidnight!.Count.Should().Be(5);
        Compute(readings, Window(Date(1, 1), Date(1, 31)), GlucoseUnit.MgDl).NoonMidnight.Should().BeNull();
    }

    [Fact]
    public void NoonMidnight_IgnoresReadingsMoreThanFiveMinutesAway()
    {
        var readings = Enumerable.Range(0, 5)
            .SelectMany(day => new[]
            {
                At(new DateTime(2026, 1, 1 + day, 0, 6, 0), 120),
                At(new DateTime(2026, 1, 1 + day, 12, 0, 0), 120),
            })
            .ToList();

        Compute(readings, Window(Date(1, 1), Date(1, 31))).NoonMidnight.Should().BeNull();
    }

    private static IEnumerable<double> RunOf(int length, double mgdl) =>
        Enumerable.Repeat(mgdl, length).Append(150);

    [Fact]
    public void FiveInARow_CountsRunsOfFiveOrMore_AndShowsTheLongest()
    {
        var values = RunOf(5, 100).Concat(RunOf(4, 110)).Concat(RunOf(5, 120))
            .Concat(RunOf(6, 130)).Concat(RunOf(5, 140)).Concat(RunOf(5, 160));
        var readings = Sequence(new DateTime(2026, 1, 1, 3, 0, 0), values);

        var fact = Compute(readings, Window(Date(1, 1), Date(1, 1))).FiveInARow;

        fact.Should().NotBeNull();
        fact!.Count.Should().Be(5);
        fact.Runs.Select(run => run.Value).Should().Equal(100, 120, 130, 140, 160);
        fact.Example.Should().Be(new SameValueRun(0, 3 * 60 + 17 * 5, 130, 6));
    }

    [Fact]
    public void FiveInARow_LeavesOutAStuckSensor()
    {
        var values = RunOf(5, 100).Concat(RunOf(5, 120)).Concat(RunOf(5, 130)).Concat(RunOf(5, 140))
            .Concat(RunOf(7, 160));
        var readings = Sequence(new DateTime(2026, 1, 1, 3, 0, 0), values);

        Compute(readings, Window(Date(1, 1), Date(1, 1))).FiveInARow.Should().BeNull();
    }

    [Fact]
    public void FiveInARow_InMmol_ComparesDisplayedValues()
    {
        var steady = new[] { 99, 100, 99.5, 100, 99 };
        var values = Enumerable.Range(0, 5).SelectMany(_ => steady.Append(150));
        var readings = Sequence(new DateTime(2026, 1, 1, 3, 0, 0), values);

        Compute(readings, Window(Date(1, 1), Date(1, 1)), GlucoseUnit.Mmol).FiveInARow!.Count.Should().Be(5);
        Compute(readings, Window(Date(1, 1), Date(1, 1)), GlucoseUnit.MgDl).FiveInARow.Should().BeNull();
    }

    [Fact]
    public void FiveInARow_IsBrokenByAGap()
    {
        var start = new DateTime(2026, 1, 1, 3, 0, 0);
        var readings = Enumerable.Range(0, 5)
            .SelectMany(run => new[] { 0, 5, 10, 30, 35 }.Select(minute => At(start.AddHours(run).AddMinutes(minute), 100)))
            .ToList();

        Compute(readings, Window(Date(1, 1), Date(1, 1))).FiveInARow.Should().BeNull();
    }
}
