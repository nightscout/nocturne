using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents.RecurringEventsScenario;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents;

public class RiseWithoutCarbsDetectorTests
{
    /// <summary>An unannounced rise at local <paramref name="hour"/> on <paramref name="day"/>, from 120 to <paramref name="peak"/> in an hour.</summary>
    private static RecurringEventsScenario Climb(RecurringEventsScenario scenario, int day, int hour, int minute = 0, double peak = 220)
    {
        var at = Local(day, hour, minute);
        return scenario.Rise(at).Ramp(at, at + Hour, 120, peak, at + 2 * Hour);
    }

    private static RecurringEventResult Result(RecurringEventsScenario scenario) => scenario.Result(RecurringEventKind.RiseWithoutCarbs);

    [Fact]
    public void ARiseToAboveRange_IsFound_WithItsBolusAndAutomaticBoluses()
    {
        var scenario = Climb(new RecurringEventsScenario(), 0, 13)
            .Bolus(Local(0, 12, 30), 3)
            .AutomaticBolus(Local(0, 13, 20), 0.3).AutomaticBolus(Local(0, 13, 40), 0.3);

        var result = Result(scenario);

        result.Count.Should().Be(1);
        var occurrence = result.Occurrences.Single();
        occurrence.Time.Should().Be("13:00");
        occurrence.StartGlucose.Should().Be(120);
        occurrence.Peak.Should().Be(220);
        occurrence.ManualBolusUnits.Should().Be(3);
        occurrence.ManualBolusMinutesFromRise.Should().Be(-30);
        occurrence.AutomaticBolusUnits.Should().Be(0.6);
    }

    [Fact]
    public void ABolusMoreThanAnHourBefore_IsNotTheRisesBolus()
    {
        var occurrence = Result(Climb(new RecurringEventsScenario(), 0, 13).Bolus(Local(0, 11, 45), 3)).Occurrences.Single();

        occurrence.ManualBolusUnits.Should().BeNull();
        occurrence.ManualBolusMinutesFromRise.Should().BeNull();
        occurrence.AutomaticBolusUnits.Should().Be(0);
    }

    [Fact]
    public void ARiseThatStaysInRange_IsNotFound()
    {
        Result(Climb(new RecurringEventsScenario(), 0, 13, peak: 175)).Count.Should().Be(0);
    }

    [Fact]
    public void ARiseInALateRiseAfterAMeal_BelongsToTheMeal()
    {
        var meal = Local(0, 8);
        var scenario = new RecurringEventsScenario()
            .Meal(meal, 40)
            .Glucose(meal, meal + 3 * Hour, 140)
            .Rise(meal + 3 * Hour)
            .Ramp(meal + 3 * Hour, meal + 4 * Hour, 140, 220, meal + 5 * Hour);

        Result(scenario).Count.Should().Be(0);
        scenario.Result(RecurringEventKind.LateRiseAfterMeal).Count.Should().Be(1);
    }

    [Fact]
    public void ABolusUpToFifteenMinutesAfterTheRiseStarts_IsTheRisesBolus()
    {
        var occurrence = Result(Climb(new RecurringEventsScenario(), 0, 13).Bolus(Local(0, 13, 10), 2)).Occurrences.Single();

        occurrence.ManualBolusUnits.Should().Be(2);
        occurrence.ManualBolusMinutesFromRise.Should().Be(10);
    }

    [Fact]
    public void ABolusMoreThanFifteenMinutesAfterTheRiseStarts_IsNotTheRisesBolus()
    {
        Result(Climb(new RecurringEventsScenario(), 0, 13).Bolus(Local(0, 13, 20), 2)).Occurrences.Single()
            .ManualBolusUnits.Should().BeNull();
    }

    [Fact]
    public void ARiseAfterAMealTheLateRiseRuleCannotCountYet_IsCountedHere()
    {
        var meal = Local(0, 8);
        var scenario = new RecurringEventsScenario()
            .Meal(meal, 40)
            .Glucose(meal, meal + 3 * Hour, 140)
            .Rise(meal + 3 * Hour)
            .Ramp(meal + 3 * Hour, meal + 4 * Hour, 140, 220, meal + 5 * Hour);
        scenario.Now = meal + 5 * Hour + 30 * Minute;

        scenario.Result(RecurringEventKind.LateRiseAfterMeal).Count.Should().Be(0, "the meal's six hours have not passed");
        Result(scenario).Count.Should().Be(1, "a rise is in one of the two rules");
    }

    [Theory]
    [InlineData(MealAnnouncementStyle.Unannounced)]
    [InlineData(null)]
    public void ARiseAfterAMeal_IsCountedHere_WhenTheLateRiseRuleIsNotChecked(MealAnnouncementStyle? style)
    {
        var meal = Local(0, 8);
        var scenario = new RecurringEventsScenario { Style = style }
            .Meal(meal, 40)
            .Glucose(meal, meal + 3 * Hour, 140)
            .Rise(meal + 3 * Hour)
            .Ramp(meal + 3 * Hour, meal + 4 * Hour, 140, 220, meal + 5 * Hour);

        scenario.Result(RecurringEventKind.LateRiseAfterMeal).NotCheckedReason.Should().NotBeNull();
        Result(scenario).Count.Should().Be(1);
    }

    [Fact]
    public void ARiseAfterAMealInMaskedTime_IsCountedHere()
    {
        var meal = Local(0, 8);
        var scenario = new RecurringEventsScenario()
            .Meal(meal, 40)
            .Glucose(meal, meal + 3 * Hour, 140)
            .Rise(meal + 3 * Hour)
            .Ramp(meal + 3 * Hour, meal + 4 * Hour, 140, 220, meal + 5 * Hour);
        scenario.Masked.Add(new MillsInterval(meal - Hour, meal + Hour));

        scenario.Result(RecurringEventKind.LateRiseAfterMeal).Count.Should().Be(0);
        Result(scenario).Count.Should().Be(1);
    }

    [Fact]
    public void ARiseAfterAMealBeforeTheRange_BelongsToTheMeal()
    {
        var meal = Start - 2 * Hour;
        var scenario = new RecurringEventsScenario()
            .Meal(meal, 40)
            .Glucose(meal, meal + 3 * Hour, 140)
            .Rise(meal + 3 * Hour)
            .Ramp(meal + 3 * Hour, meal + 4 * Hour, 140, 220, meal + 5 * Hour);

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void TheSameRiseWithNoMealBeforeIt_IsFound()
    {
        var at = Local(0, 11);
        var scenario = new RecurringEventsScenario()
            .Glucose(at - 3 * Hour, at, 140)
            .Rise(at)
            .Ramp(at, at + Hour, 140, 220, at + 2 * Hour);

        Result(scenario).Count.Should().Be(1);
    }

    [Fact]
    public void ARiseWhoseTwoHoursHaveNotPassed_IsNotFoundYet()
    {
        var scenario = Climb(new RecurringEventsScenario(), 0, 13);
        scenario.Now = Local(0, 14);

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void TheBreakdown_IsTheShareWithABolus_WhenThatIsAtLeastHalf()
    {
        var scenario = new RecurringEventsScenario();
        Climb(scenario, 0, 13).Bolus(Local(0, 12, 45), 2);
        Climb(scenario, 1, 13).Bolus(Local(1, 13), 2);
        Climb(scenario, 2, 19);

        var result = Result(scenario);

        result.Breakdown!.Kind.Should().Be(RecurringEventBreakdownKind.ManualBolusNearRise);
        var bucket = result.Breakdown.Buckets.Single();
        bucket.Count.Should().Be(2);
        bucket.Share.Should().Be(0.667);
        result.Breakdown.Of.Should().Be(3);
    }

    [Fact]
    public void TheBreakdown_IsByMealSlot_WhenFewerThanHalfHadABolus()
    {
        var scenario = new RecurringEventsScenario();
        Climb(scenario, 0, 13).Bolus(Local(0, 12, 45), 2);
        Climb(scenario, 1, 13);
        Climb(scenario, 2, 19);

        var result = Result(scenario);

        result.Breakdown!.Kind.Should().Be(RecurringEventBreakdownKind.MealSlot);
        result.Breakdown.Buckets.Select(b => (b.MealSlot, b.Count)).Should().Equal(
            (RecurringEventMealSlot.Lunch, 2),
            (RecurringEventMealSlot.Dinner, 1));
    }

    [Fact]
    public void AClimbToAStandIn_SaysSo_AndHasNoSizeOfTheRise()
    {
        var occurrence = Result(Climb(new RecurringEventsScenario(), 0, 13, peak: 401)).Occurrences.Single();

        occurrence.StartOutsideSensorRange.Should().BeNull();
        occurrence.PeakOutsideSensorRange.Should().Be(SensorRangeSide.Above);
        occurrence.Rise.Should().BeNull();
    }
}
