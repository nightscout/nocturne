using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents.RecurringEventsScenario;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents;

public class LowAfterDoseDetectorTests
{
    /// <summary>A scenario with a 30-minute low at 60 mg/dL from local 13:00 on day <paramref name="day"/>.</summary>
    private static RecurringEventsScenario LowAt13(int day = 0) =>
        new RecurringEventsScenario().Glucose(Local(day, 13), Local(day, 13, 30), 60);

    private static RecurringEventResult Result(RecurringEventsScenario scenario) => scenario.Result(RecurringEventKind.LowAfterDose);

    [Fact]
    public void ALow_ThreeHoursAfterACorrectionBolus_IsFound_WithItsCauseAndValues()
    {
        var result = Result(LowAt13().Bolus(Local(0, 10), 2));

        result.Count.Should().Be(1);
        var occurrence = result.Occurrences.Single();
        occurrence.At.Should().Be(Local(0, 13).ToUtcDateTime());
        occurrence.Date.Should().Be("2024-06-10");
        occurrence.Time.Should().Be("13:00");
        occurrence.Cause.Should().Be(LowAfterDoseCause.CorrectionBolus);
        occurrence.HoursAfterDose.Should().Be(3);
        occurrence.Nadir.Should().Be(60);
        occurrence.Minutes.Should().Be(30);
    }

    [Fact]
    public void CarbsAfterTheDose_ExcludeTheLow()
    {
        Result(LowAt13().Bolus(Local(0, 10), 2).Meal(Local(0, 11), 15)).Count.Should().Be(0);
    }

    [Fact]
    public void ABolusLessThanFifteenMinutesBeforeTheLow_IsNotItsDose()
    {
        Result(LowAt13().Bolus(Local(0, 12, 50), 2)).Count.Should().Be(0);
    }

    [Fact]
    public void ABolusMoreThanFourHoursBeforeTheLow_IsNotItsDose()
    {
        Result(LowAt13().Bolus(Local(0, 8, 30), 2)).Count.Should().Be(0);
    }

    [Fact]
    public void ABolusWithCarbsNearIt_IsAMealBolus()
    {
        var result = Result(LowAt13().Meal(Local(0, 10), 40).Bolus(Local(0, 10, 5), 4));

        result.Occurrences.Single().Cause.Should().Be(LowAfterDoseCause.MealBolus);
    }

    [Fact]
    public void ALaterCorrection_IsTheCause_OverTheMealBeforeIt()
    {
        var result = Result(LowAt13().Meal(Local(0, 9, 30), 40).Bolus(Local(0, 9, 30), 4).Bolus(Local(0, 11), 1));

        var occurrence = result.Occurrences.Single();
        occurrence.Cause.Should().Be(LowAfterDoseCause.CorrectionBolus);
        occurrence.HoursAfterDose.Should().Be(2);
    }

    [Fact]
    public void ARiseWithOneUnitOfAutomaticBoluses_IsADose()
    {
        var scenario = LowAt13().Rise(Local(0, 10))
            .AutomaticBolus(Local(0, 10, 10), 0.5).AutomaticBolus(Local(0, 10, 20), 0.5).AutomaticBolus(Local(0, 10, 30), 0.5);

        var occurrence = Result(scenario).Occurrences.Single();

        occurrence.Cause.Should().Be(LowAfterDoseCause.AutomaticBolusesAfterRise);
        occurrence.HoursAfterDose.Should().Be(3, "dated from the rise, which had no manual bolus");
    }

    [Fact]
    public void ARiseWithLessThanOneUnitOfAutomaticBoluses_AndNoBolus_IsNotADose()
    {
        var scenario = LowAt13().Rise(Local(0, 10)).AutomaticBolus(Local(0, 10, 10), 0.4).AutomaticBolus(Local(0, 10, 20), 0.4);

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void AutomaticBolusesAfterTheLowStarts_DoNotMakeTheRiseADose()
    {
        var scenario = LowAt13().Rise(Local(0, 12))
            .AutomaticBolus(Local(0, 12, 10), 0.5).AutomaticBolus(Local(0, 13, 10), 0.6);

        Result(scenario).Count.Should().Be(0, "only 0.5 U was given before the low");
    }

    [Fact]
    public void ARiseLessThanThirtyMinutesBeforeTheLow_IsNotItsDose()
    {
        var scenario = LowAt13().Rise(Local(0, 12, 40)).Bolus(Local(0, 12, 50), 2).AutomaticBolus(Local(0, 12, 45), 1.5);

        Result(scenario).Count.Should().Be(0, "the rise and its bolus came too close to the low to cause it");
    }

    [Fact]
    public void ARiseLessThanThirtyMinutesBeforeTheLow_LeavesAnEarlierBolusTheCause()
    {
        var scenario = LowAt13().Bolus(Local(0, 10), 2).Rise(Local(0, 12, 40)).AutomaticBolus(Local(0, 12, 45), 1.5);

        var occurrence = Result(scenario).Occurrences.Single();

        occurrence.Cause.Should().Be(LowAfterDoseCause.CorrectionBolus);
        occurrence.HoursAfterDose.Should().Be(3);
    }

    [Fact]
    public void ARiseWithAManualBolus_IsCausedByTheBolusBeforeTheRise()
    {
        var occurrence = Result(LowAt13().Rise(Local(0, 10)).Bolus(Local(0, 9, 40), 3)).Occurrences.Single();

        occurrence.Cause.Should().Be(LowAfterDoseCause.BolusBeforeRise);
        occurrence.HoursAfterDose.Should().BeApproximately(3.333, 0.001);
    }

    [Fact]
    public void ACorrectionAfterARise_IsTheCause_OverTheRise()
    {
        var scenario = LowAt13().Rise(Local(0, 10))
            .AutomaticBolus(Local(0, 10, 10), 0.6).AutomaticBolus(Local(0, 10, 20), 0.6)
            .Bolus(Local(0, 11), 1);

        Result(scenario).Occurrences.Single().Cause.Should().Be(LowAfterDoseCause.CorrectionBolus);
    }

    [Fact]
    public void ALowOutsideTheAnalysedTime_IsNotCounted()
    {
        var scenario = LowAt13().Bolus(Local(0, 10), 2);
        scenario.Masked.Add(new MillsInterval(Local(0, 12), Local(0, 14)));

        Result(scenario).Count.Should().Be(0);
    }

    [Fact]
    public void TheBreakdown_IsTheShareByCause_TheMostCommonFirst()
    {
        var scenario = new RecurringEventsScenario()
            .Glucose(Local(0, 13), Local(0, 13, 30), 60).Bolus(Local(0, 10), 2)
            .Glucose(Local(1, 13), Local(1, 13, 30), 60).Bolus(Local(1, 10), 2)
            .Glucose(Local(2, 13), Local(2, 13, 30), 60).Meal(Local(2, 10), 40).Bolus(Local(2, 10), 4);

        var result = Result(scenario);

        result.Count.Should().Be(3);
        result.Occurrences.Select(o => o.Date).Should().Equal("2024-06-12", "2024-06-11", "2024-06-10");
        result.Breakdown!.Kind.Should().Be(RecurringEventBreakdownKind.Cause);
        result.Breakdown.Of.Should().Be(3);
        result.Breakdown.Buckets.Select(b => (b.Cause, b.Count, b.Share)).Should().Equal(
            (LowAfterDoseCause.CorrectionBolus, 2, 0.667),
            (LowAfterDoseCause.MealBolus, 1, 0.333));
        result.ByHour[13].Should().Be(3);
        result.PerWeek.Should().Be(7);
    }

    [Fact]
    public void ANadirThatIsAStandIn_SaysSo()
    {
        Result(new RecurringEventsScenario().Glucose(Local(0, 13), Local(0, 13, 30), 39).Bolus(Local(0, 10), 2))
            .Occurrences.Single().NadirOutsideSensorRange.Should().Be(SensorRangeSide.Below);
    }
}
