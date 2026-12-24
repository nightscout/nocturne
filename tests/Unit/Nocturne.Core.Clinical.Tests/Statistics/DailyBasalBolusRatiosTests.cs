using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

[Trait("Category", "Unit")]
public class DailyBasalBolusRatiosTests
{
    private static readonly DateTime Start = new(2026, 7, 6, 0, 0, 0, DateTimeKind.Utc);
    private static readonly StatisticsService Service = new(TimeProvider.System);

    private static Bolus Bolus(double atHours, double units) => new() { Timestamp = Start.AddHours(atHours), Insulin = units };

    private static CarbIntake Carbs(double atHours, double grams) => new() { Timestamp = Start.AddHours(atHours), Carbs = grams };

    private static DailyBasalBolusRatioResponse Ratios(
        Bolus[]? boluses = null, Bolus[]? algorithmBoluses = null, BasalInjection[]? doses = null, CarbIntake[]? carbs = null) =>
        Service.CalculateDailyBasalBolusRatios(
            boluses ?? [], algorithmBoluses ?? [], [], PumpSuspensions.None, Start, Start.AddDays(5).ToMills(), TimeZoneInfo.Utc, doses, carbs);

    [Fact]
    public void ADayWithCarbsAndNoInsulin_HasSharesOfZero_AndLowersNoAverage()
    {
        var ratios = Ratios(
            boluses: [Bolus(12, 6)], doses: [new BasalInjection { Timestamp = Start.AddHours(22), Units = 14 }], carbs: [Carbs(36, 45)]);

        ratios.DailyData.Select(d => (d.Total, d.BasalPercent, d.BolusPercent, d.Carbs)).Should().Equal((20, 70, 30, 0), (0, 0, 0, 45));
        (ratios.DaysWithData, ratios.AverageTdd, ratios.AverageBasalPercent, ratios.AverageBolusPercent).Should().Be((1, 20, 70, 30));
    }

    [Fact]
    public void WithNoInsulinAtAll_TheAverageSharesAreZero()
    {
        var ratios = Ratios(carbs: [Carbs(12, 45)]);

        (ratios.AverageTdd, ratios.AverageBasalPercent, ratios.AverageBolusPercent).Should().Be((0, 0, 0));
    }

    [Fact]
    public void ARecordOfNothing_MakesNoDay()
    {
        Ratios(boluses: [Bolus(12, 0)], algorithmBoluses: [Bolus(36, 0)], carbs: [Carbs(60, 0)]).DailyData.Should().BeEmpty();
    }

    [Fact]
    public void ADayWithMostOfItsInsulinAutomatic_IsADayWithInsulin()
    {
        var ratios = Ratios(boluses: [Bolus(12, 1)], algorithmBoluses: [Bolus(13, 5)]);

        (ratios.DaysWithData, ratios.AverageTdd).Should().Be((1, 6));
    }

    [Fact]
    public void AnInjectionAndAnExtendedBolusWithNoSchedule_AreDeliveriesOfBasal()
    {
        var extended = new TempBasal
        {
            StartTimestamp = Start.AddHours(1), EndTimestamp = Start.AddHours(3), Rate = 2.0, Origin = TempBasalOrigin.ExtendedBolus,
        };

        var delivery = Service.CalculateInsulinDeliveryStatistics(
            [], [], [extended], PumpSuspensions.None, [], Start, Start.AddDays(1), Start.AddDays(1).ToMills(),
            [new BasalInjection { Timestamp = Start.AddHours(22), Units = 20 }]);

        (delivery.TotalBasal, delivery.BasalInjectionInsulin, delivery.BasalInjectionCount, delivery.BasalCount).Should().Be((24, 20, 1, 2));
    }
}
