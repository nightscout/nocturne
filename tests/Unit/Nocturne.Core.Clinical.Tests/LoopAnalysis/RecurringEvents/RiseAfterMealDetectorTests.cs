using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents.RecurringEventsScenario;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents;

public class RiseAfterMealDetectorTests
{
    /// <summary>A meal at local <paramref name="hour"/> on <paramref name="day"/> with glucose at 110 before it, climbing to <paramref name="peak"/> in the hour after it.</summary>
    private static RecurringEventsScenario MealSpike(
        RecurringEventsScenario scenario, int day, int hour, double grams = 30, double start = 110, double peak = 200, int climbMinutes = 60)
    {
        var meal = Local(day, hour);
        return scenario
            .Meal(meal, grams)
            .Glucose(meal - Hour, meal + 5 * Minute, start)
            .Ramp(meal, meal + climbMinutes * Minute, start, peak, meal + 3 * Hour);
    }

    private static RecurringEventResult Result(RecurringEventsScenario scenario) => scenario.Result(RecurringEventKind.RiseAfterMeal);

    [Fact]
    public void AMealThenARiseOfNinetyToAboveRange_IsFound_WithItsValues()
    {
        var result = Result(MealSpike(new RecurringEventsScenario(), 0, 8));

        result.Count.Should().Be(1);
        result.NotCheckedReason.Should().BeNull();
        result.MealsPartlyLogged.Should().BeFalse();
        var occurrence = result.Occurrences.Single();
        occurrence.Time.Should().Be("08:00");
        occurrence.Grams.Should().Be(30);
        occurrence.StartGlucose.Should().Be(110);
        occurrence.Peak.Should().Be(200);
        occurrence.Rise.Should().Be(90);
    }

    [Fact]
    public void AMealUnderTenGrams_IsNotChecked_ButEntriesWithinHalfAnHourAreOneMeal()
    {
        Result(MealSpike(new RecurringEventsScenario(), 0, 8, grams: 8)).Count.Should().Be(0);

        var merged = MealSpike(new RecurringEventsScenario(), 0, 8, grams: 6).Meal(Local(0, 8, 20), 6);
        Result(merged).Occurrences.Single().Grams.Should().Be(12);
    }

    [Fact]
    public void AnEntryJoinsAMeal_OnlyWithinHalfAnHourOfItsFirstEntry()
    {
        var scenario = MealSpike(new RecurringEventsScenario(), 0, 8, grams: 20)
            .Meal(Local(0, 8, 25), 20)
            .Meal(Local(0, 8, 50), 20);

        Result(scenario).Occurrences.Single().Grams.Should().Be(40, "the entry at 08:50 starts a meal of its own");
    }

    [Fact]
    public void APeakNotAboveRange_IsNotARiseAfterAMeal()
    {
        Result(MealSpike(new RecurringEventsScenario(), 0, 8, peak: 180)).Count.Should().Be(0);
    }

    [Fact]
    public void ARiseOfSixtyOrLess_IsNotFound()
    {
        Result(MealSpike(new RecurringEventsScenario(), 0, 8, start: 140, peak: 200)).Count.Should().Be(0);
    }

    [Fact]
    public void APeakMoreThanTwoHoursAfter_IsNotFound()
    {
        Result(MealSpike(new RecurringEventsScenario(), 0, 8, climbMinutes: 150, peak: 190)).Count.Should().Be(0);
    }

    [Fact]
    public void AMealWhoseTwoHoursHaveNotPassed_IsNotFoundYet()
    {
        var scenario = MealSpike(new RecurringEventsScenario(), 0, 8);
        scenario.Now = Local(0, 9, 30);

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void WhenMealsAreNotLogged_TheRuleIsNotChecked()
    {
        var scenario = MealSpike(new RecurringEventsScenario(), 0, 8);
        scenario.Style = MealAnnouncementStyle.Unannounced;

        var result = Result(scenario);

        result.NotCheckedReason.Should().Be(RecurringEventNotCheckedReason.MealsNotLogged);
        result.Count.Should().Be(0);
        result.Occurrences.Should().BeEmpty();
    }

    [Fact]
    public void WhenSomeMealsAreLogged_TheRuleCarriesTheCaveat()
    {
        var scenario = MealSpike(new RecurringEventsScenario(), 0, 8);
        scenario.Style = MealAnnouncementStyle.Partial;

        var result = Result(scenario);

        result.MealsPartlyLogged.Should().BeTrue();
        result.Count.Should().Be(1);
    }

    [Fact]
    public void TheBreakdown_IsByMealSlot()
    {
        var scenario = new RecurringEventsScenario();
        MealSpike(scenario, 0, 7);
        MealSpike(scenario, 1, 8);
        MealSpike(scenario, 2, 19);

        var result = Result(scenario);

        result.Breakdown!.Kind.Should().Be(RecurringEventBreakdownKind.MealSlot);
        result.Breakdown.Buckets.Select(b => (b.MealSlot, b.Count, b.Share)).Should().Equal(
            (RecurringEventMealSlot.Breakfast, 2, 0.667),
            (RecurringEventMealSlot.Dinner, 1, 0.333));
    }

    [Fact]
    public void AMealSpikeToAStandIn_SaysSo_AndHasNoSizeOfTheRise()
    {
        var occurrence = Result(MealSpike(new RecurringEventsScenario(), 0, 8, peak: 401)).Occurrences.Single();

        occurrence.StartOutsideSensorRange.Should().BeNull();
        occurrence.PeakOutsideSensorRange.Should().Be(SensorRangeSide.Above);
        occurrence.Rise.Should().BeNull();
    }

    [Fact]
    public void APeakMeasuredFirstAndThenAStandInOfTheSameValue_IsTheStandIn()
    {
        var scenario = MealSpike(new RecurringEventsScenario(), 0, 8, peak: 401);
        scenario.Measured.Add(Local(0, 9));

        var occurrence = Result(scenario).Occurrences.Single();

        occurrence.PeakOutsideSensorRange.Should().Be(SensorRangeSide.Above);
        occurrence.Rise.Should().BeNull();
    }
}
