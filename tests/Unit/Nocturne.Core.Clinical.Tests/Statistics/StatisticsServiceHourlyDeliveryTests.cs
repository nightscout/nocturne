using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>
/// Tests for CalculateHourlyInsulinDelivery: duration-weighted hour-of-day
/// bucketing of pump-confirmed delivery in the user's timezone, averaged over
/// days that have data. Guards the nightscout/nocturne#509 regression where a
/// report window extending before the first record produced a phantom
/// multi-hundred-unit spike at the window-start hour.
/// </summary>
public class StatisticsServiceHourlyDeliveryTests
{
    private readonly StatisticsService _sut = new(TimeProvider.System);

    private static readonly DateTime StartDate = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime EndDate = new(2024, 1, 31, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FlatBasal_DistributesAcrossOverlappedHours()
    {
        // 1.2 U/hr from 10:00 to 13:00 on a single day
        var tempBasals = new[]
        {
            MakeTempBasal(rate: 1.2, startUtc: Utc(2024, 1, 1, 10, 0), endUtc: Utc(2024, 1, 1, 13, 0)),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            tempBasals, PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.DaysWithData.Should().Be(1);
        result.Hours[10].Basal.Should().Be(1.2);
        result.Hours[11].Basal.Should().Be(1.2);
        result.Hours[12].Basal.Should().Be(1.2);
        result.Hours[13].Basal.Should().Be(0);
        result.Hours[9].Basal.Should().Be(0);
    }

    [Fact]
    public void PartialHours_SplitOnHourBoundaries()
    {
        // 1.0 U/hr from 10:30 to 11:30 — half an hour in each bucket
        var tempBasals = new[]
        {
            MakeTempBasal(rate: 1.0, startUtc: Utc(2024, 1, 1, 10, 30), endUtc: Utc(2024, 1, 1, 11, 30)),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            tempBasals, PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.Hours[10].Basal.Should().Be(0.5);
        result.Hours[11].Basal.Should().Be(0.5);
    }

    [Fact]
    public void UserTimezone_BucketsByLocalHour()
    {
        // 1.0 U/hr from 00:00 to 01:00 UTC; at UTC-8 that's 16:00-17:00 local
        var tz = TimeZoneInfo.CreateCustomTimeZone("test-8", TimeSpan.FromHours(-8), "-8", "-8");
        var tempBasals = new[]
        {
            MakeTempBasal(rate: 1.0, startUtc: Utc(2024, 1, 1, 0, 0), endUtc: Utc(2024, 1, 1, 1, 0)),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            tempBasals, PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), tz);

        result.Hours[16].Basal.Should().Be(1.0);
        result.Hours[0].Basal.Should().Be(0);
    }

    [Fact]
    public void HalfHourOffsetTimezone_SplitsOnLocalHourBoundaries()
    {
        // 1.0 U/hr from 00:00 to 01:00 UTC; at UTC+9:30 that's 09:30-10:30 local
        var tz = TimeZoneInfo.CreateCustomTimeZone("test+930", TimeSpan.FromMinutes(9 * 60 + 30), "+9:30", "+9:30");
        var tempBasals = new[]
        {
            MakeTempBasal(rate: 1.0, startUtc: Utc(2024, 1, 1, 0, 0), endUtc: Utc(2024, 1, 1, 1, 0)),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            tempBasals, PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), tz);

        result.Hours[9].Basal.Should().Be(0.5);
        result.Hours[10].Basal.Should().Be(0.5);
    }

    [Fact]
    public void WindowExtendingBeforeFirstRecord_AveragesOverDataDaysOnly()
    {
        // nightscout/nocturne#509: 30-day window, but delivery data exists only
        // for the last two days (flat 0.3 U/hr). Every hour must average 0.3 —
        // no hour may absorb the empty weeks as phantom insulin.
        var tempBasals = new[]
        {
            MakeTempBasal(rate: 0.3, startUtc: Utc(2024, 1, 29, 0, 0), endUtc: Utc(2024, 1, 30, 0, 0), origin: TempBasalOrigin.Scheduled),
            MakeTempBasal(rate: 0.3, startUtc: Utc(2024, 1, 30, 0, 0), endUtc: Utc(2024, 1, 31, 0, 0), origin: TempBasalOrigin.Scheduled),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            tempBasals, PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.DaysWithData.Should().Be(2, "only two days have delivery data");
        foreach (var hour in result.Hours)
        {
            hour.Basal.Should().Be(0.3, $"hour {hour.Hour} must show the flat rate, not a gap artifact");
        }
    }

    [Fact]
    public void Origin_SplitsScheduledFromTempAdjustments()
    {
        var tempBasals = new[]
        {
            MakeTempBasal(rate: 0.5, startUtc: Utc(2024, 1, 1, 8, 0), endUtc: Utc(2024, 1, 1, 9, 0), origin: TempBasalOrigin.Scheduled),
            MakeTempBasal(rate: 1.5, startUtc: Utc(2024, 1, 1, 9, 0), endUtc: Utc(2024, 1, 1, 10, 0), origin: TempBasalOrigin.Algorithm),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            tempBasals, PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.Hours[8].ScheduledBasal.Should().Be(0.5);
        result.Hours[8].TempBasal.Should().Be(0);
        result.Hours[9].ScheduledBasal.Should().Be(0);
        result.Hours[9].TempBasal.Should().Be(1.5);
    }

    [Fact]
    public void Boluses_BucketByHour_AlgorithmBolusesAreAutomaticBolusNotBasal()
    {
        var boluses = new[] { MakeBolus(5.0, Utc(2024, 1, 1, 8, 15)) };
        var algorithmBoluses = new[] { MakeBolus(0.4, Utc(2024, 1, 1, 9, 5)) };

        var result = _sut.CalculateHourlyInsulinDelivery(
            [], PumpSuspensions.None, boluses, algorithmBoluses, StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.Hours[8].ManualBolus.Should().Be(5.0);
        result.Hours[8].AutomaticBolus.Should().Be(0);
        result.Hours[9].ManualBolus.Should().Be(0);
        result.Hours[9].AutomaticBolus.Should().Be(0.4);
        result.Hours[9].TempBasal.Should().Be(0);
        result.Hours[9].Basal.Should().Be(0);
        result.Hours[8].Total.Should().Be(5.0);
        result.Hours[9].Total.Should().Be(0.4);
    }

    [Fact]
    public void Averages_DivideByDistinctDataDays()
    {
        var boluses = new[]
        {
            MakeBolus(4.0, Utc(2024, 1, 1, 12, 0)),
            MakeBolus(2.0, Utc(2024, 1, 2, 12, 30)),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            [], PumpSuspensions.None, boluses, [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.DaysWithData.Should().Be(2);
        result.Hours[12].ManualBolus.Should().Be(3.0);
        result.Hours[12].Count.Should().Be(2);
    }

    [Fact]
    public void BasalAndBolusAverages_UseSeparateDayDenominators()
    {
        // Profile-derived scheduled segments tiling a whole month (the
        // no-TempBasal fallback) must not dilute boluses that exist on only
        // two days: each component averages over its own data days.
        var tempBasals = Enumerable.Range(0, 30)
            .Select(day => MakeTempBasal(
                rate: 0.5,
                startUtc: StartDate.AddDays(day),
                endUtc: StartDate.AddDays(day + 1),
                origin: TempBasalOrigin.Scheduled))
            .ToArray();
        var boluses = new[]
        {
            MakeBolus(4.0, Utc(2024, 1, 29, 12, 0)),
            MakeBolus(2.0, Utc(2024, 1, 30, 12, 0)),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            tempBasals, PumpSuspensions.None, boluses, [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.Hours[12].ScheduledBasal.Should().Be(0.5, "basal averages over its 30 covered days");
        result.Hours[12].ManualBolus.Should().Be(3.0, "boluses average over their own 2 data days");
        result.DaysWithData.Should().Be(30);
    }

    [Fact]
    public void NoData_ReturnsZeroedHours()
    {
        var result = _sut.CalculateHourlyInsulinDelivery(
            [], PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.Hours.Should().HaveCount(24);
        result.DaysWithData.Should().Be(0);
        result.Hours.Should().OnlyContain(h => Math.Abs(h.Total) < 1e-9);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExtendedBolus_IsSpreadOverTheHoursItWasGivenIn(bool automatic)
    {
        var square = MakeBolus(4.0, Utc(2024, 1, 1, 10, 30));
        square.BolusType = Nocturne.Core.Models.V4.BolusType.Square;
        square.Duration = 120;
        var dual = MakeBolus(5.0, Utc(2024, 1, 1, 18, 0));
        dual.BolusType = Nocturne.Core.Models.V4.BolusType.Dual;
        dual.ImmediateInsulin = 3.0;
        dual.Duration = 120;
        Bolus[] boluses = [square, dual];

        var result = _sut.CalculateHourlyInsulinDelivery(
            [], PumpSuspensions.None, automatic ? [] : boluses, automatic ? boluses : [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        double Bolus(int hour) => automatic ? result.Hours[hour].AutomaticBolus : result.Hours[hour].ManualBolus;
        Enumerable.Range(0, 24).Where(h => Bolus(h) > 0).Should().Equal(10, 11, 12, 18, 19);
        new[] { Bolus(10), Bolus(11), Bolus(12), Bolus(18), Bolus(19) }.Should().Equal(1.0, 2.0, 1.0, 4.0, 1.0);
        result.Hours.Where(h => h.Count > 0).Select(h => (h.Hour, h.Count)).Should().Equal((10, 1), (18, 1));
    }

    [Fact]
    public void ExtendedBolus_ThatCrossesMidnightOrTheWindowsEnd_CountsWholeOnTheDayItStarts()
    {
        var square = MakeBolus(4.0, EndDate.AddHours(-1));
        square.BolusType = Nocturne.Core.Models.V4.BolusType.Square;
        square.Duration = 240;

        var result = _sut.CalculateHourlyInsulinDelivery(
            [], PumpSuspensions.None, [square], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.Hours.Where(h => h.ManualBolus > 0).Select(h => (h.Hour, h.ManualBolus)).Should()
            .Equal((0, 1.0), (1, 1.0), (2, 1.0), (23, 1.0));
        result.DaysWithData.Should().Be(1);
        result.TotalDeliveryPeriods.DailyTotal.Should().Be(4.0);
    }

    [Fact]
    public void ExtendedBolus_OfUnknownLength_CountsWhereItStarts()
    {
        var square = MakeBolus(4.0, Utc(2024, 1, 1, 10, 30));
        square.BolusType = Nocturne.Core.Models.V4.BolusType.Square;

        var result = _sut.CalculateHourlyInsulinDelivery(
            [], PumpSuspensions.None, [square], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.Hours[10].ManualBolus.Should().Be(4.0);
    }

    [Fact]
    public void PeriodBlocks_OverADeliverySpanningMidnight_SumTheHourlyAveragesIntoTheirShares()
    {
        var tempBasals = new[]
        {
            MakeTempBasal(rate: 1.0, startUtc: Utc(2024, 1, 1, 22, 0), endUtc: Utc(2024, 1, 2, 4, 0), origin: TempBasalOrigin.Scheduled),
        };
        var boluses = new[]
        {
            MakeBolus(3.0, Utc(2024, 1, 2, 8, 0)),
            MakeBolus(2.0, Utc(2024, 1, 2, 14, 0)),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(tempBasals, PumpSuspensions.None, boluses, [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        var total = result.TotalDeliveryPeriods;
        total.Morning.Units.Should().Be(3.0);
        total.Afternoon.Units.Should().Be(2.0);
        total.EveningNight.Units.Should().Be(3.0, "6 U delivered over 22:00 to 04:00 across two basal days averages 3 U, and the block wraps midnight");
        total.DailyTotal.Should().Be(8.0);
        total.Morning.Percent.Should().Be(37.5);
        total.Afternoon.Percent.Should().Be(25.0);
        total.EveningNight.Percent.Should().Be(37.5);

        var basal = result.BasalPeriods;
        basal.Morning.Units.Should().Be(0);
        basal.Afternoon.Units.Should().Be(0);
        basal.EveningNight.Units.Should().Be(3.0);
        basal.DailyTotal.Should().Be(3.0);
        basal.EveningNight.Percent.Should().Be(100.0);
    }

    /// <summary>1 U/h on one day, and a bolus of 3 U on it and on each of the next two, for which no basal is known.</summary>
    [Fact]
    public void DaysWithNoKnownBasal_DoNotLowerTheAverageBasal()
    {
        var tempBasals = new[] { MakeTempBasal(rate: 1.0, startUtc: Utc(2024, 1, 1, 10, 0), endUtc: Utc(2024, 1, 1, 11, 0)) };
        Bolus[] boluses = [.. Enumerable.Range(1, 3).Select(day => new Bolus { Timestamp = Utc(2024, 1, day, 10, 0), Insulin = 3 })];

        var hour = _sut.CalculateHourlyInsulinDelivery(
            tempBasals, PumpSuspensions.None, boluses, [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc).Hours[10];

        (hour.Basal, hour.ManualBolus).Should().Be((1.0, 3.0));
    }

    [Fact]
    public void ATempOfUnknownRate_MakesNoDayOfKnownBasal()
    {
        var unknown = MakeTempBasal(rate: 0, startUtc: Utc(2024, 1, 2, 10, 0), endUtc: Utc(2024, 1, 2, 11, 0));
        unknown.Rate = null;
        var tempBasals = new[] { MakeTempBasal(rate: 1.0, startUtc: Utc(2024, 1, 1, 10, 0), endUtc: Utc(2024, 1, 1, 11, 0)), unknown };

        _sut.CalculateHourlyInsulinDelivery(
            tempBasals, PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc).Hours[10].Basal.Should().Be(1.0);
    }

    /// <summary>
    /// Two days at 1 U/h from 10:00 to 11:00, a temp adjustment, with 0.4 U of automatic boluses on each and 3 U by hand on
    /// the first. A third day has only a bolus of 0 U.
    /// </summary>
    [Fact]
    public void AnHour_IsAveragedOverTheDaysThatHaveInsulin()
    {
        TempBasal On(int day)
        {
            var temp = MakeTempBasal(rate: 1.0, startUtc: Utc(2024, 1, day, 10, 0), endUtc: Utc(2024, 1, day, 11, 0));
            temp.Origin = TempBasalOrigin.Algorithm;
            return temp;
        }
        Bolus Bolus(int day, double units) => new() { Timestamp = Utc(2024, 1, day, 10, 30), Insulin = units };

        var result = _sut.CalculateHourlyInsulinDelivery(
            [On(1), On(2)], PumpSuspensions.None, [Bolus(1, 3), Bolus(3, 0)], [Bolus(1, 0.4), Bolus(2, 0.4), Bolus(3, 0)],
            StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        var hour = result.Hours[10];
        (hour.TempBasal, hour.ManualBolus, hour.AutomaticBolus, hour.Total, hour.Count).Should().Be((1.0, 1.5, 0.4, 2.9, 5));
        (result.TotalDeliveryPeriods.DailyTotal, result.DaysWithData).Should().Be((2.9, 2));
    }

    [Fact]
    public void PeriodBlocks_SumTheUnroundedHourlyAverages()
    {
        var tempBasals = new[]
        {
            MakeTempBasal(rate: 0.004, startUtc: Utc(2024, 1, 1, 0, 0), endUtc: Utc(2024, 1, 2, 0, 0), origin: TempBasalOrigin.Scheduled),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(tempBasals, PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.Hours.Should().OnlyContain(h => h.Basal == 0, "each hour rounds to nothing on its own");
        result.BasalPeriods.Morning.Units.Should().Be(0.02);
        result.BasalPeriods.EveningNight.Units.Should().Be(0.05);
        result.BasalPeriods.DailyTotal.Should().Be(0.1);
        result.TotalDeliveryPeriods.DailyTotal.Should().Be(0.1);
    }

    [Fact]
    public void PeriodBlocks_WithNoDelivery_AreZeroWithNoShare()
    {
        var result = _sut.CalculateHourlyInsulinDelivery([], PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.TotalDeliveryPeriods.DailyTotal.Should().Be(0);
        result.TotalDeliveryPeriods.Morning.Percent.Should().Be(0);
        result.BasalPeriods.EveningNight.Percent.Should().Be(0);
    }

    [Fact]
    public void ProfileBasalRate_IsUnchangedByAZeroTempBasal()
    {
        var profile = new[] { new BasalSegment(Mills(Utc(2024, 1, 1, 0, 0)), Mills(Utc(2024, 1, 2, 0, 0)), 1.0, 1.0, "Default") };
        var tempBasals = new[]
        {
            MakeTempBasal(rate: 0, startUtc: Utc(2024, 1, 1, 10, 0), endUtc: Utc(2024, 1, 1, 12, 0)),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            tempBasals, PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc, profileBasalSegments: profile);

        result.Hours[10].Basal.Should().Be(0);
        result.Hours[10].ProfileBasalRate.Should().Be(1.0);
        result.Hours[11].ProfileBasalRate.Should().Be(1.0);
        result.Hours[12].ProfileBasalRate.Should().Be(1.0);
    }

    [Fact]
    public void ProfileBasalRate_AcrossAProfileChange_AveragesByTimeInEffect()
    {
        var profile = new[]
        {
            new BasalSegment(Mills(Utc(2024, 1, 1, 0, 0)), Mills(Utc(2024, 1, 4, 0, 0)), 0.8, 0.8, "Old"),
            new BasalSegment(Mills(Utc(2024, 1, 4, 0, 0)), Mills(Utc(2024, 1, 5, 0, 0)), 1.2, 1.2, "New"),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            [], PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc, profileBasalSegments: profile);

        result.Hours.Should().OnlyContain(h => h.ProfileBasalRate == 0.9, "three days at 0.8 and one at 1.2");
    }

    [Fact]
    public void ProfileBasalRate_FollowsTheScheduleWithinTheDayInTheUserTimezone()
    {
        var tz = TimeZoneInfo.CreateCustomTimeZone("test-8", TimeSpan.FromHours(-8), "-8", "-8");
        var profile = new[]
        {
            new BasalSegment(Mills(Utc(2024, 1, 1, 8, 0)), Mills(Utc(2024, 1, 1, 10, 0)), 2.0, 2.0, "Default"),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            [], PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), tz, profileBasalSegments: profile);

        result.Hours[0].ProfileBasalRate.Should().Be(2.0);
        result.Hours[1].ProfileBasalRate.Should().Be(2.0);
        result.Hours[2].ProfileBasalRate.Should().Be(0);
    }

    [Fact]
    public void ProfileBasalRate_WithoutAProfile_IsZero()
    {
        var result = _sut.CalculateHourlyInsulinDelivery([], PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.Hours.Should().OnlyContain(h => h.ProfileBasalRate == 0);
    }

    [Fact]
    public void ManualBolusesPerDay_CountsBolusesInTheLocalHourOverDaysWithBolusData()
    {
        // At UTC-8, 03:10 UTC is 19:10 local on the day before. Local days with a bolus: Jan 1, 2, 3.
        var tz = TimeZoneInfo.CreateCustomTimeZone("test-8", TimeSpan.FromHours(-8), "-8", "-8");
        var boluses = new[]
        {
            MakeBolus(1.0, Utc(2024, 1, 2, 3, 10)),
            MakeBolus(1.0, Utc(2024, 1, 2, 3, 40)),
            MakeBolus(1.0, Utc(2024, 1, 3, 3, 5)),
            MakeBolus(1.0, Utc(2024, 1, 3, 12, 0)),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            [], PumpSuspensions.None, boluses, [], StartDate, EndDate, Mills(EndDate), tz);

        result.Hours[19].ManualBolusesPerDay.Should().Be(1.0, "3 boluses over 3 local days");
        result.Hours[4].ManualBolusesPerDay.Should().Be(0.33, "1 bolus over 3 local days");
        result.Hours[3].ManualBolusesPerDay.Should().Be(0, "03:00 is the UTC hour, not the local one");
        result.Hours[12].ManualBolusesPerDay.Should().Be(0);
    }

    [Fact]
    public void ManualBolusesPerDay_DoesNotCountAlgorithmBoluses()
    {
        var boluses = new[] { MakeBolus(2.0, Utc(2024, 1, 1, 8, 15)) };
        var algorithmBoluses = new[]
        {
            MakeBolus(0.4, Utc(2024, 1, 1, 8, 20)),
            MakeBolus(0.4, Utc(2024, 1, 1, 8, 25)),
        };

        var result = _sut.CalculateHourlyInsulinDelivery(
            [], PumpSuspensions.None, boluses, algorithmBoluses, StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.Hours[8].ManualBolusesPerDay.Should().Be(1.0);
    }

    [Fact]
    public void ManualBolusesPerDay_NoBoluses_IsZeroInEveryHour()
    {
        var result = _sut.CalculateHourlyInsulinDelivery(
            [], PumpSuspensions.None, [], [], StartDate, EndDate, Mills(EndDate), TimeZoneInfo.Utc);

        result.Hours.Should().OnlyContain(h => h.ManualBolusesPerDay == 0);
    }

    private static long Mills(DateTime utc) => new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static DateTime Utc(int year, int month, int day, int hour, int minute) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    private static TempBasal MakeTempBasal(
        double rate,
        DateTime startUtc,
        DateTime endUtc,
        TempBasalOrigin origin = TempBasalOrigin.Algorithm)
    {
        return new TempBasal
        {
            StartTimestamp = startUtc,
            EndTimestamp = endUtc,
            Rate = rate,
            Origin = origin,
        };
    }

    private static Bolus MakeBolus(double insulin, DateTime timestampUtc)
    {
        return new Bolus
        {
            Insulin = insulin,
            Timestamp = timestampUtc,
        };
    }
}
