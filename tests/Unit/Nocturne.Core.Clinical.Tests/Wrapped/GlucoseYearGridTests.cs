using Nocturne.Core.Clinical.Wrapped;
using static Nocturne.Core.Clinical.Tests.Wrapped.SyntheticGlucose;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class GlucoseYearGridTests
{
    private static readonly DateTime Jan1 = new(2026, 1, 1);

    [Fact]
    public void ReadingsOfOneInstant_AreOneReading_TheLowest_WhateverTheirOrder()
    {
        var readings = new[]
        {
            At(Jan1.AddMinutes(5), 140),
            At(Jan1.AddSeconds(10), 100),
            At(Jan1, 120),
        };

        var grid = Grid(readings, Window(Date(1, 1), Date(1, 1)));

        grid.Count.Should().Be(2);
        grid.Mgdl[0].Should().Be(100);
        grid.Mgdl[1].Should().Be(140);
    }

    [Fact]
    public void ImplausibleReadings_AndReadingsOutsideTheWindow_AreLeftOut()
    {
        var readings = new[]
        {
            At(Jan1.AddHours(1), 0),
            At(Jan1.AddHours(2), 700),
            At(Jan1.AddMinutes(-30), 120),
            At(Jan1.AddDays(1), 120),
            At(Jan1.AddHours(3), 120),
        };

        Grid(readings, Window(Date(1, 1), Date(1, 1))).Count.Should().Be(1);
    }

    [Fact]
    public void FifteenMinuteHistory_IsInterpolated_SoTheDayIsCovered()
    {
        var readings = Series(Date(1, 1), Date(1, 1), local => 100 + local.Minute * 2, cadenceMinutes: 15);

        var grid = Grid(readings, Window(Date(1, 1), Date(1, 1)));

        grid.Values[1].Should().BeApproximately(110, 1e-9);
        grid.Values[2].Should().BeApproximately(120, 1e-9);
        grid.Real[1].Should().BeFalse();
        grid.Coverage(0).Should().BeGreaterThan(0.99);
    }

    [Fact]
    public void AGapLongerThanFifteenMinutes_StaysAGap()
    {
        var readings = new[] { At(Jan1, 100), At(Jan1.AddMinutes(20), 120) };

        var grid = Grid(readings, Window(Date(1, 1), Date(1, 1)));

        grid.Values.Skip(1).Take(3).Should().OnlyContain(value => double.IsNaN(value));
        grid.Filled[0].Should().Be(2);
    }

    [Fact]
    public void TheDayClocksGoForward_HasTwentyThreeHours_AndAGapInItsTrace()
    {
        var day = new DateOnly(2026, 3, 29);
        var readings = Series(day, day, _ => 120, London);

        var grid = Grid(readings, Window(day, day), London);
        var trace = grid.DayTrace(0);

        grid.SlotsInDay(0).Should().Be(276);
        grid.Coverage(0).Should().Be(1);
        trace.Skip(12).Take(12).Should().OnlyContain(value => value == null);
        trace.Count(value => value != null).Should().Be(276);
    }

    [Fact]
    public void TheDayClocksGoBack_HasTwentyFiveHours_AndAFullTrace()
    {
        var day = new DateOnly(2026, 10, 25);
        var readings = Series(day, day, _ => 120, London);

        var grid = Grid(readings, Window(day, day), London);

        grid.SlotsInDay(0).Should().Be(300);
        grid.Count.Should().Be(300);
        grid.DayTrace(0).Should().OnlyContain(value => value == 120);
    }

    [Fact]
    public void ReadingsAreGivenTheirLocalDayAndMinute()
    {
        var readings = new[] { At(new DateTime(2026, 7, 1, 13, 23, 0), 123, London) };

        var grid = Grid(readings, Window(Date(7, 1), Date(7, 1)), London);

        grid.ReadingDay[0].Should().Be(0);
        grid.ReadingMinute[0].Should().Be(13 * 60 + 23);
    }
}
