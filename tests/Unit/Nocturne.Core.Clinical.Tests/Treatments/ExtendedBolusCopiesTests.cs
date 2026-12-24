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

    private static readonly ScheduledBasal Flat = new(
        [new BasalSegment(StartMills - 86_400_000, StartMills + 86_400_000, Schedule, Schedule, "Default")], []);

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

    private static Bolus Dual(double units, double? atOnce) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = Start,
        Insulin = units,
        ImmediateInsulin = atOnce,
        BolusType = BolusType.Dual,
        Duration = 120,
        DataSource = "glooko-connector",
    };

    private static List<TempBasal> CountOnce(IReadOnlyList<TempBasal> temps, params Bolus[] boluses) =>
        ExtendedBolusCopies.CountOnce(temps, boluses, Flat);

    private static bool IsCopy(TempBasal temp, params Bolus[] boluses) =>
        CountOnce([temp], boluses).Single().Origin == TempBasalOrigin.Scheduled;

    [Fact]
    public void ATempBasalWhoseBolusAnotherSourceReportsKeepsItsScheduledPartOnly()
    {
        var temp = Temp(3);

        var counted = CountOnce([temp], Square(3)).Single();

        (counted.Id, counted.StartMills, counted.EndMills).Should().Be((temp.Id, temp.StartMills, temp.EndMills));
        (counted.Rate, counted.ScheduledRate, counted.Origin).Should().Be((Schedule, Schedule, TempBasalOrigin.Scheduled));
        temp.Rate.Should().BeApproximately(2.3, 1e-9, "the record that was read is not changed");
        temp.Origin.Should().Be(TempBasalOrigin.ExtendedBolus);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(120)]
    [InlineData(240)]
    public void EverySizeUpToFifteenUnitsIsOneBolusWhenEqualOrOneStepApart(double minutes)
    {
        for (var steps = 1; steps <= 300; steps++)
        {
            var units = (double)(steps * 0.05m);
            IsCopy(Temp(units, minutes), Square(units)).Should().BeTrue("{0} U is {0} U", units);
            IsCopy(Temp(units, minutes), Square((double)(steps * 0.05m + 0.05m))).Should().BeTrue("{0} U is one step below the bolus", units);
            IsCopy(Temp((double)(steps * 0.05m + 0.05m), minutes), Square(units)).Should().BeTrue("{0} U is one step below the temp basal", units);
            IsCopy(Temp(units, minutes), Square((double)(steps * 0.05m + 0.06m))).Should().BeFalse("{0} U is more than a step below", units);
        }
    }

    [Fact]
    public void ADualBolusIsComparedByItsExtendedPart()
    {
        IsCopy(Temp(3), Dual(5, atOnce: 2)).Should().BeTrue();
        IsCopy(Temp(5), Dual(5, atOnce: 2)).Should().BeFalse("the part given at once is in the bolus alone");
        IsCopy(Temp(5), Dual(5, atOnce: null)).Should().BeFalse("the extended part is not known");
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

        ExtendedBolusCopies.CountOnce([temp], [Square(3)], new ScheduledBasal([], [])).Single().Should().BeSameAs(temp);
    }

    [Fact]
    public void TheRateTheSourceReportsAsScheduledComesBeforeTheProfiles()
    {
        var temp = Temp(3);
        (temp.Rate, temp.ScheduledRate) = (2.0, 0.5);

        CountOnce([temp], Square(3)).Single().Rate.Should().Be(0.5);
    }

    [Fact]
    public void ARecordEndsWhereTheNextOfItsStreamStarts()
    {
        var stopped = Temp(4, minutes: 120);
        var next = Temp(0, minutes: 30, startsAfterSeconds: 3600);
        next.Origin = TempBasalOrigin.Manual;

        CountOnce([stopped, next], Square(2))[0].Origin.Should().Be(TempBasalOrigin.Scheduled, "2 of 4 U were given in the first hour");
        CountOnce([stopped, next], Square(4))[0].Should().BeSameAs(stopped);

        next.Device = "another pump";
        CountOnce([stopped, next], Square(4))[0].Origin.Should().Be(TempBasalOrigin.Scheduled);
    }

    [Fact]
    public void OneBolusTakesOneTempBasalOfEachSource()
    {
        var first = Temp(0.5, minutes: 5);
        var second = Temp(0.5, minutes: 5, startsAfterSeconds: 400);

        CountOnce([second, first], Square(0.5)).Select(t => t.Origin)
            .Should().Equal(TempBasalOrigin.ExtendedBolus, TempBasalOrigin.Scheduled);
        CountOnce([first, second], Square(0.5, 300), Square(0.5, 700)).Should().OnlyContain(t => t.Origin == TempBasalOrigin.Scheduled);

        var mirrored = Temp(0.5, minutes: 5, source: "nightscout-connector");
        mirrored.Device = "mirror";
        CountOnce([first, mirrored], Square(0.5)).Should().OnlyContain(t => t.Origin == TempBasalOrigin.Scheduled);
    }

    [Theory]
    [InlineData(40, 1.5, true)]
    [InlineData(-40, 1.5, true)]
    [InlineData(61, 1.5, false)]
    [InlineData(-40, 1.6, false)]
    [InlineData(0, 1.6, false)]
    public void TwoSourcesMayTimeTheEndOfOneDeliveryAMinuteApart(double longerBySeconds, double units, bool copy)
    {
        var temp = Temp(1.5, minutes: 15);
        temp.EndTimestamp = temp.EndTimestamp!.Value.AddSeconds(longerBySeconds);

        IsCopy(temp, Square(units, minutes: 15)).Should().Be(copy);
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
    private readonly Mock<IBasalSegmentService> _segments = MockBasalSegments.Flat(Schedule);

    private Task<List<TempBasal>> ReadAsync(TempBasal temp, IReadOnlyCollection<string>? sources = null, DateTime? until = null) =>
        ExtendedBolusCopies.CountOnceAsync(
            [temp], _boluses.Object, _segments.Object, MockStateSpans.Empty().Object, sources, until ?? Start.AddDays(1), CancellationToken.None);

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
        _segments.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AReadWithNoBolusNearReadsNoTherapySettings()
    {
        Store();

        await ReadAsync(Temp(3));

        _segments.VerifyNoOtherCalls();
    }
}
