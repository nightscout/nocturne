using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class InsulinToCarbRatioTests
{
    private static readonly DateTime DayStart = new(2024, 11, 18, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime DayEnd = DayStart.AddDays(1);

    private readonly StatisticsService _statisticsService = new(TimeProvider.System);

    private static CarbIntake Carbs(double hours, double grams, Guid? correlationId = null) =>
        new() { Id = Guid.NewGuid(), Carbs = grams, Timestamp = DayStart.AddHours(hours), CorrelationId = correlationId };

    private static Bolus Bolus(double hours, double units, Guid? correlationId = null, bool automatic = false) =>
        new()
        {
            Id = Guid.NewGuid(),
            Insulin = units,
            Timestamp = DayStart.AddHours(hours),
            CorrelationId = correlationId,
            Automatic = automatic,
        };

    private InsulinDeliveryStatistics Delivery(
        IEnumerable<Bolus> boluses, IEnumerable<CarbIntake> carbs, IEnumerable<Bolus>? algorithmBoluses = null) =>
        _statisticsService.CalculateInsulinDeliveryStatistics(
            boluses, algorithmBoluses ?? [], Array.Empty<TempBasal>(), PumpSuspensions.None, carbs, DayStart, DayEnd, new DateTimeOffset(DayEnd).ToUnixTimeMilliseconds());

    private static TempBasal Temp(
        double from, double to, double rate, double? scheduled, TempBasalOrigin origin) => new()
        {
            Id = Guid.NewGuid(),
            StartTimestamp = DayStart.AddHours(from),
            EndTimestamp = DayStart.AddHours(to),
            Rate = rate,
            ScheduledRate = scheduled,
            Origin = origin,
            Device = "pump",
        };

    private InsulinDeliveryStatistics DeliveryWithTemps(
        IEnumerable<Bolus> boluses, IEnumerable<CarbIntake> carbs, IEnumerable<TempBasal> temps, IEnumerable<Bolus>? algorithmBoluses = null) =>
        _statisticsService.CalculateInsulinDeliveryStatistics(
            boluses, algorithmBoluses ?? [], temps, PumpSuspensions.None, carbs, DayStart, DayEnd,
            new DateTimeOffset(DayEnd).ToUnixTimeMilliseconds());

    private static (List<Bolus> Boluses, List<CarbIntake> Carbs) ExampleDay() =>
    (
        [Bolus(8 - 20 / 60.0, 5), Bolus(12.5, 6), Bolus(19, 7)],
        [Carbs(8, 50), Carbs(12.5, 60), Carbs(15.5, 20), Carbs(19, 70), Carbs(22, 15)]
    );

    [Fact]
    public void ExampleDay_RatioIsMealGramsOverTheirBolusesWithSnackAndHypoUnpaired()
    {
        var (boluses, carbs) = ExampleDay();

        var result = Delivery(boluses, carbs);

        result.IcRatio.Should().Be(10.0, "180 g of meals over their 18 U");
        result.UnpairedCarbs.Should().Be(35, "the 20 g snack and the 15 g hypo treatment had no bolus");
        result.MealBoluses.Should().Be(3);
        result.CorrectionBoluses.Should().Be(0);
    }

    [Fact]
    public void ExampleDay_TreatmentSummaryRatioUsesTheSamePairing()
    {
        var (boluses, carbs) = ExampleDay();

        _statisticsService.CalculateTreatmentSummary(boluses, carbs).CarbToInsulinRatio.Should().Be(10.0);
    }

    [Fact]
    public void PreBolusFortyFiveMinutesAhead_PairsWithTheMeal()
    {
        var result = Delivery([Bolus(12 - 0.75, 4)], [Carbs(12, 48)]);

        result.IcRatio.Should().Be(12.0);
        result.UnpairedCarbs.Should().Be(0);
        result.MealBoluses.Should().Be(1);
    }

    [Fact]
    public void BolusFortyMinutesAfterTheMeal_IsACorrection()
    {
        var result = Delivery([Bolus(12 + 40 / 60.0, 4)], [Carbs(12, 48)]);

        result.IcRatio.Should().BeNull();
        result.UnpairedCarbs.Should().Be(48);
        result.MealBoluses.Should().Be(0);
        result.CorrectionBoluses.Should().Be(1);
    }

    [Fact]
    public void BolusBetweenTwoMeals_PairsOnlyWithTheNearer()
    {
        var result = Delivery([Bolus(12 + 25 / 60.0, 5)], [Carbs(12, 30), Carbs(13, 50)]);

        result.IcRatio.Should().Be(6.0, "the bolus is 25 minutes after the 30 g meal and 35 before the 50 g one");
        result.UnpairedCarbs.Should().Be(50);
    }

    [Fact]
    public void BolusEquidistantFromTwoMeals_PairsWithTheEarlier()
    {
        var result = Delivery([Bolus(12.5, 5)], [Carbs(12.25, 30), Carbs(12.75, 50)]);

        result.IcRatio.Should().Be(6.0);
        result.UnpairedCarbs.Should().Be(50);
    }

    [Fact]
    public void CorrelationId_WinsOverDistance()
    {
        var link = Guid.NewGuid();

        var result = Delivery([Bolus(12, 5, link)], [Carbs(12, 30), Carbs(14, 50, link)]);

        result.IcRatio.Should().Be(10.0, "the bolus is linked to the 50 g meal two hours away");
        result.UnpairedCarbs.Should().Be(30);
    }

    [Fact]
    public void ExampleDay_AnAlgorithmBolusBeforeTheHypoTreatmentLeavesItUnpaired()
    {
        var (boluses, carbs) = ExampleDay();

        var result = Delivery(boluses, carbs, [Bolus(21 + 10 / 60.0, 0.3, automatic: true)]);

        result.IcRatio.Should().Be(10.0);
        result.UnpairedCarbs.Should().Be(35);
    }

    [Fact]
    public void AlgorithmBolusInTheWindowOfAManuallyBolusedMeal_AddsToItsUnits()
    {
        var result = Delivery([Bolus(12, 2)], [Carbs(12, 30)], [Bolus(12.25, 1, automatic: true)]);

        result.IcRatio.Should().Be(10.0, "30 g over 2 U manual plus 1 U automatic");
        result.UnpairedCarbs.Should().Be(0);
    }

    [Fact]
    public void ClosedLoopDayWithOnlyAlgorithmBoluses_HasNoRatioAndEveryCarbUnpaired()
    {
        List<Bolus> smbs = [Bolus(7.75, 0.5, automatic: true), Bolus(12.25, 0.8, automatic: true), Bolus(18.5, 1, automatic: true)];
        List<CarbIntake> carbs = [Carbs(8, 40), Carbs(12.5, 50), Carbs(19, 60)];

        var result = Delivery([], carbs, smbs);

        result.IcRatio.Should().BeNull();
        result.UnpairedCarbs.Should().Be(150);
        _statisticsService.CalculateTreatmentSummary(smbs, carbs).CarbToInsulinRatio.Should().BeNull();
    }

    [Fact]
    public void NoPairedInsulin_RatioIsNull()
    {
        var result = Delivery([Bolus(6, 2)], [Carbs(12, 15)]);

        result.IcRatio.Should().BeNull();
        result.UnpairedCarbs.Should().Be(15);
        _statisticsService.CalculateTreatmentSummary([Bolus(6, 2)], [Carbs(12, 15)]).CarbToInsulinRatio.Should().BeNull();
    }

    [Fact]
    public void AnExtendedBolusTempBasalAfterAnImmediateBolus_AddsItsInsulinAboveTheScheduleToTheMeal()
    {
        var extended = Temp(12, 14, 2.0, 1.0, TempBasalOrigin.ExtendedBolus);

        var result = DeliveryWithTemps([Bolus(12, 3)], [Carbs(12, 50)], [extended]);

        result.IcRatio.Should().Be(10.0, "50 g over 3 U immediate plus (2.0 - 1.0) U/h for 2 h = 2 U above the schedule");
        result.UnpairedCarbs.Should().Be(0);
        result.MealBoluses.Should().Be(1, "the extended part is no bolus event");
        result.ManualBolusCount.Should().Be(1);
        result.ManualBolus.Should().Be(5.0, "the extended bolus insulin already counts in the totals");
        result.TotalBolus.Should().Be(5.0);
    }

    [Fact]
    public void AnExtendedBolusTempBasalWithNoImmediateBolus_StillPairsTheMeal()
    {
        var extended = Temp(12, 14, 2.0, 1.0, TempBasalOrigin.ExtendedBolus);

        var result = DeliveryWithTemps([], [Carbs(12, 50)], [extended]);

        result.IcRatio.Should().Be(25.0, "50 g over the 2 U above the schedule");
        result.UnpairedCarbs.Should().Be(0);
        result.MealBoluses.Should().Be(0);
        result.ManualBolusCount.Should().Be(0);
    }

    [Fact]
    public void AnExtendedBolusTempBasalCutIntoPieces_PairsEveryPieceWithTheMealItBeganAt()
    {
        var extended = Temp(12, 15, 2.0, 1.0, TempBasalOrigin.ExtendedBolus);
        var first = Temp(13, 13.5, 1.0, 1.0, TempBasalOrigin.Algorithm);
        var second = Temp(13.5, 14, 1.0, 1.0, TempBasalOrigin.Algorithm);
        first.Device = second.Device = "loop";

        var result = DeliveryWithTemps([], [Carbs(12, 50)], [extended, first, second]);

        result.IcRatio.Should().Be(25.0, "the loop's two records take 13:00 to 14:00, leaving 1 U above the schedule either side");
    }

    [Fact]
    public void AnExtendedBolusTempBasalWithNoScheduleInForce_PairsNothing()
    {
        var extended = Temp(12, 14, 2.0, null, TempBasalOrigin.ExtendedBolus);

        DeliveryWithTemps([], [Carbs(12, 50)], [extended]).IcRatio.Should().BeNull();
        DeliveryWithTemps([], [Carbs(12, 50)], [extended]).UnpairedCarbs.Should().Be(50);
        DeliveryWithTemps([Bolus(12, 3)], [Carbs(12, 50)], [extended]).IcRatio.Should().Be(16.7, "50 g over the immediate 3 U alone");
    }

    [Fact]
    public void AnAlgorithmTempBasalNearAMeal_PairsNothing()
    {
        var algorithm = Temp(12, 14, 2.0, 1.0, TempBasalOrigin.Algorithm);

        var result = DeliveryWithTemps([], [Carbs(12, 50)], [algorithm]);

        result.IcRatio.Should().BeNull();
        result.UnpairedCarbs.Should().Be(50);
    }

    [Fact]
    public void AnAlgorithmBolusAtAMealCoveredOnlyByAnExtendedBolus_AddsToItsUnits()
    {
        var extended = Temp(12, 14, 2.0, 1.0, TempBasalOrigin.ExtendedBolus);

        var result = DeliveryWithTemps([], [Carbs(12, 50)], [extended], [Bolus(12 + 10 / 60.0, 0.5, automatic: true)]);

        result.IcRatio.Should().Be(20.0, "50 g over 2 U above the schedule plus the 0.5 U the loop gave at the meal");
    }

    [Fact]
    public void AnExtendedBolusThatBeganBeforeTheWindow_PairsNoMealInIt()
    {
        var dinnerExtended = Temp(-0.25, 2.75, 2.0, 1.0, TempBasalOrigin.ExtendedBolus);

        var result = DeliveryWithTemps([], [Carbs(0.5, 20)], [dinnerExtended]);

        result.IcRatio.Should().BeNull("the 23:45 extended bolus belongs to a 23:40 dinner the window does not hold, not to the 00:30 snack");
        result.UnpairedCarbs.Should().Be(20);
    }

    [Fact]
    public void AnExtendedBolusThatBeginsAtTheStartOfTheWindow_PairsAMealThen()
    {
        var extended = Temp(0, 2, 2.0, 1.0, TempBasalOrigin.ExtendedBolus);

        DeliveryWithTemps([], [Carbs(0, 30)], [extended]).IcRatio.Should().Be(15.0, "30 g over the 2 U above the schedule");
    }

    [Fact]
    public void TheTreatmentSummaryRatio_EqualsTheDeliveryRatioForAnExtendedBolusMeal()
    {
        var extended = Temp(12, 14, 2.0, 1.0, TempBasalOrigin.ExtendedBolus);
        var carbs = new[] { Carbs(12, 50) };
        var until = new DateTimeOffset(DayEnd).ToUnixTimeMilliseconds();

        var summary = _statisticsService.CalculateTreatmentSummary(
            [], carbs, deliveredTempBasals: StatisticsService.DeliveredTempBasalsWithin([extended], PumpSuspensions.None, DayStart, until));

        summary.CarbToInsulinRatio.Should().Be(DeliveryWithTemps([], carbs, [extended]).IcRatio).And.Be(25.0);
    }
}
