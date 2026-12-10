using Nocturne.Core.Clinical.Wrapped;
using static Nocturne.Core.Clinical.Tests.Wrapped.SyntheticGlucose;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class GlucosePeriodFactsTests
{
    [Fact]
    public void BestMonth_IsTheMonthWithTheMostTimeInRange()
    {
        var readings = Series(Date(1, 1), Date(3, 31), local => local.Month != 2 && local.Hour % 2 == 0 ? 200 : 120);

        var best = Compute(readings, Window(Date(1, 1), Date(4, 30))).BestMonth;

        best.Should().NotBeNull();
        best!.Month.Should().Be(2);
        best.TirPercent.Should().Be(100);
        best.MonthTir.Should().Equal(50, 100, 50, null, null, null, null, null, null, null, null, null);
    }

    [Fact]
    public void BestMonth_NeedsThreeMonthsWithData()
    {
        var readings = Series(Date(1, 1), Date(2, 28), _ => 120)
            .Concat(Series(Date(3, 1), Date(3, 6), _ => 120))
            .ToList();

        Compute(readings, Window(Date(1, 1), Date(3, 31))).BestMonth.Should().BeNull();
    }

    [Fact]
    public void GoldenHour_IsAWakingHour()
    {
        var readings = Series(Date(1, 1), Date(1, 1), local => local.Hour is 3 or 9 ? 120 : 200);

        var golden = Compute(readings, Window(Date(1, 1), Date(1, 1))).GoldenHour;

        golden.Should().Be(new GoldenHourFact(9, 100));
    }

    [Fact]
    public void GoldenHour_NeedsReadingsInWakingHours()
    {
        var readings = Series(Date(1, 1), Date(1, 1), local => local.Hour < 6 ? 120 : double.NaN);

        Compute(readings, Window(Date(1, 1), Date(1, 1))).GoldenHour.Should().BeNull();
    }

    [Fact]
    public void Weekday_IsTheIsoWeekdayWithTheMostTimeInRange()
    {
        // 2026-01-01 is a Thursday; Tuesdays stay in range all day.
        var readings = Series(Date(1, 1), Date(1, 28), local => local.DayOfWeek != DayOfWeek.Tuesday && local.Hour < 6 ? 200 : 120);

        var weekday = Compute(readings, Window(Date(1, 1), Date(1, 28))).Weekday;

        weekday.Should().NotBeNull();
        weekday!.Weekday.Should().Be(2);
        weekday.TirPercent.Should().Be(100);
        weekday.WeekdayTir.Should().Equal(75, 100, 75, 75, 75, 75, 75);
    }

    [Fact]
    public void Weekday_NeedsFourWeeks()
    {
        var readings = Series(Date(1, 1), Date(1, 27), _ => 120);

        Compute(readings, Window(Date(1, 1), Date(1, 27))).Weekday.Should().BeNull();
    }

    private static List<Nocturne.Core.Models.V4.SensorGlucose> CalmAtFour() =>
        Series(Date(1, 1), Date(1, 7), local => local.Hour == 4 ? 110 : 100 + local.Minute * 0.5);

    [Fact]
    public void SleptSteady_IsTheCalmestHour_WhenItFallsInTheSleepWindow()
    {
        var facts = Compute(CalmAtFour(), Window(Date(1, 1), Date(1, 7)), sleep: new WrappedSleepWindow(22 * 60, 7 * 60));

        facts.SleptSteady.Should().Be(new SleptSteadyFact(4, 22 * 60, 7 * 60));
        facts.HourSpreadMgdl[4].Should().Be(0);
        facts.HourSpreadMgdl[5].Should().Be(27.5);
        facts.Summary!.CalmestHour.Should().Be(4);
    }

    [Fact]
    public void SleptSteady_DoesNotQualify_OutsideTheSleepWindowOrWithoutOne()
    {
        var awake = Compute(CalmAtFour(), Window(Date(1, 1), Date(1, 7)), sleep: new WrappedSleepWindow(8 * 60, 16 * 60));
        var unknown = Compute(CalmAtFour(), Window(Date(1, 1), Date(1, 7)));

        awake.SleptSteady.Should().BeNull();
        unknown.SleptSteady.Should().BeNull();
        WrappedGlucoseYear.SleptSteady(unknown, new WrappedSleepWindow(0, 6 * 60))
            .Should().Be(new SleptSteadyFact(4, 0, 6 * 60));
    }

    [Fact]
    public void SleptSteady_NeedsSevenDaysOfAnHour()
    {
        var readings = Series(Date(1, 1), Date(1, 6), local => local.Hour == 4 ? 110 : 100 + local.Minute * 0.5);

        Compute(readings, Window(Date(1, 1), Date(1, 6)), sleep: new WrappedSleepWindow(22 * 60, 7 * 60))
            .SleptSteady.Should().BeNull();
    }

    [Fact]
    public void Summary_SplitsNightsMorningsAndWeekends()
    {
        // 2026-01-03 and 2026-01-04 are a weekend.
        var readings = Series(Date(1, 1), Date(1, 7), local =>
            local.Hour < 6 || local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 120 : 200);

        var summary = Compute(readings, Window(Date(1, 1), Date(1, 7))).Summary;

        summary.Should().NotBeNull();
        summary!.NightTirPercent.Should().Be(100);
        summary.MorningTirPercent.Should().BeApproximately(100.0 * 2 / 7, 1e-9);
        summary.WeekendTirPercent.Should().Be(100);
        summary.WeekdayTirPercent.Should().Be(25);
        summary.DaysWithData.Should().Be(7);
        summary.MeanMgdl.Should().BeGreaterThan(120).And.BeLessThan(200);
    }
}
