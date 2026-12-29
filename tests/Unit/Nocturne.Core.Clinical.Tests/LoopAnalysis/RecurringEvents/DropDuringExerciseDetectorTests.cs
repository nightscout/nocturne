using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents.RecurringEventsScenario;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents;

public class DropDuringExerciseDetectorTests
{
    /// <summary>
    /// Exercise from local <paramref name="hour"/> for an hour on <paramref name="day"/>, glucose at
    /// <paramref name="from"/> as it starts and falling to <paramref name="to"/> over fifty minutes.
    /// </summary>
    private static RecurringEventsScenario Workout(
        RecurringEventsScenario scenario, int day, int hour, double from = 180, double to = 110)
    {
        var start = Local(day, hour);
        scenario.Exercise.Add(new MillsInterval(start, start + Hour));
        return scenario.Ramp(start, start + 50 * Minute, from, to, start + 2 * Hour);
    }

    private static RecurringEventResult Result(RecurringEventsScenario scenario) => scenario.Result(RecurringEventKind.DropDuringExercise);

    [Fact]
    public void ADropOfSeventyWithinAnHour_IsFound_WithItsDropAndIob()
    {
        var scenario = Workout(new RecurringEventsScenario(), 0, 17);
        scenario.IobAt = _ => 2.5;

        var result = Result(scenario);

        result.Count.Should().Be(1);
        var occurrence = result.Occurrences.Single();
        occurrence.Time.Should().Be("17:00");
        occurrence.StartGlucose.Should().Be(180);
        occurrence.Drop.Should().Be(70);
        occurrence.Minutes.Should().Be(50);
        occurrence.Iob.Should().Be(2.5);
    }

    [Fact]
    public void ADropOfFiftyOrLess_IsNotFound()
    {
        Result(Workout(new RecurringEventsScenario(), 0, 17, from: 160, to: 120)).Count.Should().Be(0);
    }

    [Fact]
    public void ADropInTheHourAfterExercise_IsFound()
    {
        var scenario = new RecurringEventsScenario().Ramp(Local(0, 17), Local(0, 17, 50), 180, 110, Local(0, 19));
        scenario.Exercise.Add(new MillsInterval(Local(0, 16), Local(0, 16, 50)));

        Result(scenario).Count.Should().Be(1);
    }

    [Fact]
    public void ADropMoreThanAnHourAfterExercise_IsNotFound()
    {
        var scenario = new RecurringEventsScenario().Ramp(Local(0, 17), Local(0, 17, 50), 180, 110, Local(0, 19));
        scenario.Exercise.Add(new MillsInterval(Local(0, 15), Local(0, 15, 30)));

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void ExerciseThatStartsWithinHalfAnHourAfterALow_IsSkipped()
    {
        var withoutLow = new RecurringEventsScenario().Ramp(Local(0, 17), Local(0, 17, 50), 180, 110, Local(0, 19));
        withoutLow.Exercise.Add(new MillsInterval(Local(0, 16, 45), Local(0, 17, 45)));
        Result(withoutLow).Count.Should().Be(1);

        var afterLow = new RecurringEventsScenario()
            .Glucose(Local(0, 16), Local(0, 16, 30), 60)
            .Ramp(Local(0, 17), Local(0, 17, 50), 180, 110, Local(0, 19));
        afterLow.Exercise.Add(new MillsInterval(Local(0, 16, 45), Local(0, 17, 45)));

        Result(afterLow).Count.Should().Be(0);
    }

    [Fact]
    public void ExerciseThatStartsDuringALow_IsSkipped()
    {
        var scenario = new RecurringEventsScenario()
            .Glucose(Local(0, 16), Local(0, 16, 40), 60)
            .Ramp(Local(0, 17), Local(0, 17, 50), 180, 110, Local(0, 19));
        scenario.Exercise.Add(new MillsInterval(Local(0, 16, 20), Local(0, 17, 30)));

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void AnIntervalSetForALow_DoesNotHideAWorkoutItOverlaps()
    {
        var scenario = new RecurringEventsScenario()
            .Glucose(Local(0, 16), Local(0, 16, 30), 60)
            .Ramp(Local(0, 17, 10), Local(0, 18), 180, 110, Local(0, 19));
        scenario.Exercise.Add(new MillsInterval(Local(0, 16, 40), Local(0, 17, 20)));
        scenario.Exercise.Add(new MillsInterval(Local(0, 17, 10), Local(0, 18, 10)));

        var occurrence = Result(scenario).Occurrences.Single();

        occurrence.Time.Should().Be("17:10");
        occurrence.Drop.Should().Be(70);
    }

    [Fact]
    public void AFilterThatRemovesFiveMinutesOfAWorkout_SkipsThatWorkoutOnly()
    {
        var scenario = new RecurringEventsScenario();
        Workout(scenario, 0, 17);
        Workout(scenario, 1, 17);
        Workout(scenario, 2, 8);
        scenario.Masked.Add(new MillsInterval(Local(0, 17, 55), Local(0, 18)));

        var result = Result(scenario);

        result.NotCheckedReason.Should().BeNull();
        result.ExerciseSessionsChecked.Should().Be(2);
        result.ExerciseSessionsNotChecked.Should().Be(1);
        result.Occurrences.Select(o => (o.Date, o.Time)).Should().Equal(("2024-06-12", "08:00"), ("2024-06-11", "17:00"));
    }

    [Fact]
    public void AFilterInTheHourAfterAWorkout_SkipsIt()
    {
        var scenario = Workout(new RecurringEventsScenario(), 0, 17);
        Workout(scenario, 1, 17);
        scenario.Masked.Add(new MillsInterval(Local(0, 18, 30), Local(0, 18, 40)));

        var result = Result(scenario);

        result.ExerciseSessionsChecked.Should().Be(1);
        result.ExerciseSessionsNotChecked.Should().Be(1);
    }

    [Fact]
    public void TimeBeforeTheRange_DoesNotSkipAWorkout()
    {
        var scenario = new RecurringEventsScenario().Ramp(Local(0, 0, 10), Local(0, 0, 50), 180, 110, Local(0, 2));
        scenario.Exercise.Add(new MillsInterval(Local(-1, 23, 30), Local(0, 0, 30)));

        var result = Result(scenario);

        result.NotCheckedReason.Should().BeNull();
        result.ExerciseSessionsChecked.Should().Be(1);
        result.ExerciseSessionsNotChecked.Should().Be(0);
        result.Count.Should().Be(1);
    }

    [Fact]
    public void AWorkoutThatEndsMoreThanAnHourBeforeTheRange_IsNotCounted()
    {
        var scenario = new RecurringEventsScenario();
        scenario.Exercise.Add(new MillsInterval(Local(-1, 21), Local(-1, 22)));

        var result = Result(scenario);

        result.NotCheckedReason.Should().BeNull();
        result.ExerciseSessionsChecked.Should().Be(0);
        result.ExerciseSessionsNotChecked.Should().Be(0);
    }

    [Fact]
    public void OpenLoopTimeDuringAWorkout_SkipsIt()
    {
        var scenario = Workout(new RecurringEventsScenario(), 0, 17);
        Workout(scenario, 1, 17);
        scenario.OpenLoop.Add(new MillsInterval(Local(0, 17, 20), Local(0, 17, 40)));

        var result = Result(scenario);

        result.ExerciseSessionsChecked.Should().Be(1);
        result.ExerciseSessionsNotChecked.Should().Be(1);
        result.Occurrences.Single().Date.Should().Be("2024-06-11");
    }

    [Fact]
    public void WhenTheFiltersRemovePartOfEveryWorkout_TheRuleIsNotChecked()
    {
        var scenario = Workout(new RecurringEventsScenario(), 0, 17);
        Workout(scenario, 1, 17);
        scenario.Masked.Add(new MillsInterval(Local(0, 17, 30), Local(0, 19)));
        scenario.OpenLoop.Add(new MillsInterval(Local(1, 16), Local(1, 17, 10)));

        var result = Result(scenario);

        result.NotCheckedReason.Should().Be(RecurringEventNotCheckedReason.ExerciseMasked);
        result.ExerciseSessionsChecked.Should().Be(0);
        result.ExerciseSessionsNotChecked.Should().Be(2);
        result.Count.Should().Be(0);
        result.Occurrences.Should().BeEmpty();
    }

    [Fact]
    public void WithNoExercise_TheRuleIsCheckedAndFindsNothing()
    {
        var scenario = new RecurringEventsScenario();
        scenario.Masked.Add(new MillsInterval(Local(1, 8), Local(1, 9)));

        var result = Result(scenario);

        result.NotCheckedReason.Should().BeNull();
        result.Count.Should().Be(0);
        result.ExerciseSessionsChecked.Should().Be(0);
        result.ExerciseSessionsNotChecked.Should().Be(0);
    }

    [Fact]
    public void ASkippedWorkoutThatStartsDuringALow_IsNotCountedAsNotChecked()
    {
        var scenario = new RecurringEventsScenario()
            .Glucose(Local(0, 16), Local(0, 16, 40), 60)
            .Ramp(Local(1, 17), Local(1, 17, 50), 180, 110, Local(1, 19));
        scenario.Exercise.Add(new MillsInterval(Local(0, 16, 20), Local(0, 17, 30)));
        scenario.Exercise.Add(new MillsInterval(Local(1, 17), Local(1, 18)));
        scenario.Masked.Add(new MillsInterval(Local(0, 16, 50), Local(0, 17)));

        var result = Result(scenario);

        result.ExerciseSessionsChecked.Should().Be(1);
        result.ExerciseSessionsNotChecked.Should().Be(0);
        result.Count.Should().Be(1);
    }

    [Fact]
    public void TheBreakdown_IsTheShareAboveTwoUnits_WhenIobIsKnownForAtLeastHalf()
    {
        var scenario = new RecurringEventsScenario();
        Workout(scenario, 0, 17);
        Workout(scenario, 1, 17);
        Workout(scenario, 2, 8);
        scenario.IobAt = at => at < Local(1, 0) ? 3 : 1;

        var result = Result(scenario);

        result.Breakdown!.Kind.Should().Be(RecurringEventBreakdownKind.IobAbove);
        result.Breakdown.Of.Should().Be(3);
        var bucket = result.Breakdown.Buckets.Single();
        bucket.Count.Should().Be(1);
        bucket.Share.Should().Be(0.333);
    }

    [Fact]
    public void TheBreakdown_IsByTimeOfDay_WhenIobIsNotKnown()
    {
        var scenario = new RecurringEventsScenario();
        Workout(scenario, 0, 17);
        Workout(scenario, 1, 17);
        Workout(scenario, 2, 8);

        var result = Result(scenario);

        result.Breakdown!.Kind.Should().Be(RecurringEventBreakdownKind.TimeOfDay);
        result.Breakdown.Buckets.Select(b => (b.TimeOfDay, b.Count)).Should().Equal(
            (RecurringEventTimeOfDay.Afternoon, 2),
            (RecurringEventTimeOfDay.Morning, 1));
    }

    [Theory]
    [InlineData(401, 200, SensorRangeSide.Above)]
    [InlineData(110, 39, null)]
    public void ADropFromOrToAStandIn_HasNoSize(double from, double to, SensorRangeSide? start)
    {
        var occurrence = Result(Workout(new RecurringEventsScenario(), 0, 17, from, to)).Occurrences.Single();

        occurrence.StartOutsideSensorRange.Should().Be(start);
        occurrence.Drop.Should().BeNull();
    }

    [Theory]
    [InlineData(401, 200, 0)]
    [InlineData(110, 39, 50)]
    public void ADropWhoseEndIsMeasuredFirstAndThenAStandInOfTheSameValue_HasNoSize(double from, double to, int measuredMinute)
    {
        var start = Local(0, 17);
        var scenario = new RecurringEventsScenario()
            .Glucose(start, start + 10 * Minute, from)
            .Ramp(start + 5 * Minute, start + 50 * Minute, from, to, start + 2 * Hour);
        scenario.Exercise.Add(new MillsInterval(start, start + Hour));
        scenario.Measured.Add(start + measuredMinute * Minute);

        Result(scenario).Occurrences.Single().Drop.Should().BeNull();
    }
}
