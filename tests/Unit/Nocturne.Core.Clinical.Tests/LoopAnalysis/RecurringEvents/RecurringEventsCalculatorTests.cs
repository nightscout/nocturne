using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;
using static Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents.RecurringEventsScenario;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents;

public class RecurringEventsCalculatorTests
{
    [Fact]
    public void WithNoGlucose_NoRuleIsChecked()
    {
        var scenario = new RecurringEventsScenario().Meal(Local(0, 8), 40).Bolus(Local(0, 8), 4);
        scenario.Gaps.Add(new MillsInterval(Start - Day, scenario.End + Day));

        var range = scenario.Calculate();

        range.Events.Select(e => e.Kind).Should().BeEquivalentTo(Enum.GetValues<RecurringEventKind>());
        range.Events.Should().OnlyContain(e =>
            e.NotCheckedReason == RecurringEventNotCheckedReason.NoGlucose && e.Count == 0 && e.Occurrences.Count == 0 && e.Breakdown == null);
        range.GlucoseCoverage.Should().Be(0);
    }

    [Fact]
    public void GlucoseOnlyOutsideTheAnalysedTime_IsNoGlucose()
    {
        var scenario = new RecurringEventsScenario { Days = 2 };
        scenario.Gaps.Add(new MillsInterval(Start, Local(1, 0)));
        scenario.Masked.Add(new MillsInterval(Local(1, 0), scenario.End));

        scenario.Calculate().Events.Should().OnlyContain(e => e.NotCheckedReason == RecurringEventNotCheckedReason.NoGlucose);
    }

    [Fact]
    public void WhenMealsAreNotLogged_OnlyTheMealRulesAreNotChecked()
    {
        var scenario = new RecurringEventsScenario { Style = MealAnnouncementStyle.Unannounced };

        var events = scenario.Calculate().Events;

        events.Where(e => e.NotCheckedReason is not null).Select(e => e.Kind).Should().BeEquivalentTo(
            [RecurringEventKind.RiseAfterMeal, RecurringEventKind.LateRiseAfterMeal]);
        events.Where(e => e.NotCheckedReason is not null)
            .Should().OnlyContain(e => e.NotCheckedReason == RecurringEventNotCheckedReason.MealsNotLogged);
        events.Should().OnlyContain(e => !e.MealsPartlyLogged);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhenTheAnalysedTimeIsTooShortToTellHowMealsAreLogged_OnlyTheMealRulesAreNotChecked(bool noProfile)
    {
        var range = new RecurringEventsScenario { Style = null, NoProfile = noProfile }.Calculate();

        range.Events.Where(e => e.NotCheckedReason is not null).Select(e => e.Kind).Should().BeEquivalentTo(
            [RecurringEventKind.RiseAfterMeal, RecurringEventKind.LateRiseAfterMeal]);
        range.Events.Where(e => e.NotCheckedReason is not null)
            .Should().OnlyContain(e => e.NotCheckedReason == RecurringEventNotCheckedReason.TooLittleAnalysedTime);
        (range.MealAnnouncement is null).Should().Be(noProfile);
    }

    [Fact]
    public void ForAHistoryClampedCaller_OnlyTimeWhoseLookBackIsVisibleCounts()
    {
        var scenario = new RecurringEventsScenario { HistoryVisibleFrom = Local(1, 0) }
            .Glucose(Local(0, 10), Local(0, 14), 220)
            .Glucose(Local(1, 6), Local(1, 10), 220)
            .Glucose(Local(1, 12), Local(1, 16), 220);

        var result = scenario.Result(RecurringEventKind.LongHigh);

        RecurringEventsCalculator.HistoryLookbackMs.Should().BeInRange(6 * Hour + 1, 12 * Hour, "the highs straddle the readable edge");
        result.Occurrences.Select(o => o.Date + " " + o.Time).Should().ContainSingle()
            .Which.Should().Be("2024-06-11 12:00", "a rule reads up to its look back before an occurrence, which must be visible");
    }

    [Fact]
    public void ForACallerWithAllHistory_TheMaskIsUnchanged()
    {
        var mask = new LoopAnalysisMask(IntervalSet.Of(Start, Start + Day), IntervalSet.Of(Start, Start + Day));

        RecurringEventsCalculator.Readable(mask, null).Should().BeSameAs(mask);
    }

    [Fact]
    public void WhenSomeMealsAreLogged_OnlyTheMealRulesCarryTheCaveat()
    {
        var range = new RecurringEventsScenario { Style = MealAnnouncementStyle.Partial }.Calculate();

        range.Events.Where(e => e.MealsPartlyLogged).Select(e => e.Kind).Should().BeEquivalentTo(
            [RecurringEventKind.RiseAfterMeal, RecurringEventKind.LateRiseAfterMeal]);
        range.Events.Should().OnlyContain(e => e.NotCheckedReason == null);
        range.MealAnnouncement!.Style.Should().Be(MealAnnouncementStyle.Partial);
    }

    [Fact]
    public void ARuleWithNothingFound_HasACountOfZeroAndNoBreakdown()
    {
        var result = new RecurringEventsScenario().Result(RecurringEventKind.LongHigh);

        result.NotCheckedReason.Should().BeNull();
        result.Count.Should().Be(0);
        result.PerWeek.Should().Be(0);
        result.Breakdown.Should().BeNull();
        result.ByHour.Should().HaveCount(24).And.OnlyContain(n => n == 0);
    }

    [Fact]
    public void PerWeek_IsARateOverTheAnalysedTime()
    {
        var scenario = new RecurringEventsScenario { Days = 7 }.Glucose(Local(0, 10), Local(0, 14), 220);
        scenario.Result(RecurringEventKind.LongHigh).PerWeek.Should().Be(1);

        scenario.Masked.Add(new MillsInterval(Local(3, 12), scenario.End));
        scenario.Result(RecurringEventKind.LongHigh).PerWeek.Should().Be(2);
    }

    [Fact]
    public void AnOccurrenceInMaskedTime_IsNotCounted()
    {
        var scenario = new RecurringEventsScenario().Glucose(Local(0, 10), Local(0, 14), 220);
        scenario.Masked.Add(new MillsInterval(Local(0, 9), Local(0, 11)));

        scenario.Result(RecurringEventKind.LongHigh).Count.Should().Be(0);
    }

    [Fact]
    public void OccurrencesAreNewestFirst_AndCountedByLocalHour()
    {
        var scenario = new RecurringEventsScenario()
            .Glucose(Local(0, 10), Local(0, 14), 220)
            .Glucose(Local(2, 19), Local(2, 23), 220);

        var result = scenario.Result(RecurringEventKind.LongHigh);

        result.Occurrences.Select(o => o.Date).Should().Equal("2024-06-12", "2024-06-10");
        result.ByHour[10].Should().Be(1);
        result.ByHour[19].Should().Be(1);
    }

    [Fact]
    public void GlucoseCoverage_IsTheShareOfAnalysedTimeTheReadingsStandFor()
    {
        var scenario = new RecurringEventsScenario { Days = 2 };
        scenario.Gaps.Add(new MillsInterval(Local(0, 6), Local(0, 18)));

        scenario.Calculate().GlucoseCoverage.Should().BeApproximately(0.75, 0.005);
    }

    [Fact]
    public void TheMealRules_AreTheOnesThatStartFromALoggedMeal()
    {
        Enum.GetValues<RecurringEventKind>().Where(RecurringEventsCalculator.StartsFromLoggedMeals).Should().BeEquivalentTo(
            [RecurringEventKind.RiseAfterMeal, RecurringEventKind.LateRiseAfterMeal]);
    }
}
