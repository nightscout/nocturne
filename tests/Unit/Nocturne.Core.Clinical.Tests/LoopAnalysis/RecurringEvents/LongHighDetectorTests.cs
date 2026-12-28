using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents.RecurringEventsScenario;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents;

public class LongHighDetectorTests
{
    /// <summary>Glucose at 220 for four hours from local 10:00 on <paramref name="day"/>.</summary>
    private static RecurringEventsScenario High(RecurringEventsScenario scenario, int day, int hour = 10, int hours = 4) =>
        scenario.Glucose(Local(day, hour), Local(day, hour + hours), 220);

    private static RecurringEventResult Result(RecurringEventsScenario scenario) => scenario.Result(RecurringEventKind.LongHigh);

    [Fact]
    public void FourHoursAboveRange_WithNoCarbsOrRise_IsFound_WithItsMeanAndLength()
    {
        var result = Result(High(new RecurringEventsScenario(), 0));

        result.Count.Should().Be(1);
        var occurrence = result.Occurrences.Single();
        occurrence.Time.Should().Be("10:00");
        occurrence.Mean.Should().Be(220);
        occurrence.Minutes.Should().Be(240);
        occurrence.SiteDay.Should().BeNull("no site change was recorded");
    }

    [Fact]
    public void AHighOfThreeHoursOrLess_IsNotLong()
    {
        Result(High(new RecurringEventsScenario(), 0, hours: 3)).Count.Should().Be(0);
    }

    [Fact]
    public void CarbsFromAnHourBefore_ExcludeTheHigh()
    {
        Result(High(new RecurringEventsScenario(), 0).Meal(Local(0, 9, 15), 20)).Count.Should().Be(0);
        Result(High(new RecurringEventsScenario(), 0).Meal(Local(0, 12), 20)).Count.Should().Be(0);
    }

    [Fact]
    public void ARiseFromAnHourBefore_ExcludesTheHigh()
    {
        Result(High(new RecurringEventsScenario(), 0).Rise(Local(0, 9, 15))).Count.Should().Be(0);
    }

    [Fact]
    public void CarbsMoreThanAnHourBefore_DoNotExcludeIt()
    {
        Result(High(new RecurringEventsScenario(), 0).Meal(Local(0, 8, 30), 20)).Count.Should().Be(1);
    }

    [Fact]
    public void TheSiteDay_CountsFromTheLastSiteChange_AndIsNoneTenDaysBackOrMore()
    {
        var recent = High(new RecurringEventsScenario(), 0);
        recent.SiteChanges.Add(Local(0, 10) - 2 * Day - 5 * Hour);
        Result(recent).Occurrences.Single().SiteDay.Should().Be(3);

        var old = High(new RecurringEventsScenario(), 0);
        old.SiteChanges.Add(Local(0, 10) - 10 * Day);
        Result(old).Occurrences.Single().SiteDay.Should().BeNull("a change ten days back or more gives no site day");

        var lastDay = High(new RecurringEventsScenario(), 0);
        lastDay.SiteChanges.Add(Local(0, 10) - 10 * Day + Minute);
        Result(lastDay).Occurrences.Single().SiteDay.Should().Be(10);
    }

    [Fact]
    public void TheBreakdown_IsBySiteDay_WhenAtLeastHalfHaveOne()
    {
        var scenario = new RecurringEventsScenario { Days = 4 };
        High(scenario, 0);
        High(scenario, 3);
        scenario.SiteChanges.AddRange([Local(-2, 8), Local(1, 8)]);

        var result = Result(scenario);

        result.Breakdown!.Kind.Should().Be(RecurringEventBreakdownKind.SiteDay);
        result.Breakdown.Buckets.Select(b => (b.SiteDay, b.Count, b.Share)).Should().Equal((3, 2, 1.0));
    }

    [Fact]
    public void TheBreakdown_IsByTimeOfDay_WhenFewerThanHalfHaveASiteDay()
    {
        var scenario = new RecurringEventsScenario();
        High(scenario, 0);
        High(scenario, 1);
        High(scenario, 2, hour: 19);
        scenario.SiteChanges.Add(Local(2, 12));

        var result = Result(scenario);

        result.Count.Should().Be(3);
        result.Breakdown!.Kind.Should().Be(RecurringEventBreakdownKind.TimeOfDay);
        result.Breakdown.Buckets.Select(b => (b.TimeOfDay, b.Count)).Should().Equal(
            (RecurringEventTimeOfDay.Morning, 2),
            (RecurringEventTimeOfDay.Evening, 1));
    }

    [Fact]
    public void APeakThatIsAStandIn_SaysSo()
    {
        Result(High(new RecurringEventsScenario(), 0).Glucose(Local(0, 11), Local(0, 12), 401)).Occurrences.Single()
            .PeakOutsideSensorRange.Should().Be(SensorRangeSide.Above);
    }

    [Theory]
    [InlineData(400, false)]
    [InlineData(401, true)]
    public void TheMean_IsAnEstimate_WhenAReadingIsPastTheSensorsRange(double mgdl, bool isEstimate)
    {
        var scenario = High(new RecurringEventsScenario(), 0).Glucose(Local(0, 11), Local(0, 11, 5), mgdl);

        Result(scenario).Occurrences.Single().MeanIsEstimate.Should().Be(isEstimate);
    }
}
