using Nocturne.Infrastructure.Data.Services;
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.ChartData;
using Nocturne.API.Services.ChartData.Stages;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.ChartData.Stages;

public class DataFetchStageTests
{
    // Common test timestamps: 24-hour window
    private const long StartTime = 1700000000000L;
    private const long EndTime = 1700086400000L;
    private static readonly IobCobSeriesWindow SeriesWindow = new(StartTime, EndTime, 5 * 60 * 1000L);

    private readonly Mock<ISensorGlucoseRepository> _mockSensorGlucoseRepo = new();
    private readonly Mock<IBolusRepository> _mockBolusRepo = new();
    private readonly Mock<ICarbIntakeRepository> _mockCarbIntakeRepo = new();
    private readonly Mock<IBGCheckRepository> _mockBgCheckRepo = new();
    private readonly Mock<IDeviceEventRepository> _mockDeviceEventRepo = new();
    private readonly Mock<ITempBasalRepository> _mockTempBasalRepo = new();
    private readonly Mock<IApsSnapshotRepository> _mockApsSnapshotRepo = new();
    private readonly Mock<IPumpSnapshotRepository> _mockPumpSnapshotRepo = new();
    private readonly Mock<IStateSpanRepository> _mockStateSpanRepo;
    private readonly Mock<IProfileActivationResolver> _mockProfileActivations = MockProfileActivations.None();
    private readonly Mock<ISystemEventRepository> _mockSystemEventRepo;
    private readonly Mock<ITrackerRepository> _mockTrackerRepo;
    private readonly Mock<IBasalInjectionRepository> _mockBasalInjectionRepo = new();
    private readonly Mock<IHeartRateService> _mockHeartRateService = new();
    private readonly Mock<IStepCountService> _mockStepCountService = new();
    private readonly Mock<IFluidIntakeService> _mockFluidIntakeService = new();
    private readonly Mock<ISleepService> _mockSleepService = new();
    private readonly DataFetchStage _stage;

    public DataFetchStageTests()
    {
        _mockStateSpanRepo = new Mock<IStateSpanRepository>();
        _mockSystemEventRepo = new Mock<ISystemEventRepository>();
        _mockTrackerRepo = new Mock<ITrackerRepository>();

        SetupDefaultMocks();

        _stage = CreateStage(new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(EndTime)));
    }

    private DataFetchStage CreateStage(TimeProvider now) =>
        new(
            _mockSensorGlucoseRepo.Object,
            _mockBolusRepo.Object,
            _mockCarbIntakeRepo.Object,
            _mockBgCheckRepo.Object,
            _mockDeviceEventRepo.Object,
            _mockTempBasalRepo.Object,
            _mockApsSnapshotRepo.Object,
            _mockPumpSnapshotRepo.Object,
            _mockStateSpanRepo.Object,
            ExtendedBolusSchedules.Of(Nocturne.Tests.Shared.Mocks.MockBasalSegments.None().Object),
            _mockProfileActivations.Object,
            _mockSystemEventRepo.Object,
            _mockTrackerRepo.Object,
            _mockBasalInjectionRepo.Object,
            NullLogger<DataFetchStage>.Instance,
            _mockHeartRateService.Object,
            _mockStepCountService.Object,
            _mockFluidIntakeService.Object,
            _mockSleepService.Object,
            now
        );

    private void SetupDefaultMocks()
    {
        // ISensorGlucoseRepository.GetAsync
        _mockSensorGlucoseRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(Array.Empty<SensorGlucose>());

        _mockBolusRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Bolus>());

        _mockCarbIntakeRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<CarbIntake>());

        _mockBgCheckRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<BGCheck>());

        _mockDeviceEventRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<Guid?>(), It.IsAny<IReadOnlyCollection<DeviceEventType>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<DeviceEvent>());

        _mockTempBasalRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TempBasal>());

        // IApsSnapshotRepository.GetIobCobPointsAsync
        _mockApsSnapshotRepo
            .Setup(r => r.GetIobCobPointsAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ApsIobCobPoint>());

        // IBasalInjectionRepository.GetAsync
        _mockBasalInjectionRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<BasalInjection>());

        var emptyStateSpans = new Dictionary<StateSpanCategory, List<StateSpan>>
        {
            [StateSpanCategory.PumpMode] = [],
            [StateSpanCategory.Profile] = [],
            [StateSpanCategory.Override] = [],
            [StateSpanCategory.Exercise] = [],
            [StateSpanCategory.Illness] = [],
            [StateSpanCategory.Travel] = [],
        };

        _mockStateSpanRepo
            .Setup(r => r.GetByCategories(
                It.IsAny<IEnumerable<StateSpanCategory>>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(emptyStateSpans);

        _mockSystemEventRepo
            .Setup(r => r.GetSystemEventsAsync(
                It.IsAny<SystemEventType?>(),
                It.IsAny<SystemEventCategory?>(),
                It.IsAny<long?>(),
                It.IsAny<long?>(),
                It.IsAny<string?>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SystemEvent>());

        _mockTrackerRepo
            .Setup(r => r.GetAllDefinitionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TrackerDefinition>());

        _mockTrackerRepo
            .Setup(r => r.GetActiveInstancesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TrackerInstance>());

        _mockHeartRateService
            .Setup(s => s.GetHeartRatesByDateRangeAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<HeartRate>());

        _mockStepCountService
            .Setup(s => s.GetStepCountsByDateRangeAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<StepCount>());

        _mockSleepService
            .Setup(s => s.GetSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<SleepSessionType?>(), It.IsAny<SleepSource?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SleepSession>());

    }

    [Fact]
    public async Task ExecuteAsync_AnExtendedBolusStillRunningAtTheReadStart_IsAmongTheBoluses()
    {
        var context = new ChartDataContext { StartTime = StartTime, EndTime = EndTime, IntervalMinutes = 5 };
        var running = new Bolus { Insulin = 6 };
        _mockBolusRepo
            .Setup(r => r.GetExtendedRunningAtAsync(context.SeriesWindow.InsulinReadStart.ToUtcDateTime(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([running]);

        (await _stage.ExecuteAsync(context, CancellationToken.None)).BolusList.Should().Equal(running);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsBolusesAndCarbsFromADayBeforeTheChart_UnderTheLimitOfTheSeries()
    {
        await _stage.ExecuteAsync(
            new ChartDataContext { StartTime = StartTime, EndTime = EndTime, IntervalMinutes = 5 }, CancellationToken.None);

        var start = StartTime.ToUtcDateTime();
        _mockBolusRepo.Verify(r => r.GetAsync(
            start.AddHours(-24), EndTime.ToUtcDateTime(), null, null, SeriesWindow.TreatmentLimit, 0, true,
            It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockCarbIntakeRepo.Verify(r => r.GetAsync(
            start.AddHours(-24), EndTime.ToUtcDateTime(), null, null, SeriesWindow.TreatmentLimit, 0, true,
            It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_FetchesAllRepositoriesAndPopulatesContext()
    {
        // Arrange
        var inputContext = new ChartDataContext
        {
            StartTime = StartTime,
            EndTime = EndTime,
            IntervalMinutes = 5,
        };

        // Act
        var result = await _stage.ExecuteAsync(inputContext, CancellationToken.None);

        // Assert — all collections are non-null
        result.SensorGlucoseList.Should().NotBeNull();
        result.BolusList.Should().NotBeNull();
        result.DisplayBoluses.Should().NotBeNull();
        result.CarbIntakeList.Should().NotBeNull();
        result.DisplayCarbIntakes.Should().NotBeNull();
        result.BgCheckList.Should().NotBeNull();
        result.DeviceEventList.Should().NotBeNull();
        result.TempBasalList.Should().NotBeNull();
        result.SystemEvents.Should().NotBeNull();
        result.Trackers.Should().NotBeNull();
        result.RunningTrackers.Should().NotBeNull();
        result.StateSpans.Should().NotBeNull();

        // Assert — all 6 state span categories are present in the result
        result.StateSpans.Should().ContainKey(StateSpanCategory.PumpMode);
        result.StateSpans.Should().ContainKey(StateSpanCategory.Profile);
        result.StateSpans.Should().ContainKey(StateSpanCategory.Override);
        result.StateSpans.Should().ContainKey(StateSpanCategory.Exercise);
        result.StateSpans.Should().ContainKey(StateSpanCategory.Illness);
        result.StateSpans.Should().ContainKey(StateSpanCategory.Travel);

        // Assert — request parameters are preserved unchanged
        result.StartTime.Should().Be(StartTime);
        result.EndTime.Should().Be(EndTime);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsTheNewestReadingWithAValueWithinFortyFiveMinutesBeforeTheWindowForTheGapJudgement()
    {
        var before = new SensorGlucose { Id = Guid.NewGuid(), Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime - 3_600_000).UtcDateTime, Mgdl = 110 };
        _mockSensorGlucoseRepo
            .Setup(r => r.GetLatestUsableAsync(
                DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime.AddMinutes(-45), DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime,
                null, GlucoseStreams.Canonical, It.IsAny<CancellationToken>()))
            .ReturnsAsync(before);

        var result = await _stage.ExecuteAsync(
            new ChartDataContext { StartTime = StartTime, EndTime = EndTime, IntervalMinutes = 5 },
            CancellationToken.None);

        result.SensorGlucoseBefore.Should().BeSameAs(before);
    }

    [Fact]
    public async Task ExecuteAsync_LeavesOutTheReadingsWithoutAValue_MarkedInvalidOrNot()
    {
        SensorGlucose At(int minute, double mgdl, SensorGlucoseQuality? quality = null) => new()
        {
            Id = Guid.NewGuid(),
            Timestamp = StartTime.ToUtcDateTime().AddMinutes(minute),
            Mgdl = mgdl,
            Quality = quality,
        };
        _mockSensorGlucoseRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync([
                At(0, 110), At(5, 0), At(10, 50, SensorGlucoseQuality.Invalid), At(15, 0, SensorGlucoseQuality.Invalid),
            ]);

        var result = await _stage.ExecuteAsync(
            new ChartDataContext { StartTime = StartTime, EndTime = EndTime, IntervalMinutes = 5 }, CancellationToken.None);

        result.SensorGlucoseList.Select(r => r.Mgdl).Should().Equal(110);
        result.InvalidSensorGlucoseList.Select(r => r.Mgdl).Should().Equal(50);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsTheNewestStatusOfThePumpItself()
    {
        var reported = new PumpSnapshot { Id = Guid.NewGuid() };
        _mockPumpSnapshotRepo
            .Setup(r => r.GetLatestFromPumpAsync(
                DateTimeOffset.FromUnixTimeMilliseconds(EndTime).UtcDateTime, It.IsAny<CancellationToken>()))
            .ReturnsAsync(reported);

        var result = await _stage.ExecuteAsync(
            new ChartDataContext { StartTime = StartTime, EndTime = EndTime, IntervalMinutes = 5 },
            CancellationToken.None);

        result.LatestPumpSnapshot.Should().BeSameAs(reported);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsPumpModeLoopSuspensionOverrideTemporaryTargetDataExclusionAndTheDrawnActivityCategories()
    {
        var inputContext = new ChartDataContext
        {
            StartTime = StartTime,
            EndTime = EndTime,
            IntervalMinutes = 5,
        };

        await _stage.ExecuteAsync(inputContext, CancellationToken.None);

        _mockStateSpanRepo.Verify(r => r.GetByCategories(
            It.Is<IEnumerable<StateSpanCategory>>(c => c.OrderBy(x => x).SequenceEqual(
                new[] { StateSpanCategory.PumpMode, StateSpanCategory.Override, StateSpanCategory.TemporaryTarget, StateSpanCategory.LoopSuspension, StateSpanCategory.DataExclusion }
                    .Concat(StateSpanCategories.DrawnActivities).OrderBy(x => x))),
            It.IsAny<DateTime?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_StartsFactoryBackedReadsConcurrently()
    {
        const int factoryBackedReads = 9;
        var started = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<T> Gated<T>(T result) =>
            Task.Run(async () =>
            {
                if (Interlocked.Increment(ref started) == factoryBackedReads)
                    allStarted.SetResult();
                await allStarted.Task;
                return result;
            });

        var bolus = new Bolus { Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime + 1000).UtcDateTime };

        _mockSensorGlucoseRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .Returns(() => Gated<IEnumerable<SensorGlucose>>(Array.Empty<SensorGlucose>()));
        _mockBolusRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Gated<IEnumerable<Bolus>>(new[] { bolus }));
        _mockCarbIntakeRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Gated<IEnumerable<CarbIntake>>(Array.Empty<CarbIntake>()));
        _mockBgCheckRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => Gated<IEnumerable<BGCheck>>(Array.Empty<BGCheck>()));
        _mockDeviceEventRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<Guid?>(), It.IsAny<IReadOnlyCollection<DeviceEventType>?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Gated<IEnumerable<DeviceEvent>>(Array.Empty<DeviceEvent>()));
        _mockTempBasalRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => Gated<IEnumerable<TempBasal>>(Array.Empty<TempBasal>()));
        _mockApsSnapshotRepo
            .Setup(r => r.GetIobCobPointsAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(() => Gated<IReadOnlyList<ApsIobCobPoint>>(Array.Empty<ApsIobCobPoint>()));
        _mockBasalInjectionRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => Gated<IEnumerable<BasalInjection>>(Array.Empty<BasalInjection>()));
        _mockSleepService
            .Setup(s => s.GetSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<SleepSessionType?>(), It.IsAny<SleepSource?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => Gated<IEnumerable<SleepSession>>(Array.Empty<SleepSession>()));

        var context = new ChartDataContext
        {
            StartTime = StartTime,
            EndTime = EndTime,
            IntervalMinutes = 5,
        };

        var result = await _stage.ExecuteAsync(context, CancellationToken.None)
            .WaitAsync(Eventually.DefaultPatience);

        started.Should().Be(factoryBackedReads);
        result.BolusList.Should().ContainSingle();
        result.DisplayBoluses.Should().ContainSingle();
        result.StateSpans.Should().HaveCount(6);
    }

    [Fact]
    public async Task ExecuteAsync_NeverOverlapsScopedContextReads()
    {
        var reads = new ConcurrencyProbe();
        var pending = new ConcurrentQueue<TaskCompletionSource>();

        async Task<T> Tracked<T>(T result)
        {
            using var inFlight = reads.Enter();
            var gate = new TaskCompletionSource();
            pending.Enqueue(gate);
            await gate.Task;
            return result;
        }

        _mockStateSpanRepo
            .Setup(r => r.GetByCategories(
                It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Tracked(new Dictionary<StateSpanCategory, List<StateSpan>>()));
        _mockSystemEventRepo
            .Setup(r => r.GetSystemEventsAsync(
                It.IsAny<SystemEventType?>(), It.IsAny<SystemEventCategory?>(),
                It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => Tracked<IEnumerable<SystemEvent>>(Array.Empty<SystemEvent>()));
        _mockTrackerRepo
            .Setup(r => r.GetAllDefinitionsAsync(It.IsAny<CancellationToken>()))
            .Returns(() => Tracked<IReadOnlyList<TrackerDefinition>>(Array.Empty<TrackerDefinition>()));
        _mockTrackerRepo
            .Setup(r => r.GetActiveInstancesAsync(It.IsAny<CancellationToken>()))
            .Returns(() => Tracked<IReadOnlyList<TrackerInstance>>(Array.Empty<TrackerInstance>()));
        _mockHeartRateService
            .Setup(s => s.GetHeartRatesByDateRangeAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => Tracked<IEnumerable<HeartRate>>(Array.Empty<HeartRate>()));
        _mockStepCountService
            .Setup(s => s.GetStepCountsByDateRangeAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => Tracked<IEnumerable<StepCount>>(Array.Empty<StepCount>()));

        var run = _stage.ExecuteAsync(
            new ChartDataContext
            {
                StartTime = StartTime,
                EndTime = EndTime,
                IntervalMinutes = 5,
            },
            CancellationToken.None);

        var waited = Stopwatch.StartNew();
        while (!run.IsCompleted)
        {
            if (pending.TryDequeue(out var gate))
                gate.SetResult();
            else if (waited.Elapsed > TimeSpan.FromSeconds(30))
                throw new TimeoutException("The stage stopped starting reads.");
            else
                Thread.Yield();
        }
        await run;

        reads.Peak.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteAsync_FetchesTempBasalsFromTheSeriesReadStartAndSelectsThoseOverlappingDisplayWindow()
    {
        var beforeWindow = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime - 60 * 60 * 1000).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime - 30 * 60 * 1000).UtcDateTime,
            Rate = 3.0,
            Origin = TempBasalOrigin.Algorithm,
        };
        var runningAcrossStart = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime - 5 * 60 * 1000).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime + 25 * 60 * 1000).UtcDateTime,
            Rate = 2.0,
            Origin = TempBasalOrigin.Algorithm,
        };
        var atStart = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime + 10 * 60 * 1000).UtcDateTime,
            Rate = 1.0,
            Origin = TempBasalOrigin.Algorithm,
        };
        var inWindow = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime + 60 * 60 * 1000).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime + 90 * 60 * 1000).UtcDateTime,
            Rate = 0.5,
            Origin = TempBasalOrigin.Algorithm,
        };
        DateTime? requestedFrom = null;
        int requestedLimit = 0;
        bool requestedDescending = true;
        _mockTempBasalRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Callback<DateTime?, DateTime?, string?, string?, int, int, bool, CancellationToken>(
                (from, _, _, _, limit, _, descending, _) =>
                {
                    requestedFrom = from;
                    requestedLimit = limit;
                    requestedDescending = descending;
                })
            .ReturnsAsync([beforeWindow, runningAcrossStart, atStart, inWindow]);

        var result = await _stage.ExecuteAsync(
            new ChartDataContext
            {
                StartTime = StartTime,
                EndTime = EndTime,
                IntervalMinutes = 5,
            },
            CancellationToken.None);

        requestedFrom.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(SeriesWindow.TempBasalReadStart).UtcDateTime);
        requestedLimit.Should().Be(Nocturne.API.Services.Analytics.ChartDataService.TempBasalQueryLimit);
        requestedDescending.Should().BeFalse();
        result.TempBasalList.Should().BeEquivalentTo([beforeWindow, runningAcrossStart, atStart, inWindow]);
        result.DisplayTempBasals.Should().BeEquivalentTo([atStart, inWindow], "the temp at the window start cancels the one running across it");
    }

    [Fact]
    public async Task ExecuteAsync_ReadsAnOpenTempThatBeganTenHoursBeforeTheWindow()
    {
        var open = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime - 10 * 60 * 60 * 1000L).UtcDateTime,
            Rate = 0,
            Origin = TempBasalOrigin.Suspended,
        };
        _mockTempBasalRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, CancellationToken _) =>
                new[] { open }.Where(t => t.StartTimestamp >= from && t.StartTimestamp <= to).ToList());

        var result = await _stage.ExecuteAsync(Window(includeHealthSeries: false), CancellationToken.None);

        result.TempBasalList.Should().ContainSingle().Which.Should().BeSameAs(open);
    }

    [Fact]
    public async Task TheChartAndTheStandaloneBasalReads_AskForTempBasalsFromTheSameStart()
    {
        var starts = new List<DateTime?>();
        _mockTempBasalRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Callback<DateTime?, DateTime?, string?, string?, int, int, bool, CancellationToken>(
                (from, _, _, _, _, _, _, _) => starts.Add(from))
            .ReturnsAsync([]);
        var service = new Nocturne.API.Services.Analytics.ChartDataService(
            [], Mock.Of<IChartDataAssembler>(), Mock.Of<IBasalSeriesBuilder>(),
            _mockTempBasalRepo.Object, _mockBolusRepo.Object,
            _mockStateSpanRepo.Object,
            ExtendedBolusSchedules.Of(Nocturne.Tests.Shared.Mocks.MockBasalSegments.None().Object),
            Nocturne.API.Tests.TestDoubles.InsulinDeliveryReaders.Over(),
            new CategoryReadContext(),
            new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(EndTime)),
            NullLogger<Nocturne.API.Services.Analytics.ChartDataService>.Instance);

        await _stage.ExecuteAsync(Window(includeHealthSeries: false), CancellationToken.None);
        await service.GetBasalDeliverySpansAsync(StartTime, EndTime);

        starts.Should().HaveCount(2);
        starts[1].Should().Be(starts[0]);
    }

    [Fact]
    public async Task ExecuteAsync_WindowEndingAfterNow_DrawsARunningTempToNow()
    {
        var now = StartTime + 2 * 60 * 60 * 1000;
        var running = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime + 60 * 60 * 1000).UtcDateTime,
            Rate = 2.0,
            Origin = TempBasalOrigin.Algorithm,
        };
        _mockTempBasalRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([running]);

        var result = await CreateStage(new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(now)))
            .ExecuteAsync(Window(includeHealthSeries: false), CancellationToken.None);

        result.DisplayTempBasals.Should().ContainSingle()
            .Which.EndMills.Should().Be(now);
    }

    private const long SuspendedFrom = StartTime + 2 * 60 * 60 * 1000L;
    private const long SuspendedTo = SuspendedFrom + 60 * 60 * 1000L;

    [Fact]
    public async Task ExecuteAsync_APumpSuspensionNoTempBasalCovers_DrawsNoBasal()
    {
        MockStateSpans.Hold(_mockStateSpanRepo, MockStateSpans.Suspension(SuspendedFrom, SuspendedTo));

        var fetched = await _stage.ExecuteAsync(Window(includeHealthSeries: false), CancellationToken.None);

        fetched.DisplayTempBasals.Select(t => (t.StartMills, t.EndMills, t.Rate, t.Origin)).Should().Equal(
            (SuspendedFrom, (long?)SuspendedTo, (double?)0.0, TempBasalOrigin.Suspended));
    }

    private static IobCobComputeStage IobStage()
    {
        var therapy = new TherapySnapshot(
            3.0, 30.0, null, null, 0, null, null);
        var timelines = new Mock<ITherapyTimelineResolver>();
        timelines
            .Setup(r => r.BuildAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long from, long to, string? _, CancellationToken _) =>
                new TherapyTimeline([new TherapySegment(from, to, therapy)]));
        var basalSeries = new Mock<IBasalSeriesBuilder>();
        basalSeries
            .Setup(b => b.BuildAsync(
                It.IsAny<List<TempBasal>>(), It.IsAny<long>(), It.IsAny<long>(),
                It.IsAny<IReadOnlyList<ScaleFactorInterval>>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return new IobCobComputeStage(
            new IobCalculator(
                Mock.Of<ITherapySettingsResolver>(), Mock.Of<ISensitivityResolver>(), MockBasalSegments.None().Object,
                Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(), MockStateSpans.Empty().Object),
            Mock.Of<ICobCalculator>(), basalSeries.Object, timelines.Object, MockBasalSegments.Flat(1.0).Object,
            TestTenantCache.Create(new MemoryCache(new MemoryCacheOptions())), new CategoryReadContext(), NullLogger<IobCobComputeStage>.Instance);
    }

    private async Task<List<double>> ChartIob(StateSpan suspension, params TempBasal[] temps)
    {
        MockStateSpans.Hold(_mockStateSpanRepo, suspension);
        _mockTempBasalRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(temps);

        var fetched = await _stage.ExecuteAsync(Window(includeHealthSeries: false), CancellationToken.None);
        var computed = await IobStage().ExecuteAsync(fetched with { DefaultBasalRate = 1.0 }, CancellationToken.None);
        return [.. computed.IobSeries.Select(p => p.Value!.Value)];
    }

    [Fact]
    public async Task ExecuteAsync_APumpSuspensionNoTempBasalCovers_WithholdsTheScheduledBasalFromIob()
    {
        MockStateSpans.Hold(_mockStateSpanRepo, MockStateSpans.Suspension(SuspendedFrom, SuspendedTo));

        var fetched = await _stage.ExecuteAsync(Window(includeHealthSeries: false), CancellationToken.None);
        var computed = await IobStage().ExecuteAsync(fetched with { DefaultBasalRate = 1.0 }, CancellationToken.None);

        computed.IobSeries.Single(p => p.Timestamp == SuspendedTo).Value.Should().BeLessThan(-0.1);
    }

    [Fact]
    public async Task ExecuteAsync_APumpSuspensionLeftOpen_WithholdsTheScheduledBasalFromIobOnlyUntilALaterTempBasal()
    {
        var resumed = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(SuspendedTo).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(EndTime).UtcDateTime,
            Rate = 1.0,
            Origin = TempBasalOrigin.Algorithm,
        };

        var open = await ChartIob(MockStateSpans.Suspension(SuspendedFrom, null), resumed);
        var closed = await ChartIob(MockStateSpans.Suspension(SuspendedFrom, SuspendedTo), resumed);
        var openWithNoDelivery = await ChartIob(MockStateSpans.Suspension(SuspendedFrom, null));

        closed.Min().Should().BeLessThan(-0.1);
        open.Should().Equal(closed);
        openWithNoDelivery.Min().Should().BeLessThan(closed.Min() - 0.3);
    }

    private async Task<(long? LaneEnd, long? BasalEnd)> SuspendedLaneAndBasal(long suspendedFrom, params TempBasal[] temps)
    {
        MockStateSpans.Hold(_mockStateSpanRepo, MockStateSpans.Suspension(suspendedFrom, null));
        _mockTempBasalRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(temps);

        var fetched = await _stage.ExecuteAsync(Window(includeHealthSeries: false), CancellationToken.None);
        var mapped = await new DtoMappingStage(Mock.Of<ITreatmentFoodService>()).ExecuteAsync(fetched, CancellationToken.None);

        return (
            mapped.PumpModeSpans.Single(s => s.State == nameof(PumpModeState.Suspended)).EndMills,
            fetched.DisplayTempBasals.Single(t => t.Origin == TempBasalOrigin.Suspended).EndMills);
    }

    [Fact]
    public async Task ExecuteAsync_APumpSuspensionLeftOpen_EndsInTheLaneWhereALaterTempBasalEndsItsBasal()
    {
        var resumed = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(SuspendedTo).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(SuspendedTo + 30 * 60 * 1000L).UtcDateTime,
            Rate = 0.8,
            Origin = TempBasalOrigin.Algorithm,
        };

        (await SuspendedLaneAndBasal(SuspendedFrom, resumed)).Should().Be(((long?)SuspendedTo, (long?)SuspendedTo));
    }

    [Fact]
    public async Task ExecuteAsync_APumpSuspensionLeftOpenTwentyFourHoursAgo_EndsInTheLaneWhereTheCapEndsItsBasal()
    {
        var suspendedFrom = StartTime - 2 * 60 * 60 * 1000L;
        var cap = suspendedFrom + 24 * 60 * 60 * 1000L;

        (await SuspendedLaneAndBasal(suspendedFrom)).Should().Be(((long?)cap, (long?)cap));
    }

    [Fact]
    public async Task ExecuteAsync_APumpSuspensionStillRunning_StaysOpenInTheLaneWhileItsBasalRunsToNow()
    {
        (await SuspendedLaneAndBasal(SuspendedFrom)).Should().Be(((long?)null, (long?)EndTime));
    }

    [Fact]
    public async Task ExecuteAsync_WithHealthSeries_LoadsHeartRateAndSteps()
    {
        _mockHeartRateService
            .Setup(s => s.GetHeartRatesByDateRangeAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new HeartRate { Mills = StartTime, Bpm = 70 }]);
        _mockStepCountService
            .Setup(s => s.GetStepCountsByDateRangeAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StepCount { Mills = StartTime, Metric = 120 }]);

        var result = await _stage.ExecuteAsync(Window(includeHealthSeries: true), CancellationToken.None);

        result.HeartRateList.Should().ContainSingle();
        result.StepCountList.Should().ContainSingle();
    }

    [Fact]
    public async Task ExecuteAsync_WithoutHealthSeries_NeverQueriesHeartRateOrSteps()
    {
        var result = await _stage.ExecuteAsync(Window(includeHealthSeries: false), CancellationToken.None);

        result.HeartRateList.Should().BeEmpty();
        result.StepCountList.Should().BeEmpty();
        _mockHeartRateService.Verify(
            s => s.GetHeartRatesByDateRangeAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        _mockStepCountService.Verify(
            s => s.GetStepCountsByDateRangeAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsTheCanonicalStream_AndSetsInvalidReadingsApart()
    {
        SensorGlucose At(int minutes, double mgdl, SensorGlucoseQuality? quality) => new()
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime + minutes * 60_000L).UtcDateTime,
            Mgdl = mgdl,
            Quality = quality,
        };
        _mockSensorGlucoseRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical))
            .ReturnsAsync([
                At(10, 120, null),
                At(5, 45, SensorGlucoseQuality.Invalid),
                At(0, 110, SensorGlucoseQuality.Uncertain),
            ]);

        var result = await _stage.ExecuteAsync(Window(includeHealthSeries: false), CancellationToken.None);

        result.SensorGlucoseList.Select(r => r.Mgdl).Should().Equal(120, 110);
        result.InvalidSensorGlucoseList.Should().ContainSingle().Which.Mgdl.Should().Be(45);
    }

    private static ChartDataContext Window(bool includeHealthSeries) => new()
    {
        StartTime = StartTime,
        EndTime = EndTime,
        IntervalMinutes = 5,
        IncludeHealthSeries = includeHealthSeries,
    };
}
