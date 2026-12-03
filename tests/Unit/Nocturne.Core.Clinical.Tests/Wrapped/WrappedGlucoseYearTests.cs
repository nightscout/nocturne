using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.Wrapped.SyntheticGlucose;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class WrappedGlucoseYearTests
{
    [Fact]
    public void NoReadings_GiveOnlyTheAlwaysFacts_AndEmptyDays()
    {
        var facts = Compute([], Year);

        facts.Readings.Count.Should().Be(0);
        facts.BestDay.Should().BeNull();
        facts.LongestRun.Should().BeNull();
        facts.FullDays.Should().BeNull();
        facts.GoldenHour.Should().BeNull();
        facts.Favourite.Should().BeNull();
        facts.Milestone.Should().BeNull();
        facts.ComingBack.Should().BeNull();
        facts.Growth.Should().BeEmpty();
        facts.Dots.Should().BeEmpty();
        facts.Summary.Should().BeNull();
        facts.Days.Should().HaveCount(365);
        facts.Days.Should().OnlyContain(day => day.TirPercent == null && !day.Full && day.Coverage == 0);
    }

    [Theory]
    [InlineData(7, true)]
    [InlineData(6, false)]
    public void HasEnoughData_NeedsSevenDaysOverHalfCovered_ByReadingsAndByFacts(int days, bool enough)
    {
        var readings = Series(Date(1, 1), Date(1, days), local => 120)
            .Concat(Series(Date(2, 1), Date(2, 20), local => local.Hour < 11 ? 120 : double.NaN))
            .ToList();

        WrappedGlucoseYear.HasEnoughData(readings, Year, Utc).Should().Be(enough);
        WrappedGlucoseYear.HasEnoughData(Compute(readings, Year)).Should().Be(enough);
    }

    [Fact]
    public void AYearToDate_EndsWithAPartDayThatHasNoTimeInRange()
    {
        var window = Window(Date(1, 1), Date(3, 10));
        var readings = Series(Date(1, 1), Date(3, 10), local => local >= new DateTime(2026, 3, 10, 10, 0, 0) ? double.NaN : 120);

        var facts = Compute(readings, window);

        facts.Days.Should().HaveCount(69);
        facts.Days[67].TirPercent.Should().Be(100);
        facts.Days[68].TirPercent.Should().BeNull();
        facts.Days[68].Coverage.Should().Be(0.42);
        facts.Days[68].Date.Should().Be(Date(3, 10));
        facts.FullDays!.Count.Should().Be(68);
        facts.Summary!.TirPercent.Should().Be(100);
    }

    [Fact]
    public void DaylightSavingDays_AreComputedLikeAnyOther()
    {
        var spring = Compute(Series(new DateOnly(2026, 3, 29), new DateOnly(2026, 3, 30), _ => 120, London),
            Window(new DateOnly(2026, 3, 29), new DateOnly(2026, 3, 30)), zone: London);
        var autumn = Compute(Series(new DateOnly(2026, 10, 25), new DateOnly(2026, 10, 26), _ => 120, London),
            Window(new DateOnly(2026, 10, 25), new DateOnly(2026, 10, 26)), zone: London);

        spring.Days.Should().OnlyContain(day => day.Full);
        autumn.Days.Should().OnlyContain(day => day.Full);
        spring.BestDay!.Trace.Should().HaveCount(288);
        autumn.BestNight!.Trace.Should().HaveCount(108);
    }

    [Fact]
    public void AWindowThatEndsBeforeItStarts_IsRefused()
    {
        var act = () => Compute([], Window(Date(2, 1), Date(1, 1)));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void TheSameInputs_GiveTheSameFacts()
    {
        var readings = Series(Date(1, 1), Date(1, 14), local => 90 + (local.Hour * 7 + local.Minute) % 120);

        var first = Compute(readings, Year, GlucoseUnit.Mmol, seed: 11);
        var second = Compute(readings, Year, GlucoseUnit.Mmol, seed: 11);

        second.Dots.Should().Equal(first.Dots);
        second.ClockMatch?.Example.Should().Be(first.ClockMatch?.Example);
        second.Favourite.Should().Be(first.Favourite);
    }
}
