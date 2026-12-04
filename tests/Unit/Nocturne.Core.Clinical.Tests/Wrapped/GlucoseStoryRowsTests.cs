using Nocturne.Core.Clinical.Wrapped;
using static Nocturne.Core.Clinical.Tests.Wrapped.SyntheticGlucose;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class GlucoseStoryRowsTests
{
    [Fact]
    public void Dots_AreFourRealReadingsADay_OneInEachQuarter()
    {
        var readings = Series(Date(1, 1), Date(1, 3), local => 100 + local.Hour);

        var dots = Compute(readings, Window(Date(1, 1), Date(1, 3))).Dots;

        dots.Should().HaveCount(12);
        dots.GroupBy(dot => dot.Day).Should().OnlyContain(day => day.Count() == 4);
        foreach (var day in dots.GroupBy(dot => dot.Day))
            day.Select(dot => dot.Minute / 360).Should().Equal(0, 1, 2, 3);
        dots.Should().OnlyContain(dot => dot.Mgdl == 100 + dot.Minute / 60);
    }

    [Fact]
    public void Dots_FollowTheSeed()
    {
        var readings = Series(Date(1, 1), Date(1, 3), _ => 120);
        var window = Window(Date(1, 1), Date(1, 3));

        var first = Compute(readings, window, seed: 1).Dots;
        var again = Compute(readings, window, seed: 1).Dots;
        var other = Compute(readings, window, seed: 2).Dots;

        again.Should().Equal(first);
        other.Select(dot => dot.Minute).Should().NotEqual(first.Select(dot => dot.Minute));
    }

    [Fact]
    public void Dots_SkipQuartersWithoutReadings()
    {
        var readings = Series(Date(1, 1), Date(1, 2), local => local.Day == 2 && local.Hour >= 6 ? double.NaN : 120);

        var dots = Compute(readings, Window(Date(1, 1), Date(1, 3))).Dots;

        dots.Count(dot => dot.Day == 0).Should().Be(4);
        dots.Where(dot => dot.Day == 1).Should().ContainSingle().Which.Minute.Should().BeLessThan(360);
        dots.Should().NotContain(dot => dot.Day == 2);
    }

    [Fact]
    public void Days_CarryTimeInRange_Fullness_AndCoverage()
    {
        var readings = Series(Date(1, 1), Date(1, 3), local => local.Day switch
        {
            1 => 120,
            2 => local.Hour < 6 ? 200 : 120,
            _ => local.Hour < 10 ? 120 : double.NaN,
        });

        var days = Compute(readings, Window(Date(1, 1), Date(1, 3))).Days;

        days[0].Should().Be(new GlucoseDayRow(0, Date(1, 1), 100, true, 1));
        days[1].Should().Be(new GlucoseDayRow(1, Date(1, 2), 75, false, 1));
        days[2].Should().Be(new GlucoseDayRow(2, Date(1, 3), null, false, 0.42));
    }
}
