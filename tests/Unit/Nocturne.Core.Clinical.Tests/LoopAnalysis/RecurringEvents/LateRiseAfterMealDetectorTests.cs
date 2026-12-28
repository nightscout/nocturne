using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents.RecurringEventsScenario;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents;

public class LateRiseAfterMealDetectorTests
{
    /// <summary>
    /// A meal at local <paramref name="hour"/> on <paramref name="day"/>, glucose at
    /// <paramref name="atTwoHours"/> until three hours after it, then climbing to <paramref name="peak"/>
    /// four hours after it and back to 120 by six.
    /// </summary>
    private static RecurringEventsScenario LateRise(
        RecurringEventsScenario scenario, int day, int hour, double grams = 40, double atTwoHours = 140, double peak = 220,
        double? fat = 20, double? protein = 25)
    {
        var meal = Local(day, hour);
        return scenario
            .Meal(meal, grams, fat, protein)
            .Glucose(meal, meal + 3 * Hour, atTwoHours)
            .Ramp(meal + 3 * Hour, meal + 4 * Hour, atTwoHours, peak)
            .Ramp(meal + 4 * Hour, meal + 6 * Hour, peak, 120);
    }

    private static RecurringEventResult Result(RecurringEventsScenario scenario) => scenario.Result(RecurringEventKind.LateRiseAfterMeal);

    [Fact]
    public void InRangeAtTwoHours_ThenAboveRangeLater_IsFound_WithThePeakAndTheFatAndProtein()
    {
        var result = Result(LateRise(new RecurringEventsScenario(), 0, 18));

        result.Count.Should().Be(1);
        var occurrence = result.Occurrences.Single();
        occurrence.Time.Should().Be("18:00");
        occurrence.Grams.Should().Be(40);
        occurrence.FatGrams.Should().Be(20);
        occurrence.ProteinGrams.Should().Be(25);
        occurrence.Peak.Should().Be(220);
        occurrence.HoursAfterMeal.Should().Be(4);
    }

    [Fact]
    public void AMealWithNoFatOrProteinLogged_RecordsNone()
    {
        var occurrence = Result(LateRise(new RecurringEventsScenario(), 0, 18, fat: null, protein: null)).Occurrences.Single();

        occurrence.FatGrams.Should().BeNull();
        occurrence.ProteinGrams.Should().BeNull();
    }

    [Fact]
    public void AMealUnderTwentyGrams_IsNotChecked()
    {
        Result(LateRise(new RecurringEventsScenario(), 0, 18, grams: 15)).Count.Should().Be(0);
    }

    [Fact]
    public void AboveRangeAtTwoHours_IsNotALateRise()
    {
        Result(LateRise(new RecurringEventsScenario(), 0, 18, atTwoHours: 200)).Count.Should().Be(0);
    }

    [Fact]
    public void FurtherCarbsBeforeSixHours_ExcludeIt()
    {
        Result(LateRise(new RecurringEventsScenario(), 0, 18).Meal(Local(0, 20), 15)).Count.Should().Be(0);
    }

    [Fact]
    public void AnEntryWithinHalfAnHour_IsPartOfTheMeal_NotFurtherCarbs()
    {
        var occurrence = Result(LateRise(new RecurringEventsScenario(), 0, 18).Meal(Local(0, 18, 30), 10, fat: 5)).Occurrences.Single();

        occurrence.Grams.Should().Be(50);
        occurrence.FatGrams.Should().Be(25);
    }

    [Fact]
    public void APeakNotAboveRange_IsNotFound()
    {
        Result(LateRise(new RecurringEventsScenario(), 0, 18, peak: 175)).Count.Should().Be(0);
    }

    [Fact]
    public void AMealWhoseSixHoursHaveNotPassed_IsNotFoundYet()
    {
        var scenario = LateRise(new RecurringEventsScenario(), 0, 18);
        scenario.Now = Local(0, 23);

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void WhenMealsAreNotLogged_TheRuleIsNotChecked()
    {
        var scenario = LateRise(new RecurringEventsScenario(), 0, 18);
        scenario.Style = MealAnnouncementStyle.Unannounced;

        Result(scenario).NotCheckedReason.Should().Be(RecurringEventNotCheckedReason.MealsNotLogged);
    }

    [Fact]
    public void TheBreakdown_IsByMealSlot()
    {
        var scenario = new RecurringEventsScenario();
        LateRise(scenario, 0, 18);
        LateRise(scenario, 1, 12);
        LateRise(scenario, 2, 19);

        var result = Result(scenario);

        result.MealsPartlyLogged.Should().BeFalse();
        result.Breakdown!.Buckets.Select(b => (b.MealSlot, b.Count)).Should().Equal(
            (RecurringEventMealSlot.Dinner, 2),
            (RecurringEventMealSlot.Lunch, 1));
    }

    [Fact]
    public void APeakThatIsAStandIn_SaysSo()
    {
        Result(LateRise(new RecurringEventsScenario(), 0, 18, peak: 401)).Occurrences.Single()
            .PeakOutsideSensorRange.Should().Be(SensorRangeSide.Above);
    }
}
