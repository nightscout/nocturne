using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents.RecurringEventsScenario;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents;

public class EarlyMorningRiseDetectorTests
{
    /// <summary>Glucose at 100 from midnight, climbing from 04:00 to 170 at 05:00 and held to 09:00.</summary>
    private static RecurringEventsScenario Rise(RecurringEventsScenario scenario, int day) =>
        scenario.Glucose(Local(day, 0), Local(day, 4, 5), 100).Ramp(Local(day, 4), Local(day, 5), 100, 170, Local(day, 9));

    private static RecurringEventResult Result(RecurringEventsScenario scenario) => scenario.Result(RecurringEventKind.EarlyMorningRise);

    [Fact]
    public void ARiseOfSeventyBeforeBreakfast_IsFound_FromTheLastLowestReading()
    {
        var result = Result(Rise(new RecurringEventsScenario { Days = 1 }, 0));

        result.Count.Should().Be(1);
        var occurrence = result.Occurrences.Single();
        occurrence.Time.Should().Be("04:00");
        occurrence.StartGlucose.Should().Be(100);
        occurrence.Peak.Should().Be(170);
        occurrence.Rise.Should().Be(70);
    }

    [Fact]
    public void ARiseOfFiftyOrLess_IsNotFound()
    {
        var scenario = new RecurringEventsScenario { Days = 1 }
            .Glucose(Local(0, 0), Local(0, 4, 5), 100).Ramp(Local(0, 4), Local(0, 5), 100, 150, Local(0, 9));

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void ALowAfterMidnight_ExcludesTheNight_ButTheNightStillCounts()
    {
        var scenario = new RecurringEventsScenario { Days = 2 };
        Rise(scenario, 0).Glucose(Local(0, 0, 30), Local(0, 1), 60);
        Rise(scenario, 1);

        var result = Result(scenario);

        result.Count.Should().Be(1);
        result.Breakdown!.Of.Should().Be(2, "the night with the low had enough readings to be checked");
        result.Breakdown.Buckets.Single().Share.Should().Be(0.5);
    }

    [Fact]
    public void ARiseFromOneReadingBelowTheLowLimit_IsNotFound_ButTheNightStillCounts()
    {
        var scenario = new RecurringEventsScenario { Days = 2 }
            .Glucose(Local(0, 0), Local(0, 4), 100)
            .Glucose(Local(0, 4), Local(0, 4, 5), 58)
            .Ramp(Local(0, 4, 5), Local(0, 7), 80, 170, Local(0, 9));
        Rise(scenario, 1);

        var result = Result(scenario);

        result.Count.Should().Be(1, "a climb from below the low limit is the recovery from it");
        result.Occurrences.Single().StartGlucose.Should().Be(100);
        result.Breakdown!.Of.Should().Be(2);
    }

    [Fact]
    public void CarbsBeforeTwoHoursOfWindow_SkipTheNight()
    {
        var scenario = Rise(new RecurringEventsScenario { Days = 1 }, 0).Meal(Local(0, 4, 30), 30);

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void ABreakfastAfterTheRise_EndsTheWindowWithoutHidingIt()
    {
        var scenario = Rise(new RecurringEventsScenario { Days = 1 }, 0).Meal(Local(0, 6), 30).Ramp(Local(0, 6), Local(0, 7), 170, 260, Local(0, 9));

        var occurrence = Result(scenario).Occurrences.Single();

        occurrence.Rise.Should().Be(70, "the climb after the meal is past the window's end");
    }

    [Fact]
    public void ABolusFromOneInTheMorning_EndsTheWindowToo()
    {
        Result(Rise(new RecurringEventsScenario { Days = 1 }, 0).Bolus(Local(0, 4, 30), 2)).Count.Should().Be(0);
    }

    [Fact]
    public void ASlowUnannouncedRise_DoesNotEndTheWindow()
    {
        var scenario = new RecurringEventsScenario { Days = 1 }
            .Glucose(Local(0, 0), Local(0, 4, 5), 100)
            .Ramp(Local(0, 4), Local(0, 5, 10), 100, 170, Local(0, 9))
            .Rise(Local(0, 4));

        var occurrence = Result(scenario).Occurrences.Single();

        occurrence.Time.Should().Be("04:00", "a climb of 1 mg/dL a minute is the rise this rule looks for");
        occurrence.Rise.Should().Be(70);
    }

    [Fact]
    public void AFastUnannouncedRise_EndsTheWindow()
    {
        var scenario = new RecurringEventsScenario { Days = 1 }
            .Glucose(Local(0, 0), Local(0, 4, 5), 100)
            .Ramp(Local(0, 4), Local(0, 5), 100, 160, Local(0, 6, 30))
            .Ramp(Local(0, 6, 30), Local(0, 7), 160, 250, Local(0, 9))
            .Rise(Local(0, 4))
            .Rise(Local(0, 6, 30));

        var occurrence = Result(scenario).Occurrences.Single();

        occurrence.Rise.Should().Be(60, "the climb of 90 in 30 minutes from 06:30 ends the window");
        occurrence.Peak.Should().Be(160);
    }

    [Fact]
    public void AFastRiseAnchoredBeforeItsClimbShows_EndsTheWindow()
    {
        var scenario = new RecurringEventsScenario { Days = 1 }
            .Glucose(Local(0, 0), Local(0, 4, 5), 100)
            .Ramp(Local(0, 4), Local(0, 5), 100, 160, Local(0, 6, 30))
            .Ramp(Local(0, 6, 30), Local(0, 7), 160, 205, Local(0, 9))
            .Rise(Local(0, 4))
            .Rise(Local(0, 6, 15));

        var occurrence = Result(scenario).Occurrences.Single();

        occurrence.Rise.Should().Be(60, "the climb of 45 from 06:30 to 07:00 is in the first 45 minutes of the rise anchored at 06:15");
        occurrence.Peak.Should().Be(160);
    }

    [Theory]
    [InlineData(2024, 4, 7)]
    [InlineData(2024, 10, 6)]
    public void OnANightTheClocksChange_TheWindowIsReadOnTheLocalClock(int year, int month, int day)
    {
        var scenario = new RecurringEventsScenario { FirstDay = new DateTime(year, month, day), Days = 1 };
        scenario.Glucose(scenario.At(0, 0), scenario.At(0, 4, 5), 100).Ramp(scenario.At(0, 4), scenario.At(0, 5), 100, 170, scenario.At(0, 9));

        var result = Result(scenario);

        result.Occurrences.Single().Time.Should().Be("04:00");
        result.Occurrences.Single().Rise.Should().Be(70);
        result.Breakdown!.Of.Should().Be(1);
        result.Breakdown.Buckets.Single().MinuteOfDay.Should().Be(4 * 60);
    }

    [Fact]
    public void ANightWithTooFewReadings_IsSkipped()
    {
        var scenario = Rise(new RecurringEventsScenario { Days = 1 }, 0);
        scenario.Gaps.Add(new MillsInterval(Local(0, 3, 5), Local(0, 6)));

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void NightsBeforeTheSensorSendsMoreOften_AreStillChecked()
    {
        var result = Result(Rise(new RecurringEventsScenario { Days = 7, EveryMinuteFrom = Local(5, 12) }, 1));

        result.Count.Should().Be(1);
        result.Breakdown!.Of.Should().Be(7);
    }

    [Fact]
    public void TheBreakdown_IsTheMedianStart_AndTheShareOfNightsChecked()
    {
        var scenario = new RecurringEventsScenario { Days = 4 };
        Rise(scenario, 0);
        Rise(scenario, 1);
        scenario.Glucose(Local(2, 0), Local(2, 5, 5), 100).Ramp(Local(2, 5), Local(2, 6), 100, 170, Local(2, 9));

        var result = Result(scenario);

        result.Count.Should().Be(3);
        result.Breakdown!.Kind.Should().Be(RecurringEventBreakdownKind.MedianStart);
        result.Breakdown.Of.Should().Be(4, "the fourth night is flat and still has data");
        var bucket = result.Breakdown.Buckets.Single();
        bucket.MinuteOfDay.Should().Be(4 * 60);
        bucket.Count.Should().Be(3);
        bucket.Share.Should().Be(0.75);
    }

    [Fact]
    public void AClimbToAStandIn_SaysSo_AndHasNoSizeOfTheRise()
    {
        var occurrence = Result(new RecurringEventsScenario { Days = 1 }
            .Glucose(Local(0, 0), Local(0, 4, 5), 100).Ramp(Local(0, 4), Local(0, 5), 100, 401, Local(0, 9))).Occurrences.Single();

        occurrence.StartOutsideSensorRange.Should().BeNull();
        occurrence.PeakOutsideSensorRange.Should().Be(SensorRangeSide.Above);
        occurrence.Rise.Should().BeNull();
    }

    [Fact]
    public void APeakMeasuredFirstAndThenAStandInOfTheSameValue_IsTheStandIn()
    {
        var scenario = new RecurringEventsScenario { Days = 1 }
            .Glucose(Local(0, 0), Local(0, 4, 5), 100).Ramp(Local(0, 4), Local(0, 5), 100, 401, Local(0, 9));
        scenario.Measured.Add(Local(0, 5));

        var occurrence = Result(scenario).Occurrences.Single();

        occurrence.PeakOutsideSensorRange.Should().Be(SensorRangeSide.Above);
        occurrence.Rise.Should().BeNull();
    }
}
