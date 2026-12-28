using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents.RecurringEventsScenario;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents;

public class OvernightLowDetectorTests
{
    private static RecurringEventsScenario Low(RecurringEventsScenario scenario, int day, int hour, int minute = 0) =>
        scenario.Glucose(Local(day, hour, minute), Local(day, hour, minute + 30), 62);

    private static RecurringEventResult Result(RecurringEventsScenario scenario) => scenario.Result(RecurringEventKind.OvernightLow);

    [Fact]
    public void ALowStartingAtTwoInTheMorning_IsFound_WithItsNadirAndLength()
    {
        var result = Result(Low(new RecurringEventsScenario(), 0, 2));

        result.Count.Should().Be(1);
        var occurrence = result.Occurrences.Single();
        occurrence.Time.Should().Be("02:00");
        occurrence.Nadir.Should().Be(62);
        occurrence.Minutes.Should().Be(30);
    }

    [Theory]
    [InlineData(6, 0)]
    [InlineData(23, 0)]
    [InlineData(12, 0)]
    public void ALowStartingOutsideMidnightToSix_IsNotOvernight(int hour, int minute)
    {
        Result(Low(new RecurringEventsScenario(), 0, hour, minute)).Count.Should().Be(0);
    }

    [Fact]
    public void ReadingsBelowRangeForLessThanAnEpisode_AreNotALow()
    {
        var scenario = new RecurringEventsScenario().Glucose(Local(0, 2), Local(0, 2, 10), 60);

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void ALowInTimeTheMaskLeavesOut_IsNotCounted()
    {
        var scenario = Low(new RecurringEventsScenario(), 0, 2);
        scenario.Masked.Add(new MillsInterval(Local(0, 0), Local(0, 6)));

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void TheBreakdown_IsTheTwoHourWindowHoldingTheMost()
    {
        var scenario = new RecurringEventsScenario { Days = 4 };
        Low(scenario, 0, 2);
        Low(scenario, 1, 3, 30);
        Low(scenario, 2, 5);
        Low(scenario, 3, 0, 15);

        var result = Result(scenario);

        result.Count.Should().Be(4);
        result.Breakdown!.Kind.Should().Be(RecurringEventBreakdownKind.TwoHourWindow);
        var bucket = result.Breakdown.Buckets.Single();
        bucket.StartHour.Should().Be(2, "02:00 to 04:00 holds two lows; the earlier windows hold one each");
        bucket.Count.Should().Be(2);
        bucket.Share.Should().Be(0.5);
        result.ByHour.Take(6).Should().Equal(1, 0, 1, 1, 0, 1);
    }

    [Theory]
    [InlineData(2024, 4, 7)]
    [InlineData(2024, 10, 6)]
    public void OnANightTheClocksChange_TheHoursAreReadOnTheLocalClock(int year, int month, int day)
    {
        var scenario = new RecurringEventsScenario { FirstDay = new DateTime(year, month, day), Days = 1 };
        scenario.Glucose(scenario.At(0, 5, 30), scenario.At(0, 6), 62).Glucose(scenario.At(0, 6, 30), scenario.At(0, 7), 62);

        var result = Result(scenario);

        result.Occurrences.Select(o => o.Time).Should().Equal("05:30");
        result.Breakdown!.Buckets.Single().StartHour.Should().Be(4);
    }

    [Fact]
    public void ANadirThatIsAStandIn_SaysSo()
    {
        Result(new RecurringEventsScenario().Glucose(Local(0, 2), Local(0, 2, 30), 39)).Occurrences.Single().NadirOutsideSensorRange.Should().Be(SensorRangeSide.Below);
    }
}
