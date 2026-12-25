using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>
/// An extended bolus the pump gives beside its basal: 1 U/h over a schedule of 0.8 U/h, from 10:00 to 12:00 unless a
/// test says otherwise.
/// </summary>
public class ExtendedBolusOverlayTests
{
    private static readonly DateTime Start = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly StatisticsService Service = new(TimeProvider.System);

    private static long Mills(double hour) => new DateTimeOffset(Start.AddHours(hour)).ToUnixTimeMilliseconds();

    private static TempBasal Bolus(double from = 10, double to = 12, string device = "pump", double? scheduled = 0.8) => new()
    {
        Id = Guid.NewGuid(),
        StartTimestamp = Start.AddHours(from),
        EndTimestamp = Start.AddHours(to),
        ExtendedBolusRate = 1,
        Rate = 1 + (scheduled ?? 0),
        ScheduledRate = scheduled,
        Origin = TempBasalOrigin.ExtendedBolus,
        OriginEvidence = TempBasalOriginEvidence.Reported,
        Device = device,
    };

    private static TempBasal Temp(
        double from, double? to, double? rate, TempBasalOrigin origin = TempBasalOrigin.Algorithm, string device = "pump") => new()
        {
            Id = Guid.NewGuid(),
            StartTimestamp = Start.AddHours(from),
            EndTimestamp = to is { } end ? Start.AddHours(end) : null,
            Rate = rate,
            ScheduledRate = 0.8,
            Origin = origin,
            Device = device,
        };

    private static List<TempBasal> Clip(params TempBasal[] temps) =>
        StatisticsService.ClipOverlappingTempBasals(temps, PumpSuspensions.None, Mills(24));

    private static IEnumerable<(double From, double To, double? Rate, double? Bolus)> Shape(IEnumerable<TempBasal> pieces) =>
        pieces.Select(p => (
            (p.StartMills - Mills(0)) / 3_600_000.0, (p.EndMills!.Value - Mills(0)) / 3_600_000.0,
            p.Rate is { } rate ? Math.Round((decimal)rate, 6) : (decimal?)null, p.ExtendedBolusRate))
            .Select(p => (p.Item1, p.Item2, (double?)p.Item3, p.ExtendedBolusRate));

    private static InsulinDeliveryStatistics Day(params TempBasal[] temps) => Service.CalculateInsulinDeliveryStatistics(
        [], [], temps, PumpSuspensions.None, [], Start, Start.AddDays(1), Mills(24));

    [Fact]
    public void TempBasalsAroundAndInsideItKeepTheirRatesAndItKeepsItsInsulin()
    {
        var pieces = Clip(Temp(9, 10.5, 2), Bolus(), Temp(11, 11.5, 0), Temp(11.75, 13, 1.2));

        Shape(pieces).Should().Equal(
            (9, 10, 2, null), (10, 10.5, 3, 1), (10.5, 11, 1.8, 1), (11, 11.5, 1, 1), (11.5, 11.75, 1.8, 1),
            (11.75, 12, 2.2, 1), (12, 13, 1.2, null));
        Shape(Clip([.. pieces])).Should().Equal(Shape(pieces), "the pieces are records again");
    }

    [Fact]
    public void AZeroTempUnderItLeavesTheWholeBolusABolus()
    {
        var stats = Day(Bolus(), Temp(10, 12, 0));

        stats.TotalBolus.Should().Be(2);
        stats.TotalBasal.Should().Be(0);
        stats.InsulinEventCount.Should().Be(1);
    }

    [Fact]
    public void ItIsOneEventHoweverManyPiecesItRunsIn()
    {
        var stats = Day(Bolus(), Temp(10.5, 11, 0), Temp(11.25, 11.5, 2));

        stats.TotalBolus.Should().Be(2);
        stats.TotalBasal.Should().Be(1.5);
        stats.InsulinEventCount.Should().Be(1);
    }

    [Fact]
    public void ASuspendedPumpGivesNoneOfIt()
    {
        Day(Bolus(), Temp(11, 12, 0, TempBasalOrigin.Suspended)).TotalBolus.Should().Be(1);
        StatisticsService.ClipOverlappingTempBasals(
                [Bolus()], PumpSuspensions.Of([new StateSpan { StartTimestamp = Start.AddHours(11), EndTimestamp = Start.AddHours(12), Category = StateSpanCategory.PumpMode, State = "Suspended" }]), Mills(24))
            .Where(p => p.ExtendedBolusRate is not null).Sum(p => p.EndMills - p.StartMills).Should().Be(3_600_000);
    }

    [Theory]
    [InlineData(0, "pump")]
    [InlineData(0.05, "relay")]
    [InlineData(-0.05, "relay")]
    public void OneAlsoReportedAsTheTempBasalThatDeliveredItCountsOnce(double skew, string device)
    {
        var stats = Day(Bolus(), Temp(10 + skew, 12 + skew, 1.8, TempBasalOrigin.ExtendedBolus, device));

        stats.TotalBolus.Should().Be(2);
        stats.TotalBasal.Should().Be(1.6);
        stats.InsulinEventCount.Should().Be(1);
    }

    [Fact]
    public void TheCopyOfAnotherSourceCountsOnceAndALaterBolusEndsTheEarlier()
    {
        Day(Bolus(), Bolus(10.05, 12.05, "relay")).TotalBolus.Should().Be(2);
        Day(Bolus(), Bolus(11, 13)).TotalBolus.Should().Be(3);
    }

    [Fact]
    public void ATempBasalOfUnknownRateDoesNotHideIt() =>
        Day(Bolus(), Temp(10, 12, null)).TotalBolus.Should().Be(2);

    [Fact]
    public void WithNoScheduleAllOfItIsBasal()
    {
        var stats = Day(Bolus(scheduled: null));

        stats.TotalBasal.Should().Be(2);
        stats.TotalBolus.Should().Be(0);
    }

    [Fact]
    public void NetInsulinReadsTheSameSplit()
    {
        var net = WrappedInsulin.Build([Bolus(), Temp(11, 12, 0)], [], Mills(24)).Over(Mills(0), Mills(24));

        net.ManualBolus.Should().BeApproximately(2, 1e-9);
        net.Total.Should().BeApproximately(2 - 0.8, 1e-9);
        net.AlgorithmTemp.Should().BeApproximately(-0.8, 1e-9, "the loop withheld the basal, and not the person");
        net.ManualTemp.Should().BeApproximately(0, 1e-9);
    }

    /// <summary>AAPS and Loop send a temp basal with no scheduled rate, so the profile's at each instant measures it.</summary>
    [Fact]
    public void ATempBasalUnderItIsMeasuredAgainstTheScheduleOfItsOwnTime()
    {
        var temp = Temp(11, 12, 1.5);
        temp.ScheduledRate = null;
        var pieces = Clip(Bolus(scheduled: 0.5), temp);
        var schedule = new ScheduledBasal(
            [new(Mills(0), Mills(11), 0.5, 0.5, "p"), new(Mills(11), Mills(24), 1.5, 1.5, "p")], []);

        pieces.Select(p => p.Rate - schedule.Under(p, p.StartMills)).Should().Equal(1, 1);
        Day(Bolus(scheduled: 0.5), temp).TotalBolus.Should().Be(2, "the bolus is known where the split of the basal is not");
    }

    [Fact]
    public void ALoopThatRanUnderItIsStillTheLoop()
    {
        var both = Clip(Bolus(), Temp(10, 12, 0.2)).Should().ContainSingle().Subject;

        (both.Origin, both.Beside!.Temp.Origin).Should().Be((TempBasalOrigin.ExtendedBolus, TempBasalOrigin.Algorithm));
    }

    /// <summary>Wrapped reads the scheduled rate off the records alone, and a loop's temp basal has none.</summary>
    [Theory]
    [InlineData(0.8, 2.0, 0.4)]
    [InlineData(null, 0.0, 2.4)]
    public void WrappedTellsTheBolusFromTheLoopsBasalWhereTheBolusKnowsASchedule(double? scheduled, double bolus, double loop)
    {
        var temp = Temp(10, 12, 0.2);
        temp.ScheduledRate = null;

        var insulin = WrappedInsulin.Build([Bolus(scheduled: scheduled), temp], [], Mills(24));

        insulin.Over(Mills(0), Mills(24)).ManualBolus.Should().BeApproximately(bolus, 1e-9);
        insulin.Pieces.Where(p => p.BasalOrigin == NetInsulinOrigin.AlgorithmTemp)
            .Sum(p => p.Basal!.Value * (p.End - p.Start) / 3_600_000.0).Should().BeApproximately(loop, 1e-9);
        Day(Bolus(scheduled: scheduled), temp).TotalBolus.Should().Be(bolus);
    }

    [Fact]
    public void ClippingTwiceKeepsABolusNoScheduleIsKnownFor()
    {
        var temp = Temp(10.5, 11, 0);
        temp.ScheduledRate = null;
        var pieces = Clip(Bolus(scheduled: null), temp);

        Shape(Clip([.. pieces])).Should().Equal(Shape(pieces));
        pieces.Sum(p => p.Rate * (p.EndMills - p.StartMills) / 3_600_000.0).Should().BeApproximately(2, 1e-9);
    }

    [Fact]
    public void ClippingTwiceKeepsTwoBolusesOfTwoSources()
    {
        var pieces = Clip(Bolus(), Bolus(11, 12, "relay"), Temp(10.9, 11.1, 0.5));

        Shape(Clip([.. pieces])).Should().Equal(Shape(pieces));
    }
}
