using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Wrapped;
using static Nocturne.Core.Clinical.Tests.Wrapped.WrappedTherapyFixtures;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class WrappedMealsTests
{
    private static readonly long From = At(0, 0);
    private static readonly long To = At(40, 0);

    private static long Noon(int day) => At(day, 12);

    private static WrappedMealAnalysis Analyse(
        IEnumerable<GlucoseSample>? glucose = null,
        IEnumerable<CarbEvent>? carbs = null,
        IEnumerable<InsulinDose>? doses = null,
        IEnumerable<WrappedStepSample>? steps = null) =>
        WrappedMeals.Analyse(glucose ?? [], carbs ?? [], doses ?? [], steps ?? [], TimeZoneInfo.Utc, From, To);

    /// <summary>A meal at noon of each day, rising by the day's rise from 110 mg/dL.</summary>
    private static (List<CarbEvent> Carbs, List<GlucoseSample> Glucose) Meals(params double[] rises) =>
    (
        [.. rises.Select((_, day) => Carbs(Noon(day), 40))],
        [.. rises.SelectMany((rise, day) => MealCurve(Noon(day), 110, rise))]
    );

    [Fact]
    public void A_meal_that_stays_in_range_for_three_hours_is_steady_and_one_without_readings_is_not_judged()
    {
        var (carbs, glucose) = Meals([.. Enumerable.Repeat(50.0, 10), 100, 100]);
        carbs.Add(Carbs(Noon(20), 30));

        var analysis = Analyse(glucose, carbs);
        var result = WrappedMeals.SteadyMeals(analysis)!;

        analysis.Meals.Should().HaveCount(13);
        analysis.Meals[^1].Steady.Should().BeNull();
        (result.Count, result.Percent).Should().Be((10, 83.3), "10 of the 12 meals with readings stayed under 180 mg/dL");
        result.Curves.Should().HaveCount(10);
        result.Curves[0].Should().HaveCount(WrappedMeals.CurvePoints);
        (result.Curves[0][0], result.Curves[0][12]).Should().Be(((double?)110, (double?)160));
    }

    [Fact]
    public void A_meal_with_readings_for_two_of_its_three_hours_is_not_judged()
    {
        var analysis = Analyse(MealCurve(Noon(0), 110, 50).Where(g => g.Mills <= Noon(0) + 2 * Hour), [Carbs(Noon(0), 40)]);

        analysis.Meals.Single().Steady.Should().BeNull();
        analysis.Meals.Single().PeakRiseMgdl.Should().BeNull();
        analysis.Summary.SteadyPercent.Should().BeNull();
    }

    [Fact]
    public void Steady_meals_need_ten_and_show_twelve_spread_through_the_year()
    {
        var (fewCarbs, fewGlucose) = Meals([.. Enumerable.Repeat(50.0, 9)]);
        WrappedMeals.SteadyMeals(Analyse(fewGlucose, fewCarbs)).Should().BeNull();

        var (carbs, glucose) = Meals([.. Enumerable.Repeat(50.0, 30)]);
        WrappedMeals.SteadyMeals(Analyse(glucose, carbs))!.Curves.Should().HaveCount(WrappedMeals.SteadyCurveCount);
    }

    [Fact]
    public void A_pre_bolus_is_a_first_bolus_five_to_sixty_minutes_before_the_carbs()
    {
        int[] leads = [10, 10, 15, 15, 15, 20, 20, 20, 30, 30];
        var carbs = Enumerable.Range(0, 13).Select(day => Carbs(Noon(day), 40)).ToList();
        var doses = leads.Select((lead, day) => Manual(Noon(day) - lead * Minute, 4)).ToList();
        doses.Add(Manual(Noon(0) + 30 * Minute, 1));
        doses.Add(Manual(Noon(10) - 3 * Minute, 4));
        doses.Add(Manual(Noon(11) + 10 * Minute, 4));
        doses.Add(Automatic(Noon(12) - 20 * Minute, 1));

        var analysis = Analyse(carbs: carbs, doses: doses);
        var result = WrappedMeals.PreBolus(analysis)!;

        result.Should().BeEquivalentTo(new WrappedPreBolusResult(10, 83.3, 18, leads),
            "10 of the 12 meals with a manual bolus; the median of 15 and 20 minutes rounds to 18");
        analysis.Meals[12].Bolused.Should().BeFalse("an automatic bolus is not the person's");
    }

    [Fact]
    public void Pre_boluses_need_ten()
    {
        var carbs = Enumerable.Range(0, 9).Select(day => Carbs(Noon(day), 40));
        var doses = Enumerable.Range(0, 9).Select(day => Manual(Noon(day) - 15 * Minute, 4));

        WrappedMeals.PreBolus(Analyse(carbs: carbs, doses: doses)).Should().BeNull();
    }

    /// <summary>
    /// Meals on days 0 to 4 rise by <paramref name="walkedRise"/> after a walk, on days 5 to 9 by <paramref name="unwalkedRise"/>
    /// without one, and day 10 has no step record at all.
    /// </summary>
    private static WrappedMealAnalysis WalkYear(double walkedRise, double unwalkedRise, int walked = 5)
    {
        var rises = Enumerable.Range(0, 11).Select(day => day < 5 ? walkedRise : unwalkedRise).ToArray();
        var (carbs, glucose) = Meals(rises);
        var steps = Enumerable.Range(0, 10)
            .Select(day => Steps(Noon(day) + 30 * Minute, day < walked ? 1200 : 200))
            .Append(Steps(Noon(5) + 100 * Minute, 5000));
        return Analyse(glucose, carbs, steps: steps);
    }

    [Fact]
    public void Walked_meals_rise_less_than_meals_without_a_walk_on_days_with_steps()
    {
        var analysis = WalkYear(walkedRise: 30, unwalkedRise: 60);
        var result = WrappedMeals.Walks(analysis)!;

        analysis.Meals[10].Walked.Should().BeNull("no step record that day says whether there was a walk");
        analysis.Meals[5].Walked.Should().BeFalse("5,000 steps 100 minutes after the meal are past the walk window");
        (result.Count, result.Percent, result.SmallerRiseMgdl).Should().Be((5, 50.0, 30.0));
        result.WithWalk.Should().HaveCount(WrappedMeals.CurvePoints);
        (result.WithWalk[0], result.WithWalk[12], result.Without[12]).Should().Be(((double?)110, (double?)140, (double?)170));
    }

    [Fact]
    public void A_day_total_says_nothing_about_a_walk()
    {
        var steps = new[]
        {
            new WrappedStepSample(At(0, 0), 9_000, IsDayTotal: true),
            new WrappedStepSample(At(1, 0), 9_000, IsDayTotal: true),
            new WrappedStepSample(At(1, 9), 300),
            new WrappedStepSample(At(2, 0), 9_000),
            new WrappedStepSample(Noon(3) + 30 * Minute, 9_000, IsDayTotal: true),
        };

        var analysis = Analyse(carbs: [Carbs(At(0, 23), 40), Carbs(At(1, 23), 40), Carbs(At(2, 0), 40), Carbs(Noon(3), 40)], steps: steps);

        analysis.Meals.Select(m => m.StepsAfter).Should().Equal([null, 9_000, 9_000, null],
            "a day with only a total is a day with no steps, and other steps of the day still answer");
    }

    [Fact]
    public void Walks_need_a_smaller_rise_and_five_walked_meals()
    {
        WrappedMeals.Walks(WalkYear(walkedRise: 60, unwalkedRise: 30)).Should().BeNull("walked meals rose more");
        WrappedMeals.Walks(WalkYear(walkedRise: 30, unwalkedRise: 60, walked: 4)).Should().BeNull();
    }

    [Fact]
    public void The_summary_gives_each_share_over_the_meals_it_can_judge()
    {
        var summary = WalkYear(walkedRise: 30, unwalkedRise: 60).Summary;

        summary.Should().Be(new WrappedMealSummary(11, 100, null, 50, null));
        Analyse().Summary.Should().Be(new WrappedMealSummary(0, null, null, null, null));
    }
}
