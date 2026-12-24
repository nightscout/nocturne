using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>
/// An AAPS <c>FAKE_EXTENDED</c> temp basal runs at the schedule plus the extended bolus, so only the part above the
/// schedule is bolus insulin. The day is one hour of schedule, two hours of extended bolus at 2.0 U/h over a
/// 1.0 U/h schedule, one hour of an algorithm temp at 1.5 U/h and two hours of a superbolus zero temp.
/// </summary>
public class ExtendedBolusTempBasalDeliveryTests
{
    private static readonly DateTime Start = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly long T0 = new DateTimeOffset(Start).ToUnixTimeMilliseconds();
    private const long Hour = 60 * 60 * 1000;

    private static TempBasal Temp(double from, double to, double rate, TempBasalOrigin origin, double? scheduled) => new()
    {
        StartTimestamp = Start.AddHours(from),
        EndTimestamp = Start.AddHours(to),
        Rate = rate,
        ScheduledRate = scheduled,
        Origin = origin,
        Device = "pump",
    };

    private static readonly StatisticsService Service = new(TimeProvider.System);

    private static readonly Bolus[] Meal = [new Bolus { Insulin = 3.0, Timestamp = Start.AddHours(10) }];

    private static TempBasal[] SampleDay() =>
    [
        Temp(0, 1, 1.0, TempBasalOrigin.Scheduled, null),
        Temp(1, 3, 2.0, TempBasalOrigin.ExtendedBolus, 1.0),
        Temp(3, 4, 1.5, TempBasalOrigin.Algorithm, 1.0),
        Temp(4, 6, 0, TempBasalOrigin.Superbolus, 1.0),
    ];

    private static InsulinDeliveryStatistics Day(params TempBasal[] temps) =>
        Service.CalculateInsulinDeliveryStatistics(
            Meal, [],
            temps,
            PumpSuspensions.Of([]),
            [],
            Start,
            Start.AddDays(1),
            T0 + 24 * Hour);

    [Fact]
    public void TheExtendedPartIsBolusAndTheScheduledPartStaysBasal()
    {
        var stats = Day(SampleDay());

        stats.TotalBasal.Should().Be(4.5);
        stats.ScheduledBasal.Should().Be(4.0);
        stats.AdditionalBasal.Should().Be(0.5);
        stats.TotalBolus.Should().Be(5.0);
        stats.ManualBolus.Should().Be(5.0);
        stats.TotalInsulin.Should().Be(9.5);
        stats.Tdd.Should().Be(9.5);
        stats.BasalCount.Should().Be(2);
        stats.ManualBolusCount.Should().Be(1);
        stats.InsulinEventCount.Should().Be(4);
        stats.BolusPercent.Should().Be(52.6);
    }

    [Fact]
    public void TheTilesTheDailyRatioAndTheHourlyChartAgreeOnTheSplit()
    {
        var tiles = Day(SampleDay());
        var daily = Service.CalculateDailyBasalBolusRatios(
            Meal, [], SampleDay(), PumpSuspensions.Of([]), Start, T0 + 24 * Hour, TimeZoneInfo.Utc).DailyData.Single();
        var hourly = Service.CalculateHourlyInsulinDelivery(
            SampleDay(), PumpSuspensions.Of([]), Meal, [], Start, Start.AddDays(1), T0 + 24 * Hour, TimeZoneInfo.Utc);

        daily.Basal.Should().Be(tiles.TotalBasal);
        daily.Bolus.Should().Be(tiles.TotalBolus);
        hourly.Hours.Sum(h => h.Basal).Should().BeApproximately(tiles.TotalBasal, 0.011);
        hourly.Hours.Sum(h => h.ManualBolus).Should().BeApproximately(tiles.TotalBolus, 0.011);
        hourly.BasalPeriods.DailyTotal.Should().Be(tiles.TotalBasal);
        hourly.Hours.Select(h => h.Count).Should().Equal(
            [1, 1, 0, 1, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
    }

    [Fact]
    public void TheExtendedPartIsCountedAsAnEventApartFromTheBolusesAndTheTemps()
    {
        var stats = Service.CalculateInsulinDeliveryStatistics(
            Meal, [new Bolus { Insulin = 0.5, Timestamp = Start.AddHours(11), Automatic = true }],
            SampleDay(), PumpSuspensions.Of([]), [], Start, Start.AddDays(1), T0 + 24 * Hour);

        stats.ManualBolusCount.Should().Be(1);
        stats.AutomaticBolusCount.Should().Be(1);
        stats.BasalCount.Should().Be(2);
        stats.InsulinEventCount.Should().Be(5);
        stats.AvgBolus.Should().Be(3.0);
    }

    [Fact]
    public void ThePerDayFiguresOverSeveralDaysIncludeTheExtendedPart()
    {
        var stats = Service.CalculateInsulinDeliveryStatistics(
            Meal, [new Bolus { Insulin = 1.0, Timestamp = Start.AddHours(11), Automatic = true }],
            SampleDay(), PumpSuspensions.Of([]), [], Start, Start.AddDays(2), T0 + 48 * Hour);

        stats.ManualBolusPerDay.Should().Be(2.5);
        stats.AutomaticBolusPerDay.Should().Be(0.5);
        stats.TotalBolusPerDay.Should().Be(3.0);
    }

    [Fact]
    public void AnExtendedBolusAcrossMidnightGivesEachDayItsShareOfTheBolus()
    {
        var daily = Service.CalculateDailyBasalBolusRatios(
            [], [], [Temp(22, 26, 2.0, TempBasalOrigin.ExtendedBolus, 1.0)],
            PumpSuspensions.Of([]), Start, T0 + 48 * Hour, TimeZoneInfo.Utc).DailyData;

        daily.Select(d => (d.Basal, d.Bolus)).Should().Equal((2.0, 2.0), (2.0, 2.0));
    }

    [Fact]
    public void AZeroRateSuperbolusMakesNoDayOfData() =>
        Service.CalculateDailyBasalBolusRatios(
            [], [], [Temp(4, 6, 0, TempBasalOrigin.Superbolus, 1.0)],
            PumpSuspensions.Of([]), Start, T0 + 24 * Hour, TimeZoneInfo.Utc).DailyData.Should().BeEmpty();

    [Fact]
    public void AnExtendedBolusIsNoTempBasalInTheBasalAnalysis()
    {
        var info = Service.CalculateBasalAnalysis(
            SampleDay(), PumpSuspensions.Of([]), Start, Start.AddDays(1), T0 + 24 * Hour).TempBasalInfo;

        info.Total.Should().Be(2);
        info.HighTemps.Should().Be(1);
        info.ZeroTemps.Should().Be(1);
    }

    [Fact]
    public void TheSameRowsReadAsAlgorithmBasalWouldPutTheExtendedPartInBasal()
    {
        var stats = Day(
            Temp(0, 1, 1.0, TempBasalOrigin.Scheduled, null),
            Temp(1, 3, 2.0, TempBasalOrigin.Algorithm, 1.0),
            Temp(3, 4, 1.5, TempBasalOrigin.Algorithm, 1.0));

        stats.TotalBasal.Should().Be(6.5);
        stats.AdditionalBasal.Should().Be(2.5);
        stats.TotalBolus.Should().Be(3.0);
        stats.TotalInsulin.Should().Be(9.5);
    }

    [Fact]
    public void AnExtendedBolusWithNoScheduleInForceHasNoSplitAndStaysInBasal()
    {
        var stats = Day(Temp(1, 3, 2.0, TempBasalOrigin.ExtendedBolus, null));

        stats.TotalBasal.Should().Be(4.0);
        stats.TotalBolus.Should().Be(3.0);
        stats.ScheduledBasal.Should().BeNull();
    }

    [Fact]
    public void AnExtendedBolusWithNoSchedule_IsADeliveryOfBasalBesideAnInjection()
    {
        var delivery = Service.CalculateInsulinDeliveryStatistics(
            [], [], [Temp(1, 3, 2.0, TempBasalOrigin.ExtendedBolus, null)], PumpSuspensions.None, [], Start, Start.AddDays(1), T0 + 24 * Hour,
            [new BasalInjection { Timestamp = Start.AddHours(22), Units = 20 }]);

        (delivery.TotalBasal, delivery.BasalInjectionInsulin, delivery.BasalInjectionCount, delivery.BasalCount).Should().Be((24, 20, 1, 2));
    }
}
