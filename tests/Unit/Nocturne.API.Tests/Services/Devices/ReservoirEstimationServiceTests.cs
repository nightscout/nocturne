using Nocturne.Infrastructure.Data.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.Devices;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Tests.Shared.Mocks;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.API.Tests.Services.Devices;

[Trait("Category", "Unit")]
public class ReservoirEstimationServiceTests
{
    private static readonly DateTime Now = new(2026, 7, 4, 12, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IPumpSnapshotRepository> _pumpSnapshots = new();
    private readonly Mock<IBolusRepository> _boluses = new();
    private readonly Mock<ITempBasalRepository> _tempBasals = new();
    private readonly Mock<IBasalSegmentService> _basalSegments = new();
    private readonly Mock<IStateSpanRepository> _stateSpans = MockStateSpans.Empty();
    private readonly Mock<ITherapySettingsRepository> _therapySettings = new();
    private readonly Mock<IActiveProfileResolver> _activeProfiles = new();
    // Moq cannot proxy ILogger<ReservoirEstimationService>: the generic argument is internal.
    private readonly ListLogger<ReservoirEstimationService> _logger = new();
    private readonly ReservoirEstimationService _sut;

    public ReservoirEstimationServiceTests()
    {
        _activeProfiles
            .Setup(p => p.GetProfileNameAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Default");
        SetupSnapshots();
        SetupBoluses();
        SetupTempBasals();
        SetupSegments();
        var insulinDelivery = new InsulinDeliveryReader(
            _boluses.Object, Mock.Of<ICarbIntakeRepository>(), _tempBasals.Object,
            Mock.Of<IBasalInjectionRepository>(), _stateSpans.Object, _pumpSnapshots.Object, _basalSegments.Object, ExtendedBolusSchedules.Of(_basalSegments.Object),
            Mock.Of<IStatisticsService>(), new CategoryReadContext(), TimeProvider.System);
        _sut = new ReservoirEstimationService(
            _pumpSnapshots.Object, _boluses.Object, _tempBasals.Object, insulinDelivery,
            new FakeTimeProvider(new DateTimeOffset(Now)), _activeProfiles.Object, _therapySettings.Object,
            new ProfileVersionCache(TestTenantCache.Create(new MemoryCache(new MemoryCacheOptions()))), _logger);
    }

    [Fact]
    public async Task NoSnapshots_ReturnsNull()
    {
        (await _sut.GetEstimateAsync(null)).Should().BeNull();
    }

    [Fact]
    public async Task FreshExactReading_PassesThroughUnestimated()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 42.5, Timestamp = Now.AddMinutes(-3) });
        SetupSegments(new BasalSegment(Mills(Now.AddMinutes(-3)), Mills(Now), 0.5, 0.5, "Default"));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(42.5m, IsLowerBound: false, IsEstimated: false, IsUpperBound: false, Floor: null));
    }

    private const string CareLink = "CareLink BLE";

    /// <summary>A CareLink status with no level, or with a 0 that was stored before a 0 was no level.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    public async Task ACareLinkStatusWithoutALevel_LeavesTheLastLevelAsTheAnchor(double? stored)
    {
        SetupSnapshots(
            new PumpSnapshot { Reservoir = 51.8, Timestamp = Now.AddMinutes(-3), Device = CareLink },
            new PumpSnapshot { Reservoir = stored, Timestamp = Now.AddMinutes(-1), Device = CareLink });
        SetupSegments(new BasalSegment(Mills(Now.AddMinutes(-3)), Mills(Now), 0, 0, "Default"));

        (await _sut.GetEstimateAsync(null))!.Units.Should().Be(51.8m);
    }

    /// <summary>An empty reservoir whose statuses without a level are more than the scan reads.</summary>
    [Fact]
    public async Task ManyCareLinkStatusesWithoutALevel_StillFindTheLastLevel()
    {
        SetupSnapshots([.. Enumerable.Range(0, 200).Select(i => new PumpSnapshot { Timestamp = Now.AddMinutes(-5 * i), Device = CareLink })]);
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-20)), Mills(Now), 0, 0, "Default"));
        _pumpSnapshots.Setup(p => p.GetLastWithLevelAsync(
                It.Is<PumpSnapshot>(s => s.Timestamp == Now), PumpLevel.Reservoir, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Reservoir = 4, Timestamp = Now.AddHours(-20), Device = CareLink });

        (await _sut.GetEstimateAsync(null))!.Units.Should().Be(4m);
    }

    [Fact]
    public async Task AZeroOfAnotherPump_IsALevel()
    {
        SetupSnapshots(
            new PumpSnapshot { Reservoir = 20, Timestamp = Now.AddMinutes(-3), Device = "loop://phone" },
            new PumpSnapshot { Reservoir = 0, Timestamp = Now.AddMinutes(-1), Device = "loop://phone" });

        (await _sut.GetEstimateAsync(null))!.Units.Should().Be(0m);
    }

    [Fact]
    public async Task OldAnchor_DepletedByBolusesAndTempBasals()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = Now.AddHours(-10) });
        SetupBoluses(MakeBolus(4), MakeBolus(2));
        // 1 U/hr for 2h = 2U
        SetupTempBasals(MakeTempBasal(rate: 1.0, start: Now.AddHours(-8), end: Now.AddHours(-6)));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(42m, IsLowerBound: false, IsEstimated: true, IsUpperBound: true, Floor: 34m));
    }

    /// <summary>
    /// 3 U over two hours on a 1.0 U/h schedule, with the pump's reading an hour in: 1.5 U of it and 1 U of the
    /// schedule left the reservoir since, whether one source reports it or two.
    /// </summary>
    [Theory]
    [InlineData(true, true, 120.0)]
    [InlineData(true, false, 120.0)]
    [InlineData(false, true, 120.0)]
    [InlineData(true, true, null)]
    [InlineData(true, true, 7200.0)]
    public async Task AnAnchorInsideAnExtendedBolus_CountsThePartGivenSince(bool asBolus, bool asTempBasal, double? length)
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = Now.AddHours(-1) });
        SetupSegments(new BasalSegment(Mills(Now.AddDays(-3)), Mills(Now.AddDays(1)), 1.0, 1.0, "Default"));
        PumpDeliveryStores.HoldBoluses(_boluses, asBolus
            ? [new Bolus { Insulin = 3, BolusType = Core.Models.V4.BolusType.Square, Duration = length, DataSource = "glooko-connector", Timestamp = Now.AddHours(-2) }]
            : []);
        PumpDeliveryStores.HoldTempBasals(_tempBasals, asTempBasal
            ? [new TempBasal { StartTimestamp = Now.AddHours(-2), EndTimestamp = Now, Rate = 2.5, Origin = TempBasalOrigin.ExtendedBolus, Device = "openaps://AndroidAPS" }]
            : []);

        (await _sut.GetEstimateAsync(null))!.Units.Should().Be(47.5m);
    }

    [Fact]
    public async Task ARunningExtendedBolus_TakesOnlyWhatItHasGiven()
    {
        var read = Now.AddMinutes(-90);
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = read });
        SetupSegments(new BasalSegment(Mills(read), Mills(Now), 0, 0, "Default"));
        PumpDeliveryStores.HoldBoluses(
            _boluses, new Bolus { Timestamp = Now.AddHours(-1), Insulin = 6, ImmediateInsulin = 2, BolusType = BolusType.Dual, Duration = 240 });

        (await _sut.GetEstimateAsync(null))!.Units.Should().Be(47m);
    }

    [Theory]
    [InlineData(1e300)]
    [InlineData(double.PositiveInfinity)]
    public async Task ALevelNoReservoirHolds_IsPassedOver(double level)
    {
        SetupSnapshots(
            new PumpSnapshot { Reservoir = level, Timestamp = Now.AddMinutes(-1) },
            new PumpSnapshot { Reservoir = level, ReservoirDisplay = "50+U", Timestamp = Now.AddMinutes(-2) },
            new PumpSnapshot { Reservoir = 42.5, Timestamp = Now.AddMinutes(-3) });
        SetupSegments(new BasalSegment(Mills(Now.AddMinutes(-3)), Mills(Now), 0.5, 0.5, "Default"));

        (await _sut.GetEstimateAsync(null))!.Units.Should().Be(42.5m);
    }

    [Fact]
    public async Task ABolusNoPumpCanGive_LeavesTheLevelUnknown_NotEmpty()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = Now.AddHours(-10) });
        SetupBoluses(MakeBolus(1e300));

        (await _sut.GetEstimateAsync(null)).Should().BeNull();
    }

    [Fact]
    public async Task ATempBasalNoPumpCanRun_CountsAsOneOfUnknownRate()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = Now.AddHours(-10) });
        SetupTempBasals(MakeTempBasal(rate: 1e300, start: Now.AddHours(-8), end: Now.AddHours(-6)));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate!.IsUpperBound.Should().BeTrue();
        estimate.Units.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task ALiveEstimate_ReadsNoSnapshotDatedPastWhatAWrongClockExplains()
    {
        await _sut.GetEstimateAsync(null);

        _pumpSnapshots.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), Now + FutureDatedReadings.Margin, null, null,
            It.IsAny<int>(), 0, true, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task ABolusAtTheInstantOfTheReading_IsAlreadyInIt()
    {
        var read = Now.AddMinutes(-30);
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = read });
        SetupSegments(new BasalSegment(Mills(read), Mills(Now), 0, 0, "Default"));
        PumpDeliveryStores.HoldBoluses(
            _boluses, new Bolus { Timestamp = read, Insulin = 5 }, new Bolus { Timestamp = read.AddMinutes(10), Insulin = 2 });

        (await _sut.GetEstimateAsync(null))!.Units.Should().Be(48m);
    }

    /// <summary>A status with no level is newest, and a reading from before a refill is older.</summary>
    [Fact]
    public async Task TheNewestReadingWithALevel_IsTheOneCountedFrom()
    {
        SetupSnapshots(
            new PumpSnapshot { Reservoir = null, Timestamp = Now.AddMinutes(-1) },
            new PumpSnapshot { Reservoir = 42.5, Timestamp = Now.AddMinutes(-3) },
            new PumpSnapshot { Reservoir = 150, Timestamp = Now.AddDays(-2) });
        SetupSegments(new BasalSegment(Mills(Now.AddDays(-2)), Mills(Now), 0, 0, "Default"));

        (await _sut.GetEstimateAsync(null))!.Units.Should().Be(42.5m);
        _pumpSnapshots.Verify(r => r.GetAsync(
            Now.AddDays(-14), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, true, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task CappedReadingsOnly_ReturnsLowerBound()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, ReservoirDisplay = "50+U", Timestamp = Now.AddMinutes(-5) });

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(50m, IsLowerBound: true, IsEstimated: false, IsUpperBound: false, Floor: null));
    }

    [Fact]
    public async Task NewerCappedReading_FloorsALowerEstimate()
    {
        SetupSnapshots(
            new PumpSnapshot { Reservoir = 50, ReservoirDisplay = "50+U", Timestamp = Now.AddMinutes(-5) },
            new PumpSnapshot { Reservoir = 60, Timestamp = Now.AddHours(-12) });
        SetupBoluses(MakeBolus(15));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(50m, IsLowerBound: true, IsEstimated: false, IsUpperBound: false, Floor: null));
    }

    [Fact]
    public async Task NewerCappedReading_BelowEstimate_KeepsEstimate()
    {
        SetupSnapshots(
            new PumpSnapshot { Reservoir = 50, ReservoirDisplay = "50+U", Timestamp = Now.AddMinutes(-5) },
            new PumpSnapshot { Reservoir = 80, Timestamp = Now.AddHours(-12) });
        SetupBoluses(MakeBolus(10));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(70m, IsLowerBound: false, IsEstimated: true, IsUpperBound: true, Floor: null));
    }

    [Fact]
    public async Task NoTempBasalsOrAlgorithmBoluses_FallsBackToScheduledBasal()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupBoluses(MakeBolus(2));
        // 1.0 U/hr over 10h = 10U scheduled
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-10)), Mills(Now), 1.0, 1.0, "Default"));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(88m, IsLowerBound: false, IsEstimated: true, IsUpperBound: false, Floor: null));
    }

    [Fact]
    public async Task ScheduledFallback_LeavesOutSuspendedTime()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-10)), Mills(Now), 1.0, 1.0, "Default"));
        var withoutSuspension = await _sut.GetEstimateAsync(null);

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(Mills(Now.AddHours(-5)), Mills(Now.AddHours(-4))));
        var withSuspension = await _sut.GetEstimateAsync(null);

        withoutSuspension!.Units.Should().Be(90m);
        withSuspension!.Units.Should().Be(91m);
    }

    [Fact]
    public async Task ScheduledFallback_SuspensionStillOpen_LeavesOutTimeUpToNow()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-10)), Mills(Now), 1.0, 1.0, "Default"));
        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(Mills(Now.AddHours(-2)), null));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate!.Units.Should().Be(92m);
    }

    [Fact]
    public async Task ScheduledFallback_ScalesTheScheduleByAnOverrideInForce()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-10)), Mills(Now), 1.0, 1.0, "Default"));
        MockStateSpans.Hold(_stateSpans, new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = "Override",
            StartTimestamp = Now.AddHours(-4),
            EndTimestamp = Now.AddHours(-2),
            Metadata = new Dictionary<string, object> { ["multiplier"] = 2.0 },
        });

        var estimate = await _sut.GetEstimateAsync(null);

        estimate!.Units.Should().Be(88m);
    }

    [Fact]
    public async Task ScheduledFallback_WithNoSchedule_DepletesNothingAndIsMarkedEstimated()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(100m, IsLowerBound: false, IsEstimated: true, IsUpperBound: true, Floor: null));
    }

    [Fact]
    public async Task ScheduledFallback_WithAScheduleTheWholeWay_IsEstimatedOnceItCountsAnyDelivery()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-10)), Mills(Now), 0, 0, "Default"));
        SetupBoluses(MakeBolus(0.05));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate!.IsEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task TheV4Endpoint_WithNoSchedule_SaysTheEstimateIsNotExact()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });

        var result = await new ReservoirController(_sut).GetEstimate();

        ((OkObjectResult)result.Result!).Value.Should().BeEquivalentTo(new ReservoirEstimateResponse
        {
            Found = true,
            Units = 100m,
            IsLowerBound = false,
            IsEstimated = true,
        });
    }

    [Fact]
    public async Task ScheduledFallback_WithASchedulePartOfTheWay_CountsItAndIsMarkedEstimated()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-10)), Mills(Now.AddHours(-9)), 0.01, 0.01, "Default"));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(100m, IsLowerBound: false, IsEstimated: true, IsUpperBound: true, Floor: null));
    }

    [Fact]
    public async Task ScheduledFallback_WithAScheduleTheWholeWay_IsExactWhenItDeliversNothing()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-10)), Mills(Now), 0, 0, "Default"));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(100m, IsLowerBound: false, IsEstimated: false, IsUpperBound: false, Floor: null));
    }

    [Fact]
    public async Task AidPump_TempsSeparatedByScheduledTime_CountsTheScheduleBetweenThem()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-4) });
        SetupBoluses(new Bolus { Insulin = 0.5, Kind = BolusKind.Algorithm, Timestamp = Now.AddHours(-4).AddSeconds(1) });
        // 2 U over the first temp, nothing over the zero temp, and 1 U/hr for the two hours between and after them
        SetupTempBasals(
            MakeTempBasal(rate: 2.0, start: Now.AddHours(-4), end: Now.AddHours(-3)),
            MakeTempBasal(rate: 0, start: Now.AddHours(-2), end: Now.AddHours(-1)));
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-4)), Mills(Now), 1.0, 1.0, "Default"));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(95.5m, IsLowerBound: false, IsEstimated: true, IsUpperBound: false, Floor: null));
    }

    [Fact]
    public async Task AidPump_CountsNoScheduleBeforeItsFirstTemp()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-4) });
        // Nothing for the hour before the temp, 2 U over it, then 1 U/hr for the last two hours
        SetupTempBasals(MakeTempBasal(rate: 2.0, start: Now.AddHours(-3), end: Now.AddHours(-2)));
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-4)), Mills(Now), 1.0, 1.0, "Default"));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(
            new ReservoirEstimate(96m, IsLowerBound: false, IsEstimated: true, IsUpperBound: true, Floor: 94m),
            "the loop may have delivered in the hour before its first record");
    }

    [Fact]
    public async Task AidPump_AnAlgorithmBolusBeforeTheAnchor_CountsTheScheduleFromTheAnchorOn()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-4) });
        PumpDeliveryStores.HoldBoluses(
            _boluses,
            new Bolus { Insulin = 0.5, Kind = BolusKind.Algorithm, Timestamp = Now.AddHours(-5) },
            new Bolus { Insulin = 0.5, Kind = BolusKind.Algorithm, Timestamp = Now.AddHours(-1) });
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-4)), Mills(Now), 1.0, 1.0, "Default"));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(
            new ReservoirEstimate(95.5m, IsLowerBound: false, IsEstimated: true, IsUpperBound: false, Floor: null),
            "the loop ran before the anchor, so all four hours are known");
    }

    [Fact]
    public async Task NonAidPump_AManualBolus_CountsTheScheduleBeforeIt()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-4) });
        SetupBoluses(new Bolus { Insulin = 2, Kind = BolusKind.Manual, Timestamp = Now.AddHours(-2) });
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-4)), Mills(Now), 1.0, 1.0, "Default"));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate!.Units.Should().Be(94m);
    }

    [Fact]
    public async Task AidPump_ASuspensionBetweenTemps_CountsNoScheduleForIt()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-4) });
        SetupTempBasals(MakeTempBasal(rate: 2.0, start: Now.AddHours(-4), end: Now.AddHours(-3)));
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-4)), Mills(Now), 1.0, 1.0, "Default"));
        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(Mills(Now.AddHours(-3)), Mills(Now.AddHours(-1))));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate!.Units.Should().Be(97m);
    }

    [Fact]
    public async Task AidPump_WithNoScheduleBetweenTemps_CountsNothingForThatTimeAndIsMarkedEstimated()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = Now.AddHours(-2) });
        SetupTempBasals(MakeTempBasal(rate: 0.01, start: Now.AddHours(-2), end: Now.AddHours(-1)));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(50m, IsLowerBound: false, IsEstimated: true, IsUpperBound: true, Floor: 49.9m));
    }

    [Fact]
    public async Task AidPump_WithTempsTheWholeWay_IsNotMarkedEstimatedForTheSchedule()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = Now.AddHours(-2) });
        SetupTempBasals(MakeTempBasal(rate: 0.01, start: Now.AddHours(-2), end: Now));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(50m, IsLowerBound: false, IsEstimated: false, IsUpperBound: false, Floor: null));
    }

    [Fact]
    public async Task TempBasalDeclaredEndInFuture_CountsOnlyDeliveredPortion()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = Now.AddHours(-2) });
        // 2 U/hr declared until 1h from now; only the elapsed 1h (2U) has been delivered
        SetupTempBasals(MakeTempBasal(rate: 2.0, start: Now.AddHours(-1), end: Now.AddHours(1)));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(48m, IsLowerBound: false, IsEstimated: true, IsUpperBound: true, Floor: 46m));
    }

    [Fact]
    public async Task TempBasalStraddlingWindowStart_CountsInWindowPortion_AndTheScheduleOnlyAfterIt()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = Now.AddHours(-2) });
        // Started 3h before the anchor; 1 U/hr, ends 1h after the anchor → 1U in-window
        SetupTempBasals(MakeTempBasal(rate: 1.0, start: Now.AddHours(-5), end: Now.AddHours(-1)));
        // 5 U/hr for the hour after the temp ends, none under it
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-2)), Mills(Now), 5.0, 5.0, "Default"));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(44m, IsLowerBound: false, IsEstimated: true, IsUpperBound: false, Floor: null));
    }

    [Fact]
    public async Task DeliveryExceedingAnchor_ClampsToZero()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 5, Timestamp = Now.AddHours(-10) });
        SetupBoluses(MakeBolus(8));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(0m, IsLowerBound: false, IsEstimated: true, IsUpperBound: true, Floor: null));
    }

    [Fact]
    public async Task SnapshotFetchAtScanLimit_LogsTruncationWarning()
    {
        // 200 snapshots (the scan limit) — the fetch was likely truncated.
        var snapshots = Enumerable.Range(0, 200)
            .Select(i => new PumpSnapshot { Reservoir = i == 0 ? 42.0 : null, Timestamp = Now.AddMinutes(-i) })
            .ToArray();
        SetupSnapshots(snapshots);

        await _sut.GetEstimateAsync(null);

        _logger.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task BolusFetchAtRecordLimit_LogsTruncationWarning()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = Now.AddHours(-10) });
        SetupBoluses(Enumerable.Range(0, 5000).Select(_ => MakeBolus(0.001)).ToArray());

        await _sut.GetEstimateAsync(null);

        _logger.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task TempBasalFetchAtRecordLimit_LogsTruncationWarning()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = Now.AddHours(-10) });
        SetupTempBasals(Enumerable.Range(0, 5000)
            .Select(i => MakeTempBasal(rate: 0.1, start: Now.AddHours(-9).AddSeconds(i), end: Now.AddHours(-9).AddSeconds(i + 1)))
            .ToArray());

        await _sut.GetEstimateAsync(null);

        _logger.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task FetchesBelowLimits_LogNoWarning()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 50, Timestamp = Now.AddHours(-10) });
        SetupBoluses(MakeBolus(4));
        SetupTempBasals(MakeTempBasal(rate: 1.0, start: Now.AddHours(-8), end: Now.AddHours(-6)));

        await _sut.GetEstimateAsync(null);

        _logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task UpperBound_FloorIsTheEstimateLessTheMaxBasalSettingOverTheUncountedTime()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        // 3 U/hr from the anchor until an hour ago: 27 U counted, the last hour uncounted
        SetupTempBasals(MakeTempBasal(rate: 3.0, start: Now.AddHours(-10), end: Now.AddHours(-1)));
        SetupMaxBasalSetting(2.0);

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(73m, IsLowerBound: false, IsEstimated: true, IsUpperBound: true, Floor: 71m));
    }

    [Fact]
    public async Task UpperBound_WithNoMaxBasalSetting_FloorUsesTheHighestTempBasalRateOfTheLastWeek()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupTempBasals(
            MakeTempBasal(rate: 1.0, start: Now.AddHours(-10), end: Now.AddHours(-5)),
            MakeTempBasal(rate: 3.0, start: Now.AddHours(-5), end: Now.AddHours(-1)));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate!.Floor.Should().Be(80m);
        _tempBasals.Verify(r => r.GetAsync(
            Now.AddDays(-7), Now, null, null, It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task UpperBound_FloorLeavesOutTheRateOfATempShorterThanAMinute()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupTempBasals(
            MakeTempBasal(rate: 1080, start: Now.AddDays(-2), end: Now.AddDays(-2).AddSeconds(1)),
            MakeTempBasal(rate: 1.0, start: Now.AddHours(-10), end: Now.AddHours(-5)),
            MakeTempBasal(rate: 3.0, start: Now.AddHours(-5), end: Now.AddHours(-1)));

        (await _sut.GetEstimateAsync(null))!.Floor.Should().Be(80m);
    }

    [Fact]
    public async Task UpperBound_WithNoBasalRateKnown_HasNoFloor()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });

        var estimate = await _sut.GetEstimateAsync(null);

        estimate!.IsUpperBound.Should().BeTrue();
        estimate.Floor.Should().BeNull();
    }

    [Fact]
    public async Task UpperBound_FloorIsNotBelowZero()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 5, Timestamp = Now.AddHours(-10) });
        SetupMaxBasalSetting(1.0);

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(5m, IsLowerBound: false, IsEstimated: true, IsUpperBound: true, Floor: 0m));
    }

    [Fact]
    public async Task UpperBound_RoundsTheBoundUpAndTheFloorDown()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupBoluses(MakeBolus(0.06));
        SetupMaxBasalSetting(0.206);

        var estimate = await _sut.GetEstimateAsync(null);

        // 99.94 U less 0.206 U/hr over 10 h is 97.88 U
        estimate.Should().Be(new ReservoirEstimate(100m, IsLowerBound: false, IsEstimated: true, IsUpperBound: true, Floor: 97.8m));
    }

    [Fact]
    public async Task UpperBound_FloorUsesTheMaxBasalSettingInForceAtTheAsOfTime()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupMaxBasalSettings(at => at >= Now.AddHours(-1) ? 2.0 : 1.0);

        var now = await _sut.GetEstimateAsync(null);
        var fiveHoursAgo = await _sut.GetEstimateAsync(Now.AddHours(-5));

        // 10 h uncounted at 2 U/hr, and 5 h at 1 U/hr
        now!.Floor.Should().Be(80m);
        fiveHoursAgo!.Floor.Should().Be(95m);
    }

    [Fact]
    public async Task UpperBound_BeforeTheProfilesFirstVersion_FloorUsesTheNewestMaxBasalSetting()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        _therapySettings
            .Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new TherapySettings { Timestamp = Now.AddDays(2), LoopSettings = new LoopProfileSettings { MaximumBasalRatePerHour = 3.0 } },
                new TherapySettings { Timestamp = Now.AddDays(1), LoopSettings = new LoopProfileSettings { MaximumBasalRatePerHour = 1.0 } },
            ]);

        var estimate = await _sut.GetEstimateAsync(null);

        estimate!.Floor.Should().Be(70m, "10 h uncounted at the newest version's 3 U/hr");
    }

    [Fact]
    public async Task UpperBound_AMaxBasalSettingOfZeroGivesNoFloor()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupMaxBasalSetting(0);

        var estimate = await _sut.GetEstimateAsync(null);

        estimate!.IsUpperBound.Should().BeTrue();
        estimate.Floor.Should().BeNull();
    }

    [Fact]
    public async Task UpperBound_AWeekOfZeroTempBasalsGivesNoFloor()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        var suspend = MakeTempBasal(rate: 1.5, start: Now.AddHours(-10), end: Now.AddHours(-5));
        suspend.Origin = TempBasalOrigin.Suspended;
        SetupTempBasals(suspend, MakeTempBasal(rate: 0, start: Now.AddHours(-5), end: Now.AddHours(-1)));

        var estimate = await _sut.GetEstimateAsync(null);

        estimate!.IsUpperBound.Should().BeTrue();
        estimate.Floor.Should().BeNull();
    }

    [Fact]
    public async Task AnExactEstimate_HasNoFloor()
    {
        SetupSnapshots(new PumpSnapshot { Reservoir = 100, Timestamp = Now.AddHours(-10) });
        SetupSegments(new BasalSegment(Mills(Now.AddHours(-10)), Mills(Now), 1.0, 1.0, "Default"));
        SetupMaxBasalSetting(2.0);

        var estimate = await _sut.GetEstimateAsync(null);

        estimate.Should().Be(new ReservoirEstimate(90m, IsLowerBound: false, IsEstimated: true, IsUpperBound: false, Floor: null));
    }

    private void SetupMaxBasalSetting(double unitsPerHour) => SetupMaxBasalSettings(_ => unitsPerHour);

    private void SetupMaxBasalSettings(Func<DateTime, double> inForceAt) =>
        _therapySettings
            .Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 14)
                .Select(h => new TherapySettings
                {
                    Timestamp = Now.AddHours(-h * 6),
                    LoopSettings = new LoopProfileSettings { MaximumBasalRatePerHour = inForceAt(Now.AddHours(-h * 6)) },
                })
                .ToArray());

    private static long Mills(DateTime at) => new DateTimeOffset(at, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static Bolus MakeBolus(double insulin) => new() { Insulin = insulin, Kind = BolusKind.Manual, Timestamp = Now.AddMinutes(-1) };

    private static TempBasal MakeTempBasal(double rate, DateTime start, DateTime end) => new()
    {
        Rate = rate,
        StartTimestamp = start,
        EndTimestamp = end,
    };

    private void SetupSnapshots(params PumpSnapshot[] snapshots) =>
        _pumpSnapshots
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshots.OrderByDescending(s => s.Timestamp).ToArray());

    private void SetupBoluses(params Bolus[] boluses)
    {
        _boluses
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), 0, false, It.IsAny<BolusKind?>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(boluses);
        _boluses
            .Setup(r => r.GetAlgorithmTimesAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(boluses.Where(b => b.Kind == BolusKind.Algorithm).Select(b => b.Timestamp).ToList());
    }

    private void SetupTempBasals(params TempBasal[] tempBasals) =>
        _tempBasals
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tempBasals);

    private void SetupSegments(params BasalSegment[] segments) =>
        _basalSegments
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(segments.ToAsyncEnumerable());
}
