using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Core.Clinical.Tests.Treatments;

[Trait("Category", "Unit")]
public class ExtendedBolusCopiesTests
{
    private const double Schedule = 0.8;
    private static readonly DateTime Start = new(2026, 3, 10, 10, 0, 0, DateTimeKind.Utc);
    private static readonly long StartMills = new DateTimeOffset(Start).ToUnixTimeMilliseconds();

    /// <summary>What AAPS stores: no source, no scheduled rate, and the bolus on top of the schedule.</summary>
    private static TempBasal Temp(double units, double minutes = 120, double startsAfterSeconds = 0, string? source = null) => new()
    {
        Id = Guid.NewGuid(),
        StartTimestamp = Start.AddSeconds(startsAfterSeconds),
        EndTimestamp = Start.AddSeconds(startsAfterSeconds).AddMinutes(minutes),
        Rate = Schedule + units / (minutes / 60),
        Origin = TempBasalOrigin.ExtendedBolus,
        Device = "openaps://AndroidAPS",
        DataSource = source,
    };

    private static Bolus Square(double units, double startsAfterSeconds = 0, double? minutes = 120, string? source = "glooko-connector") => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = Start.AddSeconds(startsAfterSeconds),
        Insulin = units,
        BolusType = BolusType.Square,
        Duration = minutes,
        DataSource = source,
    };

    private static Bolus Dual(double units, double? atOnce, string source = "mylife-connector") => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = Start,
        Insulin = units,
        ImmediateInsulin = atOnce,
        BolusType = BolusType.Dual,
        Duration = 120,
        DataSource = source,
    };

    private static List<TempBasal> CountOnce(IReadOnlyList<TempBasal> temps, params Bolus[] boluses) =>
        CopiesOf(temps, boluses).TempBasals;

    /// <summary>The copies of a read that gave each extended bolus the scheduled rate it lacks.</summary>
    private static ExtendedBolusCopies CopiesOf(IReadOnlyList<TempBasal> temps, params Bolus[] boluses)
    {
        foreach (var temp in temps.Where(t => t is { Origin: TempBasalOrigin.ExtendedBolus, ScheduledRate: null }))
            temp.MeasureAgainst(Schedule);
        return new ExtendedBolusCopies(temps, boluses);
    }

    private static bool IsCopy(TempBasal temp, params Bolus[] boluses) =>
        CountOnce([temp], boluses).Single().Origin == TempBasalOrigin.Scheduled;

    [Fact]
    public void ATempBasalWhoseBolusAnotherSourceReportsKeepsItsScheduledPartOnly()
    {
        var temp = Temp(3);

        var bolus = Square(3);
        var counted = CountOnce([temp], bolus).Single();

        counted.CountedByBolus!.Value.Bolus.Should().BeSameAs(bolus);
        counted.CountedByBolus.Value.Rate.Should().BeApproximately(1.5, 1e-9);
        temp.CountedByBolus.Should().BeNull();
        (counted.Id, counted.StartMills, counted.EndMills).Should().Be((temp.Id, temp.StartMills, temp.EndMills));
        (counted.Rate, counted.ScheduledRate, counted.Origin).Should().Be((Schedule, Schedule, TempBasalOrigin.Scheduled));
        temp.Rate.Should().BeApproximately(2.3, 1e-9, "the record that was read is not changed");
        temp.Origin.Should().Be(TempBasalOrigin.ExtendedBolus);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(240)]
    public void EveryRateUpToFifteenUnitsAnHourIsOneBolusWhenEqualOrOneStepApart(double minutes)
    {
        double Units(decimal rate) => (double)rate * minutes / 60;
        for (var steps = 1; steps <= 300; steps++)
        {
            var rate = steps * 0.05m;
            IsCopy(Temp(Units(rate), minutes), Square(Units(rate), minutes: minutes)).Should().BeTrue("{0} U/h is {0} U/h", rate);
            IsCopy(Temp(Units(rate), minutes), Square(Units(rate + 0.05m), minutes: minutes)).Should().BeTrue("{0} U/h is one step below the bolus", rate);
            IsCopy(Temp(Units(rate + 0.05m), minutes), Square(Units(rate), minutes: minutes)).Should().BeTrue("{0} U/h is one step below the temp basal", rate);
            IsCopy(Temp(Units(rate), minutes), Square(Units(rate + 0.06m), minutes: minutes)).Should().BeFalse("{0} U/h is more than a step below", rate);
        }
    }

    [Fact]
    public void ABolusOfUnknownLengthIsComparedByItsUnitsAtEverySize()
    {
        for (var steps = 1; steps <= 300; steps++)
        {
            var units = steps * 0.05m;
            IsCopy(Temp((double)units), Square((double)(units + 0.05m), minutes: null)).Should().BeTrue("{0} U is one step below", units);
            IsCopy(Temp((double)units), Square((double)(units + 0.06m), minutes: null)).Should().BeFalse("{0} U is more than a step below", units);
        }
    }

    /// <summary>1.5 U/h above the schedule for four hours, of which the bolus reports the first two.</summary>
    [Fact]
    public void TheTimeNoBolusCoversKeepsCounting()
    {
        var counted = CountOnce([Temp(6, minutes: 240)], Square(3, minutes: 120));

        counted.Select(t => (t.StartTimestamp, t.EndTimestamp, t.Origin)).Should().Equal(
            (Start, Start.AddHours(2), TempBasalOrigin.Scheduled),
            (Start.AddHours(2), Start.AddHours(4), TempBasalOrigin.ExtendedBolus));
        counted[0].Rate.Should().Be(Schedule);
        counted[1].Rate.Should().BeApproximately(Schedule + 1.5, 1e-9);
        counted.Select(t => t.CountedByBolus is not null).Should().Equal(true, false);
        counted.Should().OnlyContain(t => t.ScheduledRate == Schedule && t.RecordStartMills == StartMills);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1.5, 2)]
    [InlineData(-60, 1)]
    public void ALengthTimedAMinuteApartLeavesNoRest(double longerByMinutes, int records)
    {
        var temp = Temp(3);
        temp.EndTimestamp = temp.EndTimestamp!.Value.AddMinutes(longerByMinutes);

        CountOnce([temp], Square(3)).Should().HaveCount(records);
    }

    [Fact]
    public void ADualBolusOfUnknownSplitTakesItFromTheTempBasal()
    {
        var bolus = Dual(5, atOnce: null);
        var other = Square(1, startsAfterSeconds: 86_400);
        var copies = CopiesOf([Temp(3, minutes: 240)], bolus);

        copies.TempBasals.Single().Origin.Should().Be(TempBasalOrigin.Scheduled);
        var split = copies.Split([bolus, other]);
        split[1].Should().BeSameAs(other);
        (split[0].Insulin, split[0].Duration).Should().Be((5, 240));
        split[0].ImmediateInsulin.Should().BeApproximately(2, 1e-9);
        bolus.ImmediateInsulin.Should().BeNull("the record that was read is not changed");
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void ADualBolusOfUnknownSplitIsNoCopyOfATempBasalThatGaveAllOfItOrMore(double units)
    {
        var bolus = Dual(5, atOnce: null);
        var copies = CopiesOf([Temp(units)], bolus);

        copies.TempBasals.Single().Origin.Should().Be(TempBasalOrigin.ExtendedBolus);
        copies.Split([bolus]).Single().Should().BeSameAs(bolus);
    }

    [Fact]
    public void ADualBolusIsComparedByItsExtendedPart()
    {
        IsCopy(Temp(3), Dual(5, atOnce: 2)).Should().BeTrue();
        IsCopy(Temp(5), Dual(5, atOnce: 2)).Should().BeFalse("the part given at once is in the bolus alone");
        IsCopy(Temp(5), Dual(5, atOnce: 0)).Should().BeTrue();
    }

    [Fact]
    public void ASquareBolusOfUnknownLengthStillCountsWhole() =>
        IsCopy(Temp(3), Square(3, minutes: null)).Should().BeTrue();

    [Theory]
    [InlineData(600, true)]
    [InlineData(-600, true)]
    [InlineData(601, false)]
    [InlineData(-601, false)]
    public void TheTwoStartTogetherUpToTheClockSkewOfTwoSources(double seconds, bool copy) =>
        IsCopy(Temp(3), Square(3, startsAfterSeconds: seconds)).Should().Be(copy);

    [Theory]
    [InlineData(null, "glooko-connector", true)]
    [InlineData("aaps", null, true)]
    [InlineData("nightscout-connector", "glooko-connector", true)]
    [InlineData(null, null, false)]
    [InlineData(null, "unknown", false)]
    [InlineData("nightscout-connector", "Nightscout-Connector", false)]
    public void OnlyAnotherSourceReportsACopy(string? temp, string? bolus, bool copy) =>
        IsCopy(Temp(3, source: temp), Square(3, source: bolus)).Should().Be(copy);

    [Fact]
    public void ABolusGivenAtOnceIsNoCopy()
    {
        var bolus = Square(3);
        bolus.BolusType = BolusType.Normal;

        IsCopy(Temp(3), bolus).Should().BeFalse();
    }

    [Theory]
    [InlineData(TempBasalOrigin.Manual)]
    [InlineData(TempBasalOrigin.Algorithm)]
    [InlineData(TempBasalOrigin.Scheduled)]
    public void ATempBasalThatIsNoExtendedBolusKeepsItsRate(TempBasalOrigin origin)
    {
        var temp = Temp(3);
        temp.Origin = origin;

        CountOnce([temp], Square(3)).Single().Should().BeSameAs(temp);
    }

    [Fact]
    public void WithNoScheduleUnderItTheTempBasalIsLeftAsItIs()
    {
        var temp = Temp(3);

        new ExtendedBolusCopies([temp], [Square(3)]).TempBasals.Single().Should().BeSameAs(temp);
    }

    [Fact]
    public void TheRateTheSourceReportsAsScheduledComesBeforeTheProfiles()
    {
        var temp = Temp(3);
        (temp.Rate, temp.ScheduledRate) = (2.0, 0.5);

        CountOnce([temp], Square(3)).Single().Rate.Should().Be(0.5);
    }

    /// <summary>Their units are those given at once while the extended part is not reported.</summary>
    [Theory]
    [InlineData("tconnectsync-connector")]
    [InlineData("carelink-connector")]
    [InlineData("glooko-connector")]
    public void ADualBolusThatMayLackItsExtendedPartTakesNothing(string source)
    {
        var bolus = Dual(6, atOnce: null, source);
        var copies = CopiesOf([Temp(3)], bolus);

        copies.TempBasals.Single().Origin.Should().Be(TempBasalOrigin.ExtendedBolus);
        copies.Split([bolus]).Single().Should().BeSameAs(bolus);
    }

    /// <summary>A bolus declared for two hours and stopped after one, by a record that starts just before the bolus ends.</summary>
    [Fact]
    public void ARecordThatEndedTheTempBasalLeavesNoRestAfterIt()
    {
        var next = Temp(0, minutes: 30, startsAfterSeconds: 3590);
        (next.Origin, next.Rate) = (TempBasalOrigin.Algorithm, 0);

        var counted = CountOnce([Temp(3), next], Square(1.5, minutes: 60));

        counted.Should().HaveCount(2).And.Contain(next);
        StatisticsService.ClipOverlappingTempBasals(counted, PumpSuspensions.None, StartMills + 86_400_000)
            .Sum(t => StatisticsService.GetTempBasalInsulin(t)).Should().BeApproximately(Schedule * 3590 / 3600, 1e-9);
    }

    [Fact]
    public void ARecordThatEndsTheRestCutsIt()
    {
        var next = Temp(0, minutes: 30, startsAfterSeconds: 3 * 3600);
        next.Origin = TempBasalOrigin.Algorithm;

        CountOnce([Temp(6, minutes: 240), next], Square(3))[1].EndTimestamp.Should().Be(Start.AddHours(3));
    }

    [Fact]
    public void ASplitTakesTheUnitsGivenUntilTheNextRecord()
    {
        var bolus = Dual(5, atOnce: null);
        var next = Temp(0, minutes: 30, startsAfterSeconds: 3600);
        next.Origin = TempBasalOrigin.Algorithm;

        var split = CopiesOf([Temp(6, minutes: 240), next], bolus).Split([bolus]).Single();

        split.ImmediateInsulin.Should().BeApproximately(3.5, 1e-9);
        split.Duration.Should().Be(60);
    }

    [Fact]
    public void TheRestIsNoBolusOfItsOwn()
    {
        var counted = CountOnce([Temp(6, minutes: 240)], Square(3));

        var report = new StatisticsService(TimeProvider.System).CalculateInsulinDeliveryStatistics(
            [Square(3)], [], counted, PumpSuspensions.None, [], Start, Start.AddDays(1), StartMills + 86_400_000);
        (report.TotalBolus, report.InsulinEventCount).Should().Be((6, 2), "the bolus and the scheduled record");
        new NetInsulinAboveSchedule(
                [new(StartMills + 7_200_000, StartMills + 14_400_000, Schedule + 1.5, BasalDeliveryOrigin.ExtendedBolus)],
                [new(StartMills, StartMills + 14_400_000, Schedule)], [], temps: counted)
            .ExtendedBolusStarts.Should().BeEmpty();
    }

    /// <summary>The bolus covers the first two of four hours. No source recorded a start where it ends.</summary>
    [Theory]
    [InlineData("openaps://AndroidAPS", "pump")]
    [InlineData("pump", "openaps://AndroidAPS")]
    public void TheRestEndsNoOpenTempBasalOfASourceThatRanksBelowOrAbove(string device, string other)
    {
        var extended = Temp(6, minutes: 240);
        extended.Device = device;
        var open = new TempBasal
        {
            Id = Guid.NewGuid(), StartTimestamp = Start.AddHours(1), Rate = 0.5, Origin = TempBasalOrigin.Algorithm, Device = other,
        };

        double After(IEnumerable<TempBasal> temps) => StatisticsService
            .DeliveredWithin(temps, PumpSuspensions.None, Start.AddHours(4), StartMills + 6 * 3_600_000)
            .Where(t => t.Id == open.Id)
            .Sum(t => StatisticsService.GetTempBasalInsulin(t)!.Value);

        After([extended, open]).Should().BeApproximately(1, 1e-9);
        After(CountOnce([extended, open], Square(3))).Should().BeApproximately(1, 1e-9);
    }

    [Fact]
    public void WhenMoreThanOneFitsAllStay()
    {
        var first = Temp(3);
        var second = Temp(3, startsAfterSeconds: 400);

        CountOnce([first, second], Square(3)).Should().Equal(first, second);
        CountOnce([first], Square(3), Square(3, startsAfterSeconds: 400)).Should().Equal(first);
        CountOnce([first], Square(3), Square(1)).Single().Origin.Should().Be(TempBasalOrigin.Scheduled, "only one of the two fits");
    }

    [Fact]
    public void AMirrorOfTheTempBasalIsNoSecondOne()
    {
        var mirrored = Temp(3, source: "nightscout-connector");
        mirrored.Device = "mirror";

        CountOnce([Temp(3), mirrored], Square(3)).Should().OnlyContain(t => t.Origin == TempBasalOrigin.Scheduled);
    }

    [Theory]
    [InlineData(-10, 0, 2)]
    [InlineData(-10, 60, 3.5)]
    [InlineData(0, 60, 1.5)]
    [InlineData(5, 120, 2.875)]
    [InlineData(-10, 500, 5)]
    [InlineData(120, 500, 0)]
    public void ADualBolusGivesItsPartsWhenTheyRan(int afterMinutes, int untilMinutes, double units)
    {
        BolusDelivery.Of(Dual(5, atOnce: 2))
            .UnitsWithin(StartMills + afterMinutes * 60_000L, StartMills + untilMinutes * 60_000L)
            .Should().BeApproximately(units, 1e-9);
    }

    private readonly Mock<IBolusRepository> _boluses = new();
    private readonly Mock<IExtendedBolusSchedule> _schedule = FlatSchedule();

    private static Mock<IExtendedBolusSchedule> FlatSchedule()
    {
        var schedule = new Mock<IExtendedBolusSchedule>();
        schedule.Setup(s => s.RatesAtAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<long> starts, CancellationToken _) => starts.Distinct().ToDictionary(at => at, _ => Schedule));
        return schedule;
    }

    private async Task<List<TempBasal>> ReadAsync(TempBasal temp, IReadOnlyCollection<string>? sources = null, DateTime? until = null) =>
        (await ExtendedBolusCopies.ReadAsync(
            [temp], _boluses.Object, _schedule.Object, sources, until ?? Start.AddDays(1), CancellationToken.None)).TempBasals;

    private void Store(params Bolus[] boluses) =>
        _boluses.Setup(r => r.GetExtendedStartedWithinAsync(Start.AddMinutes(-10), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime _, DateTime to, CancellationToken _) => boluses.Where(b => b.Timestamp <= to));

    [Theory]
    [InlineData(8, false)]
    [InlineData(9, true)]
    public async Task ABolusDatedAfterTheReadTakesNothingYet(int readAtMinutes, bool copy)
    {
        Store(Square(3, startsAfterSeconds: 9 * 60));

        ((await ReadAsync(Temp(3), until: Start.AddMinutes(readAtMinutes))).Single().Origin == TempBasalOrigin.Scheduled)
            .Should().Be(copy);
    }

    [Fact]
    public async Task AReadComparesWithTheBolusesAndTheScheduleAroundTheStart()
    {
        Store(Square(3));

        (await ReadAsync(Temp(3))).Single().Rate.Should().Be(Schedule);
    }

    [Theory]
    [InlineData("glooko-connector", true)]
    [InlineData("aaps", false)]
    public async Task ABolusOfASourceThatIsNotCountedTakesNothing(string counted, bool copy)
    {
        Store(Square(3));

        ((await ReadAsync(Temp(3, source: "aaps"), [counted])).Single().Origin == TempBasalOrigin.Scheduled).Should().Be(copy);
    }

    [Fact]
    public async Task AReadWithNoExtendedBolusReadsNothingMore()
    {
        var temp = Temp(3);
        temp.Origin = TempBasalOrigin.Algorithm;

        (await ReadAsync(temp)).Single().Should().BeSameAs(temp);

        _boluses.VerifyNoOtherCalls();
        _schedule.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null, Schedule, 1)]
    [InlineData(0.5, 0.5, 0)]
    public async Task AReadGivesAnExtendedBolusTheScheduledRateItLacks(double? own, double measured, int reads)
    {
        Store();
        var temp = Temp(3);
        temp.ScheduledRate = own;

        var read = await ExtendedBolusCopies.ReadAsync(
            [temp], _boluses.Object, _schedule.Object, null, Start.AddDays(1), CancellationToken.None);

        read.TempBasals.Single().ScheduledRate.Should().Be(measured);
        read.ScheduleRead.Should().Be(reads > 0);
        _schedule.Verify(s => s.RatesAtAsync(new[] { StartMills }, It.IsAny<CancellationToken>()), Times.Exactly(reads));
    }

    [Fact]
    public async Task AScheduleThatCannotBeReadFailsTheRead()
    {
        Store();
        _schedule.Setup(s => s.RatesAtAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());

        await FluentActions.Awaiting(() => ReadAsync(Temp(3))).Should().ThrowAsync<TimeoutException>();
    }

    /// <summary>1.5 U/h given beside the basal for two hours, as AAPS sends an extended bolus.</summary>
    private static TempBasal Beside(double? scheduled = Schedule)
    {
        var part = Temp(3);
        (part.Rate, part.ScheduledRate, part.ExtendedBolusRate) = ((scheduled ?? 0) + 1.5, scheduled, 1.5);
        return part;
    }

    private static double UnitsOf(IReadOnlyList<TempBasal> temps) =>
        StatisticsService.ClipOverlappingTempBasals(temps, PumpSuspensions.None, StartMills + 86_400_000)
            .Sum(piece => StatisticsService.GetTempBasalInsulin(piece) ?? 0);

    /// <summary>The loop's zero temp runs in the first hour, and the schedule of 0.8 U/h in the second.</summary>
    [Fact]
    public void ABolusGivenBesideTheBasalThatAnotherSourceReports_CountsOnce_AndLeavesTheLoopsTempAsItWas()
    {
        var zero = Temp(0, minutes: 60);
        (zero.Rate, zero.ScheduledRate, zero.Origin) = (0, Schedule, TempBasalOrigin.Algorithm);

        UnitsOf(CountOnce([zero, Beside()])).Should().BeApproximately(3 + Schedule, 1e-9);
        UnitsOf(CountOnce([zero, Beside()], Square(3))).Should().BeApproximately(Schedule, 1e-9);
        UnitsOf(CountOnce([Beside()], Square(3))).Should().BeApproximately(2 * Schedule, 1e-9);
    }

    [Fact]
    public void ABolusGivenBesideTheBasal_CountsOnce_WithNoScheduleInForce() =>
        UnitsOf(new ExtendedBolusCopies([Beside(scheduled: null)], [Square(3)]).TempBasals).Should().Be(0);

    /// <summary>One bolus as the temp basal that delivered it, as the bolus beside the basal, and as the bolus of another source.</summary>
    [Fact]
    public void ABolusReportedThreeWays_CountsOnce() =>
        UnitsOf(CountOnce([Temp(3), Beside()], Square(3))).Should().BeApproximately(2 * Schedule, 1e-9);
}
