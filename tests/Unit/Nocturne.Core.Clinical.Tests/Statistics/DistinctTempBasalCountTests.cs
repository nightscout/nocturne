using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>Every figure that counts temp basals counts one once, in however many pieces and from however many devices.</summary>
public class DistinctTempBasalCountTests
{
    private static readonly DateTime Start = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = Start.AddDays(1);
    private static readonly StatisticsService Service = new(TimeProvider.System);

    private static TempBasal Temp(
        string device, double fromMinute, double toMinute, double rate = 2.0,
        TempBasalOrigin origin = TempBasalOrigin.Algorithm, double? scheduled = 1.0) => new()
        {
            Id = Guid.NewGuid(),
            StartTimestamp = Start.AddMinutes(fromMinute),
            EndTimestamp = Start.AddMinutes(toMinute),
            Rate = rate,
            ScheduledRate = scheduled,
            Origin = origin,
            Device = device,
        };

    /// <summary>Three records of "loop", so that its records win over those of any other device.</summary>
    private static TempBasal[] Later() => [Temp("loop", 600, 630), Temp("loop", 700, 730), Temp("loop", 800, 830)];

    private static InsulinDeliveryStatistics Delivery(params TempBasal[] temps) =>
        Service.CalculateInsulinDeliveryStatistics([], [], temps, PumpSuspensions.None, [], Start, End, End.ToMills());

    private static BasalAnalysisResponse Analysis(params TempBasal[] temps) =>
        Service.CalculateBasalAnalysis(temps, PumpSuspensions.None, Start, End, End.ToMills());

    private static List<int> HourlyCounts(params TempBasal[] temps) =>
        [.. Service.CalculateHourlyInsulinDelivery(
            temps, PumpSuspensions.None, [], [], Start, End, End.ToMills(), TimeZoneInfo.Utc).Hours.Select(h => h.Count)];

    private static void ShouldCount(TempBasal[] temps, int expected)
    {
        var delivery = Delivery(temps);
        var analysis = Analysis(temps);

        delivery.BasalCount.Should().Be(expected);
        delivery.InsulinEventCount.Should().Be(expected);
        analysis.Stats.Count.Should().Be(expected);
        analysis.TempBasalInfo.Total.Should().Be(expected);
        analysis.TempBasalInfo.PerDay.Should().Be(expected);
        analysis.TempBasalInfo.HighTemps.Should().Be(expected);
        HourlyCounts(temps).Sum().Should().Be(expected);
    }

    [Fact]
    public void ATempThatAnotherDevicesTempCutsInTwo_CountsOnce()
    {
        TempBasal[] temps = [Temp("other", 0, 180), Temp("loop", 60, 70), .. Later()];

        StatisticsService.DeliveredWithin(temps, PumpSuspensions.None, Start, End.ToMills()).Should().HaveCount(6);
        ShouldCount(temps, 5);
        HourlyCounts(temps).Take(2).Should().Equal(1, 1);
    }

    [Theory]
    [InlineData(0, 6)]
    [InlineData(6, 6)]
    [InlineData(-6, 0)]
    public void ATempThatTwoDevicesReport_CountsOnce(int copyStartsLater, int copyEndsLater)
    {
        TempBasal[] temps =
            [Temp("loop", 30, 60), Temp("copy", 30 + copyStartsLater, 60 + copyEndsLater), .. Later()];

        StatisticsService.DeliveredWithin(temps, PumpSuspensions.None, Start, End.ToMills()).Should().HaveCount(5);
        ShouldCount(temps, 4);
    }

    [Theory]
    [InlineData(10, 4)]
    [InlineData(11, 5)]
    public void ATempOfAnotherDevice_IsACopyWithinTheSkewOnly(int startsLater, int expected) =>
        ShouldCount([Temp("loop", 30, 45), Temp("other", 30 + startsLater, 90), .. Later()], expected);

    [Fact]
    public void TwoTempsOfOneDevice_CountTwice_AlsoWhenEachIsCopied() =>
        ShouldCount(
            [Temp("loop", 30, 35), Temp("copy", 31, 35), Temp("loop", 35, 60), Temp("copy", 36, 66), .. Later()], 5);

    [Fact]
    public void ASecondTempOfTheCopyingDevice_IsNoCopyOfTheSameTemp() =>
        ShouldCount([Temp("loop", 30, 33), Temp("copy", 31, 35), Temp("copy", 35, 60), .. Later()], 5);

    [Fact]
    public void AnExtendedBolusThatIsCutAndCopied_IsOneEventAndNoBasal()
    {
        static TempBasal Extended(string device, int from, int to) =>
            Temp(device, from, to, 3.0, TempBasalOrigin.ExtendedBolus);
        TempBasal[] temps = [Extended("other", 0, 180), Extended("copy", 2, 186), Temp("loop", 60, 70), .. Later()];

        var delivery = Delivery(temps);

        delivery.BasalCount.Should().Be(4);
        delivery.InsulinEventCount.Should().Be(5);
    }

    [Fact]
    public void AnExtendedBolusBesideATempOfAnotherDevice_IsNoCopyOfIt()
    {
        var delivery = Delivery(
            [Temp("loop", 30, 60), Temp("other", 32, 90, 3.0, TempBasalOrigin.ExtendedBolus), .. Later()]);

        delivery.BasalCount.Should().Be(4);
        delivery.InsulinEventCount.Should().Be(5);
    }

    [Fact]
    public void AnExtendedBolusWithNoSchedule_CountsAsBasalOnce()
    {
        var delivery = Delivery(
            [Temp("other", 0, 180, 3.0, TempBasalOrigin.ExtendedBolus, scheduled: null), Temp("loop", 60, 70), .. Later()]);

        delivery.BasalCount.Should().Be(5);
        delivery.InsulinEventCount.Should().Be(5);
    }

    [Fact]
    public void AStretchOfScheduleBesideATempOfAnotherDevice_CountsApart()
    {
        TempBasal[] temps =
            [Temp("loop", 30, 60), Temp("pump", 25, 90, 1.0, TempBasalOrigin.Scheduled), .. Later()];

        Delivery(temps).BasalCount.Should().Be(5);
        Analysis(temps).TempBasalInfo.Total.Should().Be(4);
        Analysis(temps).Stats.Count.Should().Be(5);
    }

    /// <summary>The second device has no schedule to work a rate out from.</summary>
    [Theory]
    [InlineData(0.0, -100.0, null, 1)]
    [InlineData(0.0, -120.0, null, 1)]
    [InlineData(0.0, null, -100.0, 1)]
    [InlineData(0.0, -99.0, null, 2)]
    [InlineData(0.0, 50.0, null, 2)]
    [InlineData(0.0, null, -50.0, 2)]
    [InlineData(0.0, null, null, 2)]
    [InlineData(0.5, -100.0, null, 2)]
    [InlineData(0.5, -50.0, null, 1)]
    public void ATempThatASecondDeviceReportsByPercentAlone_IsACopyWhenBothGaveNothingOrBothMayHaveGivenSome(
        double rate, double? percent, double? reportedPercent, int expected)
    {
        var copy = Temp("copy", 31, 61);
        (copy.Rate, copy.ScheduledRate, copy.Percent, copy.ReportedPercent) = (null, null, percent, reportedPercent);
        TempBasal[] temps = [Temp("loop", 30, 60, rate), copy];

        new DistinctTempBasals(temps).Of(temps).Should().HaveCount(expected);
    }

    /// <summary>
    /// As a temp of unknown rate, the copy of the zero temp would pair with the next temp of the first device, and leave
    /// that one's own copy to count as a temp of its own.
    /// </summary>
    [Fact]
    public void AZeroTempReportedByPercentAlone_DoesNotTakeThePlaceOfACopyOfTheNextTemp()
    {
        var copy = Temp("copy", 31, 36);
        (copy.Rate, copy.ScheduledRate, copy.Percent) = (null, null, -100);

        var info = Analysis([Temp("loop", 30, 36, 0), copy, Temp("loop", 36, 60), Temp("third", 42, 66), .. Later()]).TempBasalInfo;

        (info.ZeroTemps, info.HighTemps).Should().Be((1, 4));
    }

    [Fact]
    public void ACutZeroTemp_AndASuspensionThatStartsBesideATemp_CountOnceEach()
    {
        TempBasal[] temps =
        [
            Temp("other", 0, 180, rate: 0), Temp("loop", 60, 70), Temp("other", 200, 230, rate: 0.5),
            Temp("loop", 300, 305), Temp("pump", 303, 330, 0, TempBasalOrigin.Suspended), .. Later(),
        ];

        var info = Analysis(temps).TempBasalInfo;

        info.ZeroTemps.Should().Be(2);
        info.LowTemps.Should().Be(1);
        info.HighTemps.Should().Be(5);
        info.Total.Should().Be(8);
    }

    [Fact]
    public void TheScheduleReadIntoAGap_IsNoCopyOfARecord()
    {
        TempBasal[] temps =
        [
            Temp("pump", 30, 35, 1.0, TempBasalOrigin.Scheduled),
            Temp(StatisticsService.ScheduledBasalFillDevice, 35, 60, 1.0, TempBasalOrigin.Scheduled),
            .. Later(),
        ];

        Delivery(temps).BasalCount.Should().Be(4);
        Analysis(temps).Stats.Count.Should().Be(5);
    }

    [Fact]
    public void TheHourlyCounts_HoldAnInjection_AndNoTempOfUnknownRate()
    {
        var unknown = Temp("pump", 120, 150);
        unknown.Rate = null;
        var injection = new BasalInjection { Id = Guid.NewGuid(), Timestamp = Start.AddMinutes(185), Units = 10 };

        var hours = Service.CalculateHourlyInsulinDelivery(
            [Temp("pump", 180, 200, 1.0, TempBasalOrigin.Scheduled), unknown], PumpSuspensions.None, [], [],
            Start, End, End.ToMills(), TimeZoneInfo.Utc, basalInjections: [injection]).Hours;

        hours[2].Count.Should().Be(0);
        hours[3].Count.Should().Be(2);
    }

    [Fact]
    public void TheNextTempsOfADevice_WhoseCopyIsWhollyCovered_CountApart() =>
        ShouldCount([Temp("loop", 30, 35), Temp("copy", 30, 35), Temp("copy", 35, 40), Temp("copy", 40, 45), .. Later()], 6);

    [Theory]
    [InlineData(45)]
    [InlineData(46)]
    public void ATempOnlyTheCopyingDeviceHolds_TakesNoPlaceOfTheNextOne(int lastCopyEnds) =>
        ShouldCount(
            [Temp("loop", 30, 35), Temp("copy", 30, 35), Temp("copy", 35, 40), Temp("loop", 40, 45), Temp("copy", 40, lastCopyEnds), .. Later()], 6);

    [Fact]
    public void TempsOfThreeDevices_AreNotChainedPastTheSkew() =>
        ShouldCount([Temp("loop", 30, 33), Temp("second", 38, 45), Temp("third", 46, 60), .. Later()], 5);

    [Fact]
    public void AZeroTempAfterACoveredCopy_IsStillReported()
    {
        var info = Analysis(
            [Temp("loop", 30, 35), Temp("copy", 30, 35), Temp("copy", 35, 65, rate: 0), .. Later()]).TempBasalInfo;

        info.Total.Should().Be(5);
        info.ZeroTemps.Should().Be(1);
    }

    [Fact]
    public void AZeroTempThatAnotherDeviceReportsAsSuspended_CountsOnce() =>
        Analysis([Temp("loop", 30, 60, rate: 0), Temp("pump", 30, 66, 0, TempBasalOrigin.Suspended), .. Later()])
            .TempBasalInfo.ZeroTemps.Should().Be(1);

    [Fact]
    public void ACancelBeforeAZeroTemp_TakesNoPlaceOfItsCopy() =>
        Analysis([Temp("loop", 30, 30, rate: 0), Temp("loop", 32, 60, rate: 0), Temp("copy", 31, 66, rate: 0), .. Later()])
            .TempBasalInfo.ZeroTemps.Should().Be(1);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATempThatOneDeviceStoredTwice_AndAnotherCopied_CountsOnceInAnyOrder(bool reversed)
    {
        TempBasal[] twice = [Temp("loop", 30, 60), Temp("loop", 30, 60)];
        (twice[0].Id, twice[1].Id) = (new Guid(1, 0, 0, new byte[8]), new Guid(2, 0, 0, new byte[8]));

        ShouldCount([.. reversed ? twice.Reverse() : twice, Temp("copy", 30, 66), .. Later()], 4);
    }

    [Fact]
    public void ATempWhoseLongerCopyHasNoSchedule_IsStillClassified() =>
        Analysis([Temp("loop", 30, 36), Temp("copy", 30, 66, scheduled: null), .. Later()])
            .TempBasalInfo.HighTemps.Should().Be(4);

    [Theory]
    [InlineData(24)]
    [InlineData(36)]
    public void CopiesThatDiffer_AreClassifiedByTheOneThatDeliveredLongest(int copyStart)
    {
        var info = Analysis([Temp("loop", 30, 60), Temp("copy", copyStart, copyStart + 30, rate: 0.5), .. Later()]).TempBasalInfo;

        (info.Total, info.HighTemps, info.LowTemps).Should().Be((4, 4, 0));
    }

    [Theory]
    [InlineData(null, 1.0)]
    [InlineData(1.0, null)]
    public void AnExtendedBolusWithAScheduleOnOneDeviceOnly_IsOneEventAndNoBasal(double? loop, double? copy)
    {
        var delivery = Delivery(
            [
                Temp("loop", 30, 60, 3.0, TempBasalOrigin.ExtendedBolus, loop),
                Temp("copy", 32, 66, 3.0, TempBasalOrigin.ExtendedBolus, copy), .. Later(),
            ]);

        delivery.BasalCount.Should().Be(3);
        delivery.InsulinEventCount.Should().Be(4);
    }
}
