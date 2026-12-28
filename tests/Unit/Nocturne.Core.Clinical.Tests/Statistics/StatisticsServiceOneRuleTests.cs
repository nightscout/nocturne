using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.Statistics.WindowEnd;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>
/// Pins the three rules nightscout/nocturne#1100 found written twice in
/// <see cref="StatisticsService"/>: hour-of-day slicing, the day count, and the glucose ceiling.
/// Each test feeds one dataset to both call sites and asserts they agree.
/// </summary>
public class StatisticsServiceOneRuleTests
{
    private readonly StatisticsService _sut = new(TimeProvider.System);

    private static readonly TimeZoneInfo Kathmandu = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kathmandu");
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    [Fact]
    public void HourOfDay_BasalAnalysisAndHourlyDelivery_SliceOnTheSameLocalHourBoundary()
    {
        // Kathmandu is UTC+5:45: 00:05-00:25 UTC is 05:50-06:10 local, which crosses the local
        // 06:00 boundary but no UTC hour boundary.
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1);
        var tempBasals = new[]
        {
            TempBasalAt(3.0, start.AddMinutes(5), start.AddMinutes(25)),
        };

        var analysis = _sut.CalculateBasalAnalysis(tempBasals, PumpSuspensions.None, start, end, Mills(end), Kathmandu);
        var delivery = _sut.CalculateHourlyInsulinDelivery(tempBasals, PumpSuspensions.None, [], [], start, end, Mills(end), Kathmandu);

        analysis.HourlyPercentiles[5].Count.Should().Be(1);
        analysis.HourlyPercentiles[6].Count.Should().Be(1);
        delivery.Hours[5].Basal.Should().Be(0.5);
        delivery.Hours[6].Basal.Should().Be(0.5);
        for (var hour = 0; hour < 24; hour++)
        {
            (analysis.HourlyPercentiles[hour].Count > 0)
                .Should().Be(delivery.Hours[hour].Basal > 0, $"hour {hour} is sliced by one rule");
        }
    }

    [Fact]
    public void BasalAnalysis_AvgRate_WeightsEachRateByTheTimeItRan()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1);
        var tempBasals = new List<TempBasal> { TempBasalAt(1.0, start, start.AddHours(2)) };
        for (var i = 0; i < 4; i++)
            tempBasals.Add(TempBasalAt(0, start.AddHours(3).AddMinutes(10 * i), start.AddHours(3).AddMinutes(10 * i + 5)));

        var analysis = _sut.CalculateBasalAnalysis(tempBasals, PumpSuspensions.None, start, end, Mills(end));

        analysis.Stats.AvgRate.Should().Be(0.86);
        analysis.Stats.MinRate.Should().Be(0);
        analysis.Stats.MaxRate.Should().Be(1.0);
    }

    [Theory]
    [InlineData(1, 1.5)]
    [InlineData(59, 1.5)]
    [InlineData(70, 15.4)]
    public void BasalAnalysis_MaxRate_LeavesOutARecordShorterThanAMinute_AndCountsItsInsulin(int seconds, double expected)
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1);
        var at = start.AddHours(3);
        var tempBasals = new[]
        {
            TempBasalAt(1.5, start, start.AddHours(2)),
            TempBasalAt(0.3 * 3600 / seconds, at, at.AddSeconds(seconds)),
        };

        var stats = _sut.CalculateBasalAnalysis(tempBasals, PumpSuspensions.None, start, end, Mills(end)).Stats;

        stats.MaxRate.Should().BeApproximately(expected, 0.05);
        stats.TotalDelivered.Should().Be(3.3);
    }

    [Fact]
    public void BasalAnalysis_MaxRate_OfALongerRecordThatIsCutShort_IsItsRate()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1);
        var tempBasals = new[]
        {
            TempBasalAt(4.0, start, start.AddMinutes(30)),
            TempBasalAt(1.0, start.AddSeconds(20), start.AddMinutes(30)),
        };

        _sut.CalculateBasalAnalysis(tempBasals, PumpSuspensions.None, start, end, Mills(end)).Stats.MaxRate.Should().Be(4.0);
    }

    [Fact]
    public void BasalAnalysis_MaxRate_CountsTheScheduleReadIntoAShortGap()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1);
        var fill = TempBasalAt(2.0, start.AddHours(1), start.AddHours(1).AddSeconds(40));
        (fill.Device, fill.Origin) = (StatisticsService.ScheduledBasalFillDevice, TempBasalOrigin.Scheduled);

        _sut.CalculateBasalAnalysis(
                [TempBasalAt(0.5, start, start.AddHours(1)), fill], PumpSuspensions.None, start, end, Mills(end))
            .Stats.MaxRate.Should().Be(2.0);
    }

    [Fact]
    public void BasalAnalysis_MaxRate_WithNoOtherRate_IsTheMomentaryOne()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1);

        _sut.CalculateBasalAnalysis(
                [TempBasalAt(360, start, start.AddSeconds(3))], PumpSuspensions.None, start, end, Mills(end))
            .Stats.MaxRate.Should().Be(360);
    }

    [Fact]
    public void BasalAnalysis_AvgRate_WeightsAClippedSegmentByItsClippedDuration()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1);
        var tempBasals = new[]
        {
            TempBasalAt(1.0, start, start.AddHours(2)),
            TempBasalAt(3.0, start.AddMinutes(30), start.AddMinutes(36)),
        };

        var analysis = _sut.CalculateBasalAnalysis(tempBasals, PumpSuspensions.None, start, end, Mills(end));

        analysis.Stats.AvgRate.Should().Be(1.33);
    }

    [Fact]
    public void BasalAnalysis_AvgRate_WeightsARunningSegmentByTimeUpToTheWindowEnd()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1);
        var tempBasals = new[]
        {
            TempBasalAt(1.0, start, start.AddHours(1)),
            new TempBasal { StartTimestamp = end.AddHours(-2), EndTimestamp = null, Rate = 2.0, Origin = TempBasalOrigin.Algorithm },
        };

        var analysis = _sut.CalculateBasalAnalysis(tempBasals, PumpSuspensions.None, start, end, Mills(end));

        analysis.Stats.AvgRate.Should().Be(1.67);
    }

    [Fact]
    public void BasalAnalysis_WithoutATimeZone_BucketsNoHourAndKeepsTheOtherFigures()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1);
        var tempBasals = new[] { TempBasalAt(1.5, start.AddHours(1), start.AddHours(2)) };

        var analysis = _sut.CalculateBasalAnalysis(tempBasals, PumpSuspensions.None, start, end, Mills(end), null);

        analysis.HourlyPercentiles.Should().BeEmpty();
        analysis.Stats.Count.Should().Be(1);
        analysis.Stats.AvgRate.Should().Be(1.5);
        analysis.Stats.TotalDelivered.Should().Be(1.5);
    }

    [Theory]
    [InlineData(7.4, 7)]
    [InlineData(7.6, 8)]
    [InlineData(0.2, 1)]
    public void WindowDays_IsOneRoundingOnEveryResponse(double windowDays, int expected)
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(windowDays);
        var tempBasals = new[] { TempBasalAt(1.0, start.AddHours(1), start.AddHours(2)) };
        var boluses = new[] { new Bolus { Insulin = 2.0, Timestamp = start.AddHours(3) } };

        var delivery = _sut.CalculateInsulinDeliveryStatistics(boluses, [], tempBasals, PumpSuspensions.None, [], start, end, Mills(end));
        var analysis = _sut.CalculateBasalAnalysis(tempBasals, PumpSuspensions.None, start, end, Mills(end));

        delivery.WindowDays.Should().Be(expected);
        analysis.WindowDays.Should().Be(expected);
        delivery.Tdd.Should().Be(Math.Round(3.0 / expected * 10) / 10);
    }

    [Fact]
    public void WindowDays_DoesNotGainADayFromTheEndBoundOrMillisecondJitter()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        StatisticsService.WindowDays(start, start.AddDays(7)).Should().Be(7);
        StatisticsService.WindowDays(start, start.AddDays(7).AddMilliseconds(-1)).Should().Be(7);
        StatisticsService.WindowDays(start.AddMilliseconds(-5), start.AddDays(7)).Should().Be(7);
    }

    [Fact]
    public void DaysWithData_CountsDaysHoldingInsulinOnBothResponses_NotTheWindow()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(7);
        var tempBasals = new[] { TempBasalAt(1.0, start.AddDays(1).AddHours(8), start.AddDays(1).AddHours(9)) };
        var boluses = new[] { new Bolus { Insulin = 2.0, Timestamp = start.AddDays(4).AddHours(12) } };

        var ratios = _sut.CalculateDailyBasalBolusRatios(boluses, [], tempBasals, PumpSuspensions.None, start, Mills(end), TimeZoneInfo.Utc);
        var hourly = _sut.CalculateHourlyInsulinDelivery(tempBasals, PumpSuspensions.None, boluses, [], start, end, Mills(end), TimeZoneInfo.Utc);
        var delivery = _sut.CalculateInsulinDeliveryStatistics(boluses, [], tempBasals, PumpSuspensions.None, [], start, end, Mills(end));

        ratios.DaysWithData.Should().Be(2);
        hourly.DaysWithData.Should().Be(2);
        delivery.WindowDays.Should().Be(7);
    }

    [Fact]
    public void DailyBasalBolusRatios_ATempAcrossLocalMidnight_CountsToEachDayByTheTimeItRanThere()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(3);
        var tempBasals = new[] { TempBasalAt(2.0, start.AddHours(17).AddMinutes(15), start.AddHours(19).AddMinutes(15)) };

        var ratios = _sut.CalculateDailyBasalBolusRatios([], [], tempBasals, PumpSuspensions.None, start, Mills(end), Kathmandu);

        ratios.DailyData.Select(d => (d.Date, d.Basal)).Should().Equal(("2024-01-01", 2.0), ("2024-01-02", 2.0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DailyBasalBolusRatios_AnExtendedBolusAcrossLocalMidnight_CountsWholeOnTheDayItStarts(bool automatic)
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var bolus = new Bolus
        {
            Insulin = 4, Timestamp = start.AddHours(17).AddMinutes(15), BolusType = Nocturne.Core.Models.V4.BolusType.Square, Duration = 240,
        };
        Bolus[] boluses = [bolus];

        var ratios = _sut.CalculateDailyBasalBolusRatios(
            automatic ? [] : boluses, automatic ? boluses : [], [], PumpSuspensions.None, start, Mills(start.AddDays(3)), Kathmandu);

        ratios.DailyData.Select(d => (d.Date, d.Bolus)).Should().Equal(("2024-01-01", 4.0));
    }

    [Fact]
    public void DailyBasalBolusRatios_APieceOverSeveralDays_CountsEachDayItsOwnHours()
    {
        var start = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var end = start.AddHours(60);
        var tempBasals = new[] { TempBasalAt(1.0, start, end) };

        var ratios = _sut.CalculateDailyBasalBolusRatios([], [], tempBasals, PumpSuspensions.None, start, Mills(end), TimeZoneInfo.Utc);

        ratios.DailyData.Select(d => (d.Date, d.Basal)).Should().Equal(("2024-01-01", 12.0), ("2024-01-02", 24.0), ("2024-01-03", 24.0));
    }

    [Fact]
    public void DailyBasalBolusRatios_OverTheAutumnClockChange_CountsEachLocalDayItsOwnLengthOfDelivery()
    {
        var start = new DateTime(2026, 10, 24, 22, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2026, 10, 26, 23, 0, 0, DateTimeKind.Utc);
        var tempBasals = new[] { TempBasalAt(1.0, start, end) };

        var ratios = _sut.CalculateDailyBasalBolusRatios([], [], tempBasals, PumpSuspensions.None, start, Mills(end), Berlin);

        ratios.DailyData.Select(d => (d.Date, d.Basal)).Should().Equal(("2026-10-25", 25.0), ("2026-10-26", 24.0));
    }

    [Fact]
    public void DailyBasalBolusRatios_OverTheSpringClockChange_CountsEachLocalDayItsOwnLengthOfDelivery()
    {
        var start = new DateTime(2026, 3, 28, 23, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2026, 3, 30, 22, 0, 0, DateTimeKind.Utc);
        var tempBasals = new[] { TempBasalAt(1.0, start, end) };

        var ratios = _sut.CalculateDailyBasalBolusRatios([], [], tempBasals, PumpSuspensions.None, start, Mills(end), Berlin);

        ratios.DailyData.Select(d => (d.Date, d.Basal)).Should().Equal(("2026-03-29", 23.0), ("2026-03-30", 24.0));
    }

    [Fact]
    public void DailyBasalBolusRatios_APieceThatStartsAtLocalMidnight_CountsToThatDay()
    {
        var start = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var tempBasals = new[] { TempBasalAt(1.0, start, start.AddHours(6)) };

        var ratios = _sut.CalculateDailyBasalBolusRatios([], [], tempBasals, PumpSuspensions.None, start, Mills(start.AddDays(1)), TimeZoneInfo.Utc);

        ratios.DailyData.Select(d => (d.Date, d.Basal)).Should().Equal(("2024-01-02", 6.0));
    }

    [Fact]
    public void DailyBasalBolusRatios_APieceThatEndsAtLocalMidnight_AddsNoEmptyDayAfterIt()
    {
        var start = new DateTime(2024, 1, 1, 18, 0, 0, DateTimeKind.Utc);
        var tempBasals = new[] { TempBasalAt(1.0, start, start.AddHours(6)) };

        var ratios = _sut.CalculateDailyBasalBolusRatios([], [], tempBasals, PumpSuspensions.None, start, Mills(start.AddDays(1)), TimeZoneInfo.Utc);

        ratios.DailyData.Select(d => (d.Date, d.Basal)).Should().Equal(("2024-01-01", 6.0));
    }

    [Fact]
    public void InsulinDelivery_CountsTheScheduleFillAsInsulinButNotAsDeliveryRecords()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1);
        var fill = TempBasalAt(1.0, start.AddHours(2), end);
        fill.Origin = TempBasalOrigin.Scheduled;
        fill.Device = StatisticsService.ScheduledBasalFillDevice;

        var temp = TempBasalAt(2.0, start, start.AddHours(2));
        temp.ScheduledRate = 1.0;

        var delivery = _sut.CalculateInsulinDeliveryStatistics(
            [], [], [temp, fill], PumpSuspensions.None, [], start, end, Mills(end));

        delivery.TotalBasal.Should().Be(26);
        delivery.ScheduledBasal.Should().Be(24, "the fill, and the temp's hours at its scheduled rate");
        delivery.AdditionalBasal.Should().Be(2);
        delivery.BasalCount.Should().Be(1);
        delivery.InsulinEventCount.Should().Be(1);
    }

    [Theory]
    [InlineData(599.9, true)]
    [InlineData(GlucoseConstants.MaxPlausibleMgdl, false)]
    [InlineData(999, false)]
    public void GlucoseCeiling_IsTheSharedConstant(double mgdl, bool admitted)
    {
        GlucoseStatistics.IsPlausibleReading(mgdl).Should().Be(admitted);
    }

    [Fact]
    public void GlucoseCeiling_DistributionAndBasicStats_ShareOneDenominator()
    {
        var mgdl = new[] { 100.0, 250.0, 599.0, 600.0, 800.0, 999.0 };
        var entries = mgdl.Select((value, i) => new SensorGlucose
        {
            Mgdl = value,
            Timestamp = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(5 * i),
        });

        var basic = _sut.CalculateBasicStats(mgdl);
        var distribution = _sut.CalculateGlucoseDistribution(entries).ToList();

        basic.Count.Should().Be(3);
        distribution.Sum(bin => bin.Count).Should().Be(basic.Count);
    }

    private static TempBasal TempBasalAt(double rate, DateTime startUtc, DateTime endUtc) => new()
    {
        StartTimestamp = startUtc,
        EndTimestamp = endUtc,
        Rate = rate,
        Origin = TempBasalOrigin.Algorithm,
    };
}
