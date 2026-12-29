using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class PumpSuspensionDeliveryTests
{
    private static readonly DateTime Start = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const long Hour = 60 * 60 * 1000;
    private static readonly long T0 = new DateTimeOffset(Start).ToUnixTimeMilliseconds();
    private static readonly long Until = T0 + 24 * Hour;

    private static StateSpan Span(double fromHours, double? toHours, string state = nameof(PumpModeState.Suspended),
        StateSpanCategory category = StateSpanCategory.PumpMode, Guid? id = null) => new()
        {
            Id = (id ?? Guid.NewGuid()).ToString(),
            Category = category,
            State = state,
            StartTimestamp = Start.AddHours(fromHours),
            EndTimestamp = toHours is { } h ? Start.AddHours(h) : null,
        };

    private static TempBasal Temp(double fromHours, double toHours, double? rate, TempBasalOrigin origin) => new()
    {
        StartTimestamp = Start.AddHours(fromHours),
        EndTimestamp = Start.AddHours(toHours),
        Rate = rate,
        Origin = origin,
        Device = "pump",
    };

    private static List<(double From, double To, double? Rate, TempBasalOrigin Origin)> Shape(IEnumerable<TempBasal> pieces) =>
        [.. pieces.Select(p => ((p.StartMills - T0) / (double)Hour, (p.EndMills!.Value - T0) / (double)Hour, p.Rate, p.Origin))];

    private static List<TempBasal> Clip(IEnumerable<TempBasal> temps, params StateSpan[] spans) =>
        StatisticsService.ClipOverlappingTempBasals(temps, PumpSuspensions.Of(spans), Until);

    private static TempBasal Open(double fromHours, double? rate) => new()
    {
        StartTimestamp = Start.AddHours(fromHours),
        Rate = rate,
        Origin = TempBasalOrigin.Manual,
        Device = "pump",
    };

    [Fact]
    public void AnOpenTempOfUnknownRate_EndsWhereThePumpSuspends()
    {
        Shape(Clip([Open(1, rate: null)], Span(3, 4)))
            .Should().Equal((1, 3, null, TempBasalOrigin.Manual), (3, 4, 0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public void AnOpenTempOfUnknownRate_RunsOnPastASuspensionThatEndsAtItsOwnStart()
    {
        Shape(Clip([Open(1, rate: null)], Span(3, 3))).Should().Equal((1, 24, null, TempBasalOrigin.Manual));
        Shape(Clip([Open(1, rate: null)], Span(3, 3), Span(5, 6))).Should().Equal(
            (1, 5, null, TempBasalOrigin.Manual), (5, 6, 0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public void AnOpenTempOfUnknownRateSetDuringASuspension_LeavesItSuspendedAndEndsAtTheResume()
    {
        Shape(Clip([Open(3, rate: null)], Span(2, 5))).Should().Equal((2, 5, 0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public void AnOpenTempOfUnknownRateSetDuringARunningSuspension_LeavesItSuspended()
    {
        Shape(Clip([Open(3, rate: null)], Span(2, null))).Should().Equal((2, 24, 0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public void AnOpenTempOfUnknownRate_DoesNotHideTheKnownPieceOfAStreamItOutranks()
    {
        var mirrored = Temp(1, 2, 0.5, TempBasalOrigin.Manual);
        mirrored.Device = "mirror";

        Shape(Clip([Temp(0, 1, 0.7, TempBasalOrigin.Manual), Open(1, rate: null), mirrored])).Should().Equal(
            (0, 1, 0.7, TempBasalOrigin.Manual),
            (1, 2, 0.5, TempBasalOrigin.Manual),
            (2, 24, null, TempBasalOrigin.Manual));
    }

    [Fact]
    public void AnOpenTempOfUnknownRate_EndsAtTheNextTemp()
    {
        Shape(Clip([Open(1, rate: null), Temp(2, 3, 0.5, TempBasalOrigin.Manual)]))
            .Should().Equal((1, 2, null, TempBasalOrigin.Manual), (2, 3, 0.5, TempBasalOrigin.Manual));
    }

    [Fact]
    public void WithNoSuspension_ThePiecesAreTheTempBasals()
    {
        Shape(Clip([Temp(1, 2, 0.5, TempBasalOrigin.Algorithm), Temp(3, 4, 2.0, TempBasalOrigin.Manual)]))
            .Should().Equal((1, 2, 0.5, TempBasalOrigin.Algorithm), (3, 4, 2.0, TempBasalOrigin.Manual));
    }

    [Fact]
    public void ASuspensionNoTempBasalCovers_IsAZeroSuspendedPieceOfItsOwn()
    {
        var id = Guid.NewGuid();

        var pieces = Clip([], Span(1, 2, id: id));

        Shape(pieces).Should().Equal((1, 2, 0, TempBasalOrigin.Suspended));
        pieces[0].Id.Should().Be(id);
    }

    [Fact]
    public void ATempBasalOverPartOfASuspension_KeepsThatPart()
    {
        var pieces = Clip([Temp(1.5, 2, 0.5, TempBasalOrigin.Algorithm)], Span(1, 3));

        Shape(pieces).Should().Equal(
            (1, 1.5, 0, TempBasalOrigin.Suspended),
            (1.5, 2, 0.5, TempBasalOrigin.Algorithm),
            (2, 3, 0, TempBasalOrigin.Suspended));
        pieces[2].RecordStartMills.Should().Be(T0 + Hour);
    }

    [Fact]
    public void ASuspendedTempBasalAndTheSuspension_CountOnce()
    {
        var pieces = Clip([Temp(1, 2, 0, TempBasalOrigin.Suspended)], Span(1, 2));

        Shape(pieces).Should().Equal((1, 2, 0, TempBasalOrigin.Suspended));
        pieces[0].Device.Should().Be("pump");
    }

    [Fact]
    public void AnOpenSuspension_RunsToUntilAndNoFurther()
    {
        Shape(StatisticsService.ClipOverlappingTempBasals([], PumpSuspensions.Of([Span(1, null)]), T0 + 3 * Hour))
            .Should().Equal((1, 3, 0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public void OverlappingSuspensions_CoverTheirTimeOnce()
    {
        Shape(Clip([], Span(2, 4), Span(1, 3)))
            .Should().Equal((1, 3, 0, TempBasalOrigin.Suspended), (3, 4, 0, TempBasalOrigin.Suspended));
    }

    /// <summary>The third starts after the second ended but before the first did, and a temp basal covers part of both.</summary>
    [Fact]
    public void ASuspensionInsideALongerOne_DoesNotGiveItsTimeToTheNext()
    {
        Shape(Clip([Temp(6, 7, 0.5, TempBasalOrigin.Manual)], Span(1, 8), Span(2, 3), Span(5, 10))).Should().Equal(
            (1, 6, 0, TempBasalOrigin.Suspended),
            (6, 7, 0.5, TempBasalOrigin.Manual),
            (7, 8, 0, TempBasalOrigin.Suspended),
            (8, 10, 0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public void TwoSourcesOfOneOpenTempOfUnknownRate_CountItOnce()
    {
        var mirrored = Open(1, rate: null);
        mirrored.Device = "mirror";

        Shape(Clip([Open(1, rate: null), mirrored, Temp(0, 1, 0.7, TempBasalOrigin.Manual)])).Should().Equal(
            (0, 1, 0.7, TempBasalOrigin.Manual), (1, 24, null, TempBasalOrigin.Manual));
    }

    [Fact]
    public void ASuspensionOutsideTheWindow_DeliversNothingInIt()
    {
        StatisticsService.DeliveredWithin([], PumpSuspensions.Of([Span(1, 2)]), Start.AddHours(5), T0 + 6 * Hour)
            .Should().BeEmpty();
    }

    [Fact]
    public void ASuspensionStraddlingTheWindowStart_CountsOnlyTheTimeInside()
    {
        Shape(StatisticsService.DeliveredWithin([], PumpSuspensions.Of([Span(1, 3)]), Start.AddHours(2), Until))
            .Should().Equal((2, 3, 0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public async Task ReadPumpSuspensions_ReadsThePumpModeSpansFromWhereTheWindowsTempBasalsAreRead()
    {
        var store = new Mock<IStateSpanRepository>();
        store
            .Setup(s => s.GetByCategories(
                It.Is<IEnumerable<StateSpanCategory>>(c => c.SequenceEqual(new[] { StateSpanCategory.PumpMode })),
                Start.AddDays(-1), Start.AddDays(1), CancellationToken.None))
            .ReturnsAsync(new Dictionary<StateSpanCategory, List<StateSpan>> { [StateSpanCategory.PumpMode] = [Span(1, 2)] });

        var read = await StatisticsService.ReadPumpSuspensionsAsync(
            store.Object, Mock.Of<ITempBasalRepository>(), Mock.Of<IBolusRepository>(), Mock.Of<IPumpSnapshotRepository>(), Start, Start.AddDays(1), CancellationToken.None);

        Shape(read.Until(Until)).Should().Equal((1, 2, 0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public async Task ReadPumpSuspensions_WhereTheStoreAnswersWithoutThePumpModeCategory_IsNone()
    {
        var store = new Mock<IStateSpanRepository>();
        store
            .Setup(s => s.GetByCategories(
                It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<StateSpanCategory, List<StateSpan>>());

        var read = await StatisticsService.ReadPumpSuspensionsAsync(
            store.Object, Mock.Of<ITempBasalRepository>(), Mock.Of<IBolusRepository>(), Mock.Of<IPumpSnapshotRepository>(), Start, Start.AddDays(1), CancellationToken.None);

        read.Until(Until).Should().BeEmpty();
    }

    /// <summary>Holds the pump statuses of a read that must not ask for any.</summary>
    private static Mock<IPumpSnapshotRepository> Strictly() => new(MockBehavior.Strict);

    private static Mock<IStateSpanRepository> Holding(params StateSpan[] spans)
    {
        var store = new Mock<IStateSpanRepository>();
        store
            .Setup(s => s.GetByCategories(
                It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<StateSpanCategory, List<StateSpan>> { [StateSpanCategory.PumpMode] = [.. spans] });
        return store;
    }

    private static Mock<ITempBasalRepository> TempsAfterHourOne(params TempBasal[] temps)
    {
        var repository = new Mock<ITempBasalRepository>();
        repository
            .Setup(r => r.GetAsync(
                Start.AddHours(1).AddMilliseconds(1), Start.AddHours(25), null, null,
                It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(temps);
        return repository;
    }

    private static Mock<IBolusRepository> BolusesAfterHourOne(params double[] atHours)
    {
        var repository = new Mock<IBolusRepository>();
        repository
            .Setup(r => r.GetAsync(
                Start.AddHours(1).AddMilliseconds(1), Start.AddHours(25), null, null,
                int.MaxValue, 0, false, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. atHours.Select(h => new Bolus { Timestamp = Start.AddHours(h), Insulin = 1 })]);
        return repository;
    }

    [Fact]
    public async Task ReadPumpSuspensions_AnOpenSuspension_EndsAtTheFirstNonZeroTempBasalReadAfterItsStart()
    {
        var read = await StatisticsService.ReadPumpSuspensionsAsync(
            Holding(Span(1, null)).Object,
            TempsAfterHourOne(Temp(2, 3, 0, TempBasalOrigin.Algorithm), Temp(3, 4, 0.8, TempBasalOrigin.Algorithm)).Object,
            BolusesAfterHourOne().Object,
            Mock.Of<IPumpSnapshotRepository>(),
            Start, Start.AddDays(1), CancellationToken.None);

        Shape(read.Until(Until)).Should().Equal((1, 3, 0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public async Task ReadPumpSuspensions_AnOpenSuspension_EndsAtTheFirstBolusReadAfterItsStart()
    {
        var read = await StatisticsService.ReadPumpSuspensionsAsync(
            Holding(Span(1, null)).Object,
            TempsAfterHourOne(Temp(3, 4, 0.8, TempBasalOrigin.Algorithm)).Object,
            BolusesAfterHourOne(2.5).Object,
            Mock.Of<IPumpSnapshotRepository>(),
            Start, Start.AddDays(1), CancellationToken.None);

        Shape(read.Until(Until)).Should().Equal((1, 2.5, 0, TempBasalOrigin.Suspended));
    }

    /// <summary>The bolus at hour 2 falls between two suspended statuses, and the one at hour 6 does not.</summary>
    [Fact]
    public async Task ReadPumpSuspensions_AnOpenSuspension_PassesOverADeliveryTheStatusesAroundItContradict()
    {
        var statuses = new Mock<IPumpSnapshotRepository>();
        statuses
            .Setup(r => r.GetAsync(
                Start.AddHours(2) - PumpSuspensions.Confirmed, Start.AddHours(6) + PumpSuspensions.Confirmed, null, null,
                int.MaxValue, 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PumpSnapshot { Id = Guid.NewGuid(), Timestamp = Start.AddHours(1.95), Suspended = true },
                new PumpSnapshot { Id = Guid.NewGuid(), Timestamp = Start.AddHours(2.05), Suspended = true },
            ]);

        var read = await StatisticsService.ReadPumpSuspensionsAsync(
            Holding(Span(1, null)).Object, TempsAfterHourOne().Object, BolusesAfterHourOne(2, 6).Object, statuses.Object,
            Start, Start.AddDays(1), CancellationToken.None);

        Shape(read.Until(Until)).Should().Equal((1, 6, 0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public async Task ReadPumpSuspensions_AnOpenSuspensionWithNoDelivery_ReadsNoStatus()
    {
        var read = await StatisticsService.ReadPumpSuspensionsAsync(
            Holding(Span(1, null)).Object, TempsAfterHourOne(Temp(2, 3, 0, TempBasalOrigin.Algorithm)).Object,
            BolusesAfterHourOne().Object, Strictly().Object, Start, Start.AddDays(1), CancellationToken.None);

        Shape(read.Until(Until)).Should().Equal((1, 24, 0, TempBasalOrigin.Suspended));
    }

    [Theory]
    [InlineData(-49)]
    [InlineData(-48)]
    public async Task ReadPumpSuspensions_AnOpenSuspensionWhoseCapIsAtOrBeforeTheTempBasalReadStart_ReadsNoDeliveryAndStaysAtItsCap(
        double startHours)
    {
        var temps = new Mock<ITempBasalRepository>(MockBehavior.Strict);
        var boluses = new Mock<IBolusRepository>(MockBehavior.Strict);

        var read = await StatisticsService.ReadPumpSuspensionsAsync(
            Holding(Span(startHours, null)).Object, temps.Object, boluses.Object, Strictly().Object, Start, Start.AddDays(1), CancellationToken.None);

        Shape(read.Until(Until)).Should().Equal((startHours, startHours + 24, 0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public async Task ReadPumpSuspensions_AnOpenSuspensionWhoseCapIsAfterTheTempBasalReadStart_ReadsItsDeliveries()
    {
        var temps = new Mock<ITempBasalRepository>();
        temps
            .Setup(r => r.GetAsync(
                Start.AddHours(-47).AddMilliseconds(1), Start.AddHours(-23), null, null,
                It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Temp(-30, -29, 0.8, TempBasalOrigin.Algorithm)]);
        var boluses = new Mock<IBolusRepository>();
        boluses
            .Setup(r => r.GetAsync(
                Start.AddHours(-47).AddMilliseconds(1), Start.AddHours(-23), null, null,
                int.MaxValue, 0, false, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var read = await StatisticsService.ReadPumpSuspensionsAsync(
            Holding(Span(-47, null)).Object, temps.Object, boluses.Object, Mock.Of<IPumpSnapshotRepository>(), Start, Start.AddDays(1), CancellationToken.None);

        Shape(read.Until(Until)).Should().Equal((-47, -30, 0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public async Task ReadPumpSuspensions_WithNoSuspensionOpen_ReadsNoDelivery()
    {
        var temps = new Mock<ITempBasalRepository>(MockBehavior.Strict);
        var boluses = new Mock<IBolusRepository>(MockBehavior.Strict);

        var read = await StatisticsService.ReadPumpSuspensionsAsync(
            Holding(Span(1, 2)).Object, temps.Object, boluses.Object, Strictly().Object, Start, Start.AddDays(1), CancellationToken.None);

        Shape(read.Until(Until)).Should().Equal((1, 2, 0, TempBasalOrigin.Suspended));
    }

    /// <summary>A suspension that expired reads its deliveries, twice, and one a status ended reads none.</summary>
    [Fact]
    public async Task ReadPumpSuspensions_ASuspensionThatExpired_EndsAtTheFirstDeliveryReadAfterItsStart()
    {
        var expired = Span(1, 25);
        expired.MarkExpired();
        var temps = TempsAfterHourOne(Temp(3, 4, 0.8, TempBasalOrigin.Algorithm));
        var boluses = BolusesAfterHourOne(2.5);

        var read = await StatisticsService.ReadPumpSuspensionsAsync(
            Holding(expired, Span(30, 31)).Object, temps.Object, boluses.Object, Mock.Of<IPumpSnapshotRepository>(), Start, Start.AddDays(2), CancellationToken.None);

        Shape(read.Until(T0 + 48 * Hour)).Should().Equal(
            (1, 2.5, 0, TempBasalOrigin.Suspended), (30, 31, 0, TempBasalOrigin.Suspended));
        temps.Invocations.Should().ContainSingle();
        boluses.Invocations.Should().ContainSingle();
    }

    /// <summary>The pump was silent from hour 0 to hour 72: the first day has no basal, and the other two have all of it.</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 24)]
    [InlineData(2, 24)]
    public void TheDailyDose_OfAThreeDayGap_WithholdsTheBasalOfTheFirstDayOnly(int day, double basal)
    {
        var expired = Span(0, 24);
        expired.MarkExpired();
        var from = Start.AddDays(day);

        var delivered = StatisticsService.DeliveredWithin(
            day == 0 ? [] : [Temp(day * 24, (day + 1) * 24, 1.0, TempBasalOrigin.Scheduled)],
            PumpSuspensions.Of([expired]), from, T0 + (day + 1) * 24 * Hour);

        delivered.Sum(p => (p.Rate ?? 0) * (p.EndMills!.Value - p.StartMills) / Hour).Should().Be(basal);
        delivered.Any(p => p.Origin == TempBasalOrigin.Suspended).Should().Be(day == 0);
    }

    [Fact]
    public void ClippingThePiecesAgain_ChangesNothing()
    {
        var suspensions = PumpSuspensions.Of([Span(1, 3)]);
        var once = StatisticsService.ClipOverlappingTempBasals([Temp(1.5, 2, 0.5, TempBasalOrigin.Algorithm)], suspensions, Until);

        Shape(StatisticsService.ClipOverlappingTempBasals(once, suspensions, Until)).Should().Equal(Shape(once));
    }

    [Fact]
    public void BasalAnalysis_ReadsSuspendedTimeAsZeroRate_AndCountsOnlyRecordedTempBasals()
    {
        var analysis = new StatisticsService(TimeProvider.System).CalculateBasalAnalysis(
            [Temp(0, 1, 1.0, TempBasalOrigin.Algorithm)],
            PumpSuspensions.Of([Span(1, 2)]),
            Start,
            Start.AddDays(1),
            T0 + 2 * Hour);

        analysis.Stats.TotalDelivered.Should().Be(1.0);
        analysis.Stats.AvgRate.Should().Be(0.5);
        analysis.Stats.MinRate.Should().Be(0);
        analysis.Stats.Count.Should().Be(1);
        analysis.TempBasalInfo.Total.Should().Be(1);
        analysis.TempBasalInfo.ZeroTemps.Should().Be(0);
    }

    [Fact]
    public void InsulinDelivery_SuspendedTimeNoTempBasalCoversAddsNoBasal()
    {
        var stats = new StatisticsService(TimeProvider.System).CalculateInsulinDeliveryStatistics(
            [], [],
            [Temp(0, 2, 1.0, TempBasalOrigin.Scheduled)],
            PumpSuspensions.Of([Span(1, 3)]),
            [],
            Start,
            Start.AddDays(1),
            T0 + 4 * Hour);

        stats.TotalBasal.Should().Be(2.0);
        stats.BasalCount.Should().Be(1);
    }
}
