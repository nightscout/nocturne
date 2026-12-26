using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Profiles.Resolvers;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.API.Services.ChartData;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>What the Loop Analysis pages read around a range: now, and the AID evidence of the open-loop mask.</summary>
public class LoopAnalysisServiceReadTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTime From = new(2026, 6, 9, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = From.AddDays(1);

    private readonly Mock<ITempBasalRepository> _tempBasals = new();
    private readonly Mock<IBolusRepository> _boluses = new();
    private readonly Mock<ICarbIntakeRepository> _carbs = new();
    private readonly Mock<IStateSpanRepository> _spans = new();
    private readonly Mock<IApsSnapshotRepository> _snapshots = new();
    private readonly Mock<IPatientDeviceRepository> _devices = new();
    private readonly Mock<IBasalSeriesBuilder> _series = new();
    private readonly List<SensorGlucose> _glucose = [];
    private readonly List<TempBasal> _seriesTemps = [];
    private readonly List<ScaleFactorInterval> _seriesOverrides = [];
    private readonly List<StateSpan> _overrideSpans = [];
    private readonly List<StateSpan> _pumpModeSpans = [];
    private readonly List<StateSpan> _loopSuspensions = [];
    private readonly List<long> _timelineStarts = [];
    private double _dia = 5.0;
    private double? _diaBeforeFrom;
    private readonly List<long> _timelineEnds = [];
    private readonly Mock<ISleepSessionRepository> _sleep = new();
    private readonly Mock<IDeviceEventRepository> _deviceEvents = new();
    private readonly Mock<IStatisticsService> _statistics = new();

    public LoopAnalysisServiceReadTests()
    {
        _tempBasals
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _snapshots
            .Setup(r => r.GetIobCobPointsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _snapshots
            .Setup(r => r.GetPredictionsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _devices
            .Setup(r => r.GetByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _series
            .Setup(b => b.BuildAsync(
                It.IsAny<List<TempBasal>>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<IReadOnlyList<ScaleFactorInterval>>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .Callback((List<TempBasal> temps, long _, long _, IReadOnlyList<ScaleFactorInterval> overrides, long? _, CancellationToken _) =>
            {
                _seriesTemps.AddRange(temps);
                _seriesOverrides.AddRange(overrides);
            })
            .ReturnsAsync([]);
    }

    private LoopAnalysisService Service(
        ITargetRangeScheduleRepository? targetSchedules = null,
        ITherapySettingsRepository? therapySettings = null,
        IPatientRecordRepository? patientRecords = null)
    {
        var profiles = new Mock<IActiveProfileResolver>();
        profiles
            .Setup(r => r.GetProfileSpansForRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [.. _profileSpans]);
        _spans
            .Setup(r => r.GetByCategories(
                It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<StateSpanCategory> asked, DateTime _, DateTime _, CancellationToken _) =>
                new Dictionary<StateSpanCategory, List<StateSpan>>
                {
                    [StateSpanCategory.Override] = [.. _overrideSpans],
                    [StateSpanCategory.PumpMode] = [.. _pumpModeSpans],
                    [StateSpanCategory.LoopSuspension] = [.. _loopSuspensions],
                }.Where(spans => asked.Contains(spans.Key)).ToDictionary());
        var glucose = new Mock<ISensorGlucoseRepository>();
        glucose
            .Setup(r => r.GetForAnalyticsAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(() => [.. _glucose]);
        var timeline = new Mock<ITherapyTimelineResolver>();
        timeline
            .Setup(t => t.BuildAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((long from, long to, string? _, CancellationToken _) =>
            {
                _timelineStarts.Add(from);
                _timelineEnds.Add(to);
            })
            .ReturnsAsync(new TherapyTimeline([
                new TherapySegment(0, From.ToMills(), new TherapySnapshot(_diaBeforeFrom ?? _dia, 30.0, null, null, 0, null, null)),
                new TherapySegment(From.ToMills(), long.MaxValue, new TherapySnapshot(_dia, 30.0, null, null, 0, null, null)),
            ]));

        return new LoopAnalysisService(
            glucoseRepository: glucose.Object,
            bolusRepository: _boluses.Object,
            carbIntakeRepository: _carbs.Object,
            tempBasalRepository: _tempBasals.Object,
            apsSnapshotRepository: _snapshots.Object,
            pumpSnapshotRepository: Mock.Of<IPumpSnapshotRepository>(),
            stateSpanRepository: _spans.Object,
            patientDeviceRepository: _devices.Object,
            targetRangeScheduleRepository: targetSchedules ?? Mock.Of<ITargetRangeScheduleRepository>(),
            therapyTimelineResolver: timeline.Object,
            activeProfileResolver: profiles.Object,
            basalSeriesBuilder: _series.Object,
            basalSegmentService: MockBasalSegments.None().Object,
            iobCalculator: new IobCalculator(
                Mock.Of<ITherapySettingsResolver>(), Mock.Of<ISensitivityResolver>(), MockBasalSegments.None().Object,
                Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(), MockStateSpans.Empty().Object),
            cobCalculator: Mock.Of<ICobCalculator>(),
            therapySettingsRepository: therapySettings ?? Mock.Of<ITherapySettingsRepository>(),
            patientRecordRepository: patientRecords ?? Mock.Of<IPatientRecordRepository>(),
            profileVersions: new ProfileVersionCache(TestTenantCache.Create()),
            aidSystemMetrics: MetricsReader(),
            deviceDates: DeviceDateClockDoubles.Utc(),
            deviceEventRepository: _deviceEvents.Object,
            treatmentFoodRepository: Mock.Of<ITreatmentFoodRepository>(),
            sleepSessionRepository: _sleep.Object,
            exerciseTime: new ExerciseTimeReader(_spans.Object, Mock.Of<IExerciseAdjustmentRepository>()));
    }

    /// <summary>The reader the CGM coverage is read through, over <see cref="_statistics"/>.</summary>
    private AidSystemMetricsReader MetricsReader()
    {
        var aid = new Mock<IAidMetricsService>();
        aid.Setup(a => a.Calculate(
                It.IsAny<IReadOnlyList<DeviceSegmentInput>>(), It.IsAny<IReadOnlyList<ApsLoopCycle>>(),
                It.IsAny<IReadOnlyList<TempBasal>>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .Returns((IReadOnlyList<DeviceSegmentInput> _, IReadOnlyList<ApsLoopCycle> _, IReadOnlyList<TempBasal> _, int _,
                    string? _, string? _, double? cgmActivePercent, double? _, double? _, DateTime _, DateTime _) =>
                new AidSystemMetrics { CgmActivePercent = cgmActivePercent });
        return new AidSystemMetricsReader(
            _devices.Object,
            Mock.Of<IApsSnapshotRepository>(),
            Mock.Of<ITempBasalRepository>(),
            Mock.Of<IDeviceEventRepository>(),
            Mock.Of<ISensorGlucoseRepository>(),
            Mock.Of<ITargetRangeResolver>(),
            _statistics.Object,
            aid.Object,
            DeviceDateClockDoubles.Utc(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AidSystemMetricsReader>.Instance);
    }

    [Theory]
    [InlineData("Trio", 0, 15, null, 15d)]
    [InlineData("Trio", 12, 0, 12d, null)]
    [InlineData("Loop", 0, 0, 0d, 0d)]
    public void RecurringMeals_OmitTrioMacroDefaultsOnly(
        string uploader, double fat, double protein, double? expectedFat, double? expectedProtein)
    {
        var entry = new CarbIntake
        {
            Timestamp = From,
            Carbs = 30,
            FatGrams = fat,
            ProteinGrams = protein,
            AdditionalProperties = new() { [UploadedAppFields.EnteredByKey] = uploader },
        };
        var logged = LoopAnalysisService.LoggedMealEntry(entry);
        logged.Should().Be(new LoggedCarbs(entry.Mills, 30, expectedFat, expectedProtein));
    }

    [Fact]
    public async Task SettingsEvidence_ReadPastTheRangesEnd_StopsARunningTempAtNow()
    {
        var running = new TempBasal
        {
            StartTimestamp = To.AddMinutes(-30),
            Rate = 2.0,
            Origin = TempBasalOrigin.Algorithm,
            Device = "pump",
        };
        _tempBasals
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([running]);

        await Service().GetSettingsEvidenceAsync(new LoopAnalysisFilter { From = From, To = To, Now = To }, Utc);

        _seriesTemps.Should().ContainSingle().Which.EndTimestamp.Should().Be(To,
            "the load reads past the range for climbs, but nothing after now has been delivered");
    }

    [Fact]
    public async Task SettingsEvidence_ReadsAPumpSuspensionNoTempBasalCovers_AsSuspendedDelivery()
    {
        var service = Service();
        MockStateSpans.Hold(_spans, MockStateSpans.Suspension(
            new DateTimeOffset(From.AddHours(2)).ToUnixTimeMilliseconds(), new DateTimeOffset(From.AddHours(3)).ToUnixTimeMilliseconds()));

        await service.GetSettingsEvidenceAsync(new LoopAnalysisFilter { From = From, To = To, Now = To }, Utc);

        _seriesTemps.Select(t => (t.StartTimestamp, t.EndTimestamp, t.Rate, t.Origin)).Should().Equal(
            (From.AddHours(2), (DateTime?)From.AddHours(3), (double?)0.0, TempBasalOrigin.Suspended));
    }

    [Fact]
    public async Task SettingsEvidence_HandsTheBasalSeriesTheOverridesItRead()
    {
        _overrideSpans.Add(new StateSpan
        {
            Category = StateSpanCategory.Override,
            StartTimestamp = From.AddHours(2),
            EndTimestamp = From.AddHours(4),
            Metadata = new Dictionary<string, object> { ["insulinNeedsScaleFactor"] = 0.5 },
        });

        await Service().GetSettingsEvidenceAsync(new LoopAnalysisFilter { From = From, To = To, Now = To }, Utc);

        _seriesOverrides.Should().Equal(new ScaleFactorInterval(
            new DateTimeOffset(From.AddHours(2)).ToUnixTimeMilliseconds(),
            new DateTimeOffset(From.AddHours(4)).ToUnixTimeMilliseconds(),
            0.5));
    }

    [Fact]
    public async Task SettingsEvidence_StatesTheCgmCoverageOfTheRange_AsLoopHealthReadsIt()
    {
        _statistics
            .Setup(s => s.CalculateCgmActivePercent(
                It.IsAny<IEnumerable<SensorGlucose>>(), From, To, It.IsAny<IReadOnlyCollection<CgmDeviceWindow>?>()))
            .Returns(82.0);

        var report = await Service().GetSettingsEvidenceAsync(new LoopAnalysisFilter { From = From, To = To, Now = To }, Utc);

        report.Primary!.CgmActivePercent.Should().Be(82.0, "over the range itself, not the window read around it");
    }

    [Fact]
    public async Task SettingsEvidence_StatesTheSettingsDiaOfTheTimelineOverTheRange_InLocalTime()
    {
        var report = await Service().GetSettingsEvidenceAsync(new LoopAnalysisFilter { From = From, To = To, Now = To }, Utc);

        report.Primary!.InsulinAction.SettingsDias.Should().ContainSingle().Which.Should().BeEquivalentTo(new SettingsEvidenceDiaSpan
        {
            From = From,
            To = To,
            Hours = 5.0,
            FromDate = "2026-06-09",
            FromTime = "00:00",
            ToDate = "2026-06-10",
            ToTime = "00:00",
        });
        report.Primary.InsulinAction.OwnDias.Should().BeEmpty("no record in the range carries a DIA of its own");
    }

    [Fact]
    public async Task SettingsEvidence_AndEvents_StateTheMealAnnouncementOfTheRange()
    {
        var filter = new LoopAnalysisFilter { From = From, To = To, Now = To };

        var evidence = await Service().GetSettingsEvidenceAsync(filter, Utc);
        var events = await Service().GetEventResponseAsync(filter,
            new EventResponseDefinition { Cohorts = [new EventCohortDefinition { Cohort = 1, Anchor = EventAnchorKind.Meal }] }, Utc);

        evidence.Primary!.MealAnnouncement.Should().BeEquivalentTo(new MealAnnouncementProfile
        {
            Days = 1,
            LoggedMealsPerDay = 0,
            UnannouncedRisesPerDay = 0,
            Style = MealAnnouncementStyle.Unannounced,
        });
        events.Primary.MealAnnouncement.Should().BeEquivalentTo(evidence.Primary.MealAnnouncement);
    }

    /// <summary>6 U over four hours from two hours before the window: 3 U of it fall in its first two hours.</summary>
    [Fact]
    public void BolusInsulin_CountsInTheWindowItIsGivenIn()
    {
        var from = new DateTimeOffset(From).ToUnixTimeMilliseconds();
        const long hour = 3_600_000;
        List<Bolus> boluses =
        [
            new() { Timestamp = From.AddHours(-2), Insulin = 6, BolusType = Nocturne.Core.Models.V4.BolusType.Square, Duration = 240 },
            new() { Timestamp = From.AddHours(1), Insulin = 1 },
            new() { Timestamp = From.AddHours(-1), Insulin = 9 },
        ];

        double Units(long to, long now) =>
            LoopAnalysisService.NetInsulinOf([], [], boluses, from, to, now).Over(from, to).ManualBolus;

        Units(from + 6 * hour, from + 6 * hour).Should().BeApproximately(4, 1e-9);
        Units(from + hour, from + 6 * hour).Should().BeApproximately(1.5, 1e-9);
        Units(from + 6 * hour, from + hour / 2).Should().BeApproximately(0.75, 1e-9);
        LoopAnalysisService.NetInsulinOf([], [], boluses, from - 3 * hour, from + 6 * hour, from + 6 * hour)
            .Doses.Select(d => d.Units).Should().Equal(6, 9, 1);
    }

    [Fact]
    public async Task DailyProfile_BuildsTheTimelineFromTheLookback()
    {
        // Temp basals are read from the look-back before the range, and the net basal IOB at the
        // first tick reads the schedule under each of their chunks, so the timeline starts there too.
        await Service().GetDailyProfileAsync(new LoopAnalysisFilter { From = From, To = To, Now = To }, Utc);

        _timelineStarts.Should().NotBeEmpty().And.OnlyContain(start =>
            start == new DateTimeOffset(From.AddHours(-24)).ToUnixTimeMilliseconds());
        _timelineEnds.Should().OnlyContain(
            end => end > new DateTimeOffset(To).ToUnixTimeMilliseconds() + DailyProfileCalculator.ActingMs / 2,
            "carbs still absorbing at the last tick read the settings in force later");
    }

    /// <summary>One bolus with no pump records, under a DIA of 10 hours from the settings or of the bolus's own.</summary>
    [Theory]
    [InlineData(10.0, null)]
    [InlineData(5.0, 10.0)]
    public async Task DailyProfile_CountsABolusWithALongDia_ForAllOfIt_AndWaitsAsLongForHiddenOnes(double settingsDia, double? ownDia)
    {
        _dia = settingsDia;

        (await HoursWithIob(From, null, ownDia, 2)).Should().Equal(Enumerable.Range(2, 10));
        (await HoursWithIob(From, From, ownDia, 2, 14)).Should().Equal(
            [22, 23], "an extended bolus just before the edge runs for up to 12 hours after it and acts for 10 more");
    }

    [Fact]
    public async Task DailyProfile_ReadFromBeforeTheVisibleEdge_WaitsForTheDiaInForceSinceIt()
    {
        _diaBeforeFrom = 20;

        (await HoursWithIob(From.AddDays(-1), From, null, 12, 18)).Should().Equal(Enumerable.Range(17, 7));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DailyProfile_OfAClampedCaller_HasTheOwnersIobOrNone_WithADoseThatRanOnPastTheEdge(bool asTempBasal)
    {
        var hidden = new Bolus
        {
            Timestamp = From.AddMinutes(-1),
            Insulin = 24,
            BolusType = Nocturne.Core.Models.V4.BolusType.Square,
            Duration = 720,
        };
        var hiddenTemp = new TempBasal
        {
            StartTimestamp = From.AddMinutes(-1),
            EndTimestamp = From.AddHours(12),
            Rate = 5,
            ScheduledRate = 1,
            Origin = TempBasalOrigin.Manual,
        };
        var shown = new Bolus { Timestamp = From.AddHours(16), Insulin = 3 };

        async Task<Dictionary<int, double>> IobAsync(DateTime? visibleFrom)
        {
            var all = visibleFrom is null;
            _boluses
                .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(all && !asTempBasal ? [hidden, shown] : [shown]);
            _tempBasals
                .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(all && asTempBasal ? [hiddenTemp] : []);
            var profile = await Service().GetDailyProfileAsync(
                new LoopAnalysisFilter { From = From, To = To, Now = To, HistoryVisibleFrom = visibleFrom }, Utc);
            return profile.Primary.Slots.Where(s => s.Iob is not null).ToDictionary(s => s.MinuteOfDay, s => s.Iob!.P50);
        }

        var owner = await IobAsync(null);
        var clamped = await IobAsync(From);

        owner[60].Should().BeGreaterThan(0);
        clamped.Keys.Min().Should().Be(17 * 60, "12 hours for an extended bolus and the 5 of its action");
        clamped.Should().BeSubsetOf(owner);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheBasalSeriesGetsTheEdgeOfTheCallersHistory(bool clamped)
    {
        DateTime? visibleFrom = clamped ? From.AddHours(3) : null;
        var filter = new LoopAnalysisFilter { From = From, To = To, Now = To, HistoryVisibleFrom = visibleFrom };

        await Service().GetDailyProfileAsync(filter, Utc);

        _series.Verify(b => b.BuildAsync(
            It.IsAny<List<TempBasal>>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<IReadOnlyList<ScaleFactorInterval>>(),
            visibleFrom == null ? null : visibleFrom.Value.ToMills(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The hours of the day at which the daily profile has an insulin on board, after a bolus at each of <paramref name="doseHours"/>.</summary>
    private async Task<List<int>> HoursWithIob(DateTime from, DateTime? visibleFrom, double? ownDia, params int[] doseHours)
    {
        _boluses
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. doseHours.Select(hour => new Bolus
            {
                Timestamp = From.AddHours(hour),
                Insulin = 10,
                InsulinContext = ownDia is { } dia ? new TreatmentInsulinContext { Dia = dia } : null,
            })]);
        var profile = await Service().GetDailyProfileAsync(
            new LoopAnalysisFilter { From = from, To = To, Now = To, HistoryVisibleFrom = visibleFrom }, Utc);
        return [.. profile.Primary.Slots.Where(s => s.MinuteOfDay % 60 == 0 && s.Iob is not null).Select(s => s.MinuteOfDay / 60)];
    }

    [Fact]
    public async Task DailyProfile_ReadsTheSeriesWindowsLookBacks_FromTheFirstTick()
    {
        var from = From.AddMinutes(2);

        await Service().GetDailyProfileAsync(new LoopAnalysisFilter { From = from, To = To, Now = To }, Utc);

        var insulinFrom = From.AddHours(-24);
        var tempBasalFrom = From.AddHours(-48);
        _boluses.Verify(r => r.GetAsync(
            insulinFrom, It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
            It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
        _boluses.Verify(r => r.GetExtendedRunningAtAsync(insulinFrom, It.IsAny<CancellationToken>()), Times.Once);
        _carbs.Verify(r => r.GetAsync(
            From.AddHours(-24), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
            It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
        _snapshots.Verify(r => r.GetIobCobPointsAsync(From.AddHours(-8), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _tempBasals.Verify(r => r.GetAsync(
            tempBasalFrom, It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
        _spans.Verify(r => r.GetByCategories(
            It.Is<IEnumerable<StateSpanCategory>>(c => c.SequenceEqual(new[] { StateSpanCategory.Override })),
            tempBasalFrom, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(-10, 1)]
    [InlineData(40, 0)]
    public async Task Predictions_TakeTheirOpenLoopEvidence_FromWhenEachApsSnapshotWasStored(int storedMinutesAfter, int counted)
    {
        var start = From.AddHours(10);
        _devices
            .Setup(r => r.GetByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PatientDevice
            {
                Id = Guid.NewGuid(),
                DeviceCategory = DeviceCategory.InsulinPump,
                AidAlgorithm = AidAlgorithm.None,
                StartDate = DateOnly.FromDateTime(From),
                EndDate = DateOnly.FromDateTime(From),
            }]);
        _snapshots
            .Setup(r => r.GetPredictionsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApsPredictionPoint(start, "loop://iPhone", true, AidAlgorithm.Loop, "[120,120,120,120,120,120,120]", null, null, null, null)]);
        _snapshots
            .Setup(r => r.GetIobCobPointsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([SeriesPoints.Aps(start.AddMinutes(storedMinutesAfter), null)]);

        var report = await Service().GetPredictionAccuracyAsync(new LoopAnalysisFilter { From = From, To = To, Now = To.AddDays(1) }, Utc);

        report.Primary.Predictions.Should().Be(counted,
            "a registered pump with no AID algorithm is open loop wherever no APS snapshot was stored in the half hour before, as on every page");
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(null, 1)]
    public async Task Predictions_OnALoopPump_AreOpenLoop_WhereASnapshotHadDosingOff(bool? closedLoop, int counted)
    {
        var start = From.AddHours(10);
        _devices
            .Setup(r => r.GetByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PatientDevice
            {
                Id = Guid.NewGuid(),
                DeviceCategory = DeviceCategory.InsulinPump,
                AidAlgorithm = AidAlgorithm.Loop,
                StartDate = DateOnly.FromDateTime(From),
                EndDate = DateOnly.FromDateTime(From),
            }]);
        _snapshots
            .Setup(r => r.GetPredictionsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApsPredictionPoint(start, "loop://iPhone", true, AidAlgorithm.Loop, "[120,120,120,120,120,120,120]", null, null, null, null)]);
        _snapshots
            .Setup(r => r.GetIobCobPointsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([SeriesPoints.Aps(start.AddMinutes(-5), null, closedLoop: closedLoop)]);

        var report = await Service().GetPredictionAccuracyAsync(new LoopAnalysisFilter { From = From, To = To, Now = To.AddDays(1) }, Utc);

        report.Primary.Predictions.Should().Be(counted,
            "a Loop snapshot with dosing off is open loop, and one with dosing on or unknown is closed, whatever the pump is registered as");
    }

    [Theory]
    [InlineData(TempBasalOrigin.ExtendedBolus, true)]
    [InlineData(TempBasalOrigin.Manual, false)]
    public async Task Predictions_ReadAnExtendedBolusGivenAsATempBasal_AsAManualBolus(TempBasalOrigin origin, bool interrupted)
    {
        var start = From.AddHours(10);
        _tempBasals
            .Setup(r => r.GetDeliveriesAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TempBasal { StartTimestamp = start.AddMinutes(2), EndTimestamp = start.AddHours(2), Rate = 2.5, Origin = origin }]);
        _snapshots
            .Setup(r => r.GetPredictionsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApsPredictionPoint(start, "loop://iPhone", true, AidAlgorithm.Loop, "[120,120,120,120,120,120,120]", null, null, null, null)]);

        var report = await Service().GetPredictionAccuracyAsync(new LoopAnalysisFilter { From = From, To = To, Now = To.AddDays(1) }, Utc);

        report.Primary.Curves.Single().Horizons.Any(h => h.Interrupted > 0).Should().Be(interrupted);
    }

    [Theory]
    [InlineData("Manual", 0)]
    [InlineData("manual", 0)]
    [InlineData("Off", 0)]
    [InlineData("OFF", 0)]
    [InlineData("Automatic", 1)]
    [InlineData("automatic", 1)]
    public async Task Predictions_AreOpenLoop_UnderAManualOrOffPumpModeSpan_InAnyCase(string state, int counted)
    {
        var start = From.AddHours(10);
        _pumpModeSpans.Add(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = state,
            StartTimestamp = start.AddHours(-1),
            EndTimestamp = start.AddHours(1),
        });
        _snapshots
            .Setup(r => r.GetPredictionsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApsPredictionPoint(start, "loop://iPhone", true, AidAlgorithm.Loop, "[120,120,120,120,120,120,120]", null, null, null, null)]);

        var report = await Service().GetPredictionAccuracyAsync(new LoopAnalysisFilter { From = From, To = To, Now = To.AddDays(1) }, Utc);

        report.Primary.Predictions.Should().Be(counted,
            "a pump mode of Manual or Off is open loop, and any other is not, whatever case it is stored in");
    }

    private readonly List<ProfileSpan> _profileSpans = [];

    [Theory]
    [InlineData("Base", 2)]
    [InlineData("Weekend", 1)]
    [InlineData(null, 3)]
    public async Task AProfileFilter_CoversEverySwitchShownByThatName(string? filtered, int counted)
    {
        var middle = From.AddHours(10);
        _profileSpans.Add(new ProfileSpan("Base@@@@@1700000000000", From.ToMills(), middle.ToMills(), null));
        _profileSpans.Add(new ProfileSpan("Base@@@@@1700000000000@@@@@1700000900000", middle.ToMills(), middle.AddHours(2).ToMills(), null));
        _profileSpans.Add(new ProfileSpan("Weekend", middle.AddHours(2).ToMills(), null, null));
        _snapshots
            .Setup(r => r.GetPredictionsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. new[] { -1, 1, 3 }.Select(h => new ApsPredictionPoint(
                middle.AddHours(h), "loop://iPhone", true, AidAlgorithm.Loop, "[120,120,120,120,120,120,120]", null, null, null, null))]);
        var filter = new LoopAnalysisFilter
        {
            From = From,
            To = To,
            Now = To.AddDays(1),
            ReadProfileNames = true,
            Masks = new LoopAnalysisMasks { ProfileName = filtered },
        };

        var report = await Service().GetPredictionAccuracyAsync(filter, Utc);

        report.Primary.Predictions.Should().Be(counted);
        report.ProfileNames.Should().Equal("Base", "Weekend");
        (await Service().GetProfileNamesAsync(filter)).Should().Equal("Base", "Weekend");
    }

    /// <summary>
    /// The prediction is 10 hours into the window, on a pump registered with AAPS's loop, with no snapshot near it that
    /// says how the loop ran.
    /// </summary>
    [Theory]
    [InlineData("Suspended", 9, 11, true, 0)]
    [InlineData("suspended", 9, 11, true, 0)]
    [InlineData("Suspended", 9, null, true, 0)]
    [InlineData("Suspended", 7, 9, true, 1)]
    [InlineData("Running", 9, 11, true, 1)]
    [InlineData("Suspended", 9, 11, false, 1)]
    public async Task Predictions_AreOpenLoop_WhileTheLoopWasSuspended_ForACallerWhoMaySeeIt(
        string state, int fromHour, int? toHour, bool readable, int counted)
    {
        var start = From.AddHours(10);
        _loopSuspensions.Add(new StateSpan
        {
            Category = StateSpanCategory.LoopSuspension,
            State = state,
            StartTimestamp = From.AddHours(fromHour),
            EndTimestamp = toHour is { } end ? From.AddHours(end) : null,
        });
        _devices
            .Setup(r => r.GetByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PatientDevice
            {
                Id = Guid.NewGuid(),
                DeviceCategory = DeviceCategory.InsulinPump,
                AidAlgorithm = AidAlgorithm.AndroidAps,
                StartDate = DateOnly.FromDateTime(From),
                EndDate = DateOnly.FromDateTime(From),
            }]);
        _snapshots
            .Setup(r => r.GetPredictionsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApsPredictionPoint(start, "openaps://phone", true, AidAlgorithm.AndroidAps, "[120,120,120,120,120,120,120]", null, null, null, null)]);

        var report = await Service().GetPredictionAccuracyAsync(
            new LoopAnalysisFilter { From = From, To = To, Now = To.AddDays(1), ReadLoopSuspensions = readable }, Utc);

        report.Primary.Predictions.Should().Be(counted);
    }

    [Theory]
    [InlineData(null, true, 3)]
    [InlineData(null, null, 8)]
    [InlineData(null, false, 8)]
    [InlineData(8, true, 8)]
    public void ASuspensionWithNoEnd_StopsWhereALaterSnapshotReportsTheLoopClosed(int? endHour, bool? closedLoop, int openUntilHour)
    {
        StateSpan Suspended(int from, int? to) => new()
        {
            Category = StateSpanCategory.LoopSuspension,
            State = "Suspended",
            StartTimestamp = From.AddHours(from),
            EndTimestamp = to is { } end ? From.AddHours(end) : null,
        };
        ApsLoopCycle Cycle(int hour, bool? closed) => new() { Timestamp = From.AddHours(hour), ClosedLoop = closed };

        var open = LoopAnalysisService.OpenLoop(
            new() { [StateSpanCategory.LoopSuspension] = [Suspended(1, endHour)] },
            [], new DeviceDateClock(new TimezoneTimeline([]), null, null),
            LoopAnalysisService.LoopStates([Cycle(0, true), Cycle(3, closedLoop)]), From.AddHours(8).ToMills());

        open.Intervals.Should().Equal(new MillsInterval(From.AddHours(1).ToMills(), From.AddHours(openUntilHour).ToMills()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryPage_ReadsTheLoopSuspensions_OnlyForACallerWhoMaySeeThem(bool readable)
    {
        _snapshots
            .Setup(r => r.GetSuggestedLoopCyclesAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var filter = new LoopAnalysisFilter { From = From, To = To, Now = To.AddDays(1), ReadLoopSuspensions = readable };

        foreach (var read in new Func<Task>[]
                 {
                     () => Service().GetDailyProfileAsync(filter, Utc),
                     () => Service().GetLoopHealthAsync(filter, Utc),
                     () => Service().GetPredictionAccuracyAsync(filter, Utc),
                 })
        {
            _spans.Invocations.Clear();
            await read();
            _spans.Invocations
                .Where(call => call.Method.Name == nameof(IStateSpanRepository.GetByCategories))
                .SelectMany(call => (IEnumerable<StateSpanCategory>)call.Arguments[0]!)
                .Contains(StateSpanCategory.LoopSuspension).Should().Be(readable);
        }
    }

    [Theory]
    [InlineData("Cancelled", 0)]
    [InlineData("cancelled", 0)]
    [InlineData("CaNcElLeD", 0)]
    [InlineData("Active", 1)]
    [InlineData("active", 1)]
    public void MaskSources_TakeATemporaryTargetOutOfTheMask_WhenItIsCancelledInAnyCase(string state, int masked)
    {
        var spans = new Dictionary<StateSpanCategory, List<StateSpan>>
        {
            [StateSpanCategory.TemporaryTarget] =
            [
                new StateSpan
                {
                    Category = StateSpanCategory.TemporaryTarget,
                    State = state,
                    StartTimestamp = From.AddHours(1),
                    EndTimestamp = From.AddHours(2),
                },
            ],
        };

        var sources = LoopAnalysisService.MaskSources(
            spans, ExerciseMarks.None, [], new DeviceDateClock(new TimezoneTimeline([]), null, null), [], [], To.ToMills());

        sources.TemporaryTargets.Should().HaveCount(masked);
    }

    [Fact]
    public void MaskSources_EndATemporaryTargetAtItsCancel()
    {
        StateSpan Target(string state, DateTime start, DateTime? end) => new()
        {
            Category = StateSpanCategory.TemporaryTarget,
            State = state,
            StartTimestamp = start,
            EndTimestamp = end,
        };
        var spans = new Dictionary<StateSpanCategory, List<StateSpan>>
        {
            [StateSpanCategory.TemporaryTarget] =
                [Target("Active", From.AddHours(1), From.AddHours(3)), Target("Cancelled", From.AddHours(2), null)],
        };

        var sources = LoopAnalysisService.MaskSources(
            spans, ExerciseMarks.None, [], new DeviceDateClock(new TimezoneTimeline([]), null, null), [], [], To.ToMills());

        sources.TemporaryTargets.Should().Equal(new MillsInterval(From.AddHours(1).ToMills(), From.AddHours(2).ToMills()));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(null, true)]
    public void LoopStates_ReadTheClosedLoopState_OfACycleAndOfAnIobCobPoint(bool? closedLoop, bool closed)
    {
        var at = From.AddHours(3);

        LoopAnalysisService.LoopStates([new ApsLoopCycle { Timestamp = at, ClosedLoop = closedLoop }])
            .Should().Equal(new ApsLoopState(at.ToMills(), closed, ReportsClosed: closedLoop == true));
        LoopAnalysisService.LoopStates([SeriesPoints.Aps(at, null, closedLoop: closedLoop)])
            .Should().Equal(new ApsLoopState(at.ToMills(), closed, ReportsClosed: closedLoop == true));
    }

    [Theory]
    [InlineData(EventAnchorKind.SensorStart, DeviceEventType.SensorStart)]
    [InlineData(EventAnchorKind.SiteChange, DeviceEventType.PodActivated)]
    public async Task EventResponse_AnchorsACohortOnTheRenewalsOfItsKind(EventAnchorKind anchor, DeviceEventType renewal)
    {
        _deviceEvents
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<Guid?>(),
                It.IsAny<IReadOnlyCollection<DeviceEventType>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Core.Models.V4.DeviceEvent { Timestamp = From.AddHours(2), EventType = renewal },
                new Core.Models.V4.DeviceEvent { Timestamp = From.AddHours(8), EventType = DeviceEventType.TransmitterSensorInsert },
            ]);

        var report = await Service().GetEventResponseAsync(new LoopAnalysisFilter { From = From, To = To, Now = To },
            new EventResponseDefinition { Cohorts = [new EventCohortDefinition { Cohort = 1, Anchor = anchor }] }, Utc);

        report.Primary.Cohorts.Single().Anchors.Should().Be(1);
    }

    [Fact]
    public async Task RecurringEvents_CountASiteFromTheFirstRecordOfTheLastSiteChange()
    {
        // A slow climb, so the high follows no unannounced rise: above 180 mg/dL from 08:05 to 16:00.
        for (var minute = 0; minute < 24 * 60; minute += 5)
            _glucose.Add(new SensorGlucose
            {
                Timestamp = From.AddMinutes(minute),
                Mgdl = minute >= 16 * 60 ? 120 : Math.Min(200, 100 + minute / 6.0),
            });
        var dayBeforeTheHigh = From.AddHours(8).AddMinutes(5).AddDays(-1);
        _deviceEvents
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<Guid?>(),
                It.IsAny<IReadOnlyCollection<DeviceEventType>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Core.Models.V4.DeviceEvent { Timestamp = dayBeforeTheHigh.AddMinutes(-30), EventType = DeviceEventType.PodChange },
                new Core.Models.V4.DeviceEvent { Timestamp = dayBeforeTheHigh.AddMinutes(30), EventType = DeviceEventType.PodActivated },
                new Core.Models.V4.DeviceEvent { Timestamp = From.AddHours(1), EventType = DeviceEventType.ReservoirChange },
            ]);

        var report = await Service().GetRecurringEventsAsync(
            new LoopAnalysisFilter { From = From, To = To, Now = To.AddDays(1) }, Utc, siteChanges: true);

        report.Primary!.Events.Single(e => e.Kind == RecurringEventKind.LongHigh)
            .Occurrences.Single().SiteDay.Should().Be(2);
    }

    [Theory]
    [InlineData(EventAnchorKind.SleepStart, true)]
    [InlineData(EventAnchorKind.Wake, true)]
    [InlineData(EventAnchorKind.Meal, false)]
    public async Task EventResponse_ReadsEverySleepSessionOfTheRange_OnlyForSleepAnchors(EventAnchorKind anchor, bool read)
    {
        _sleep.Setup(s => s.GetSessionsAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await Service().GetEventResponseAsync(new LoopAnalysisFilter { From = From, To = To, Now = To },
            new EventResponseDefinition { Cohorts = [new EventCohortDefinition { Cohort = 1, Anchor = anchor }] }, Utc);

        _sleep.Verify(s => s.GetSessionsAsync(From, To, null, null, int.MaxValue, 0, false, false, It.IsAny<CancellationToken>()),
            read ? Times.Once : Times.Never, "a capped read would drop sessions without saying so");
    }

    private static TargetRangeSchedule StoredTargets(double low, double high) => new()
    {
        ProfileName = "Default",
        Timestamp = From.AddDays(-30),
        Entries = [new TargetRangeEntry { Time = "00:00", TimeAsSeconds = 0, Low = low, High = high }],
    };

    [Fact]
    public async Task TargetRanges_ReadAnActivationsTargets_WhateverTheTherapySettings()
    {
        var span = new ProfileSpan("Default", From.ToMills(), null, null, new ProfileActivationSnapshot
        {
            Targets = [new TargetRangeEntry { Time = "00:00", TimeAsSeconds = 0, Low = 90, High = 130 }],
        });

        var targetAt = await Service().TargetRangesAsync([span], [], To.ToMills(), CancellationToken.None);

        targetAt(From.AddHours(3).ToMills()).Should().Be((90.0, 130.0));
    }

    [Fact]
    public async Task TargetRanges_ReadTheStoredTargetSchedule_WhateverTheTherapySettings()
    {
        var schedules = new Mock<ITargetRangeScheduleRepository>();
        schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([StoredTargets(85, 120)]);
        var span = new ProfileSpan("Default", From.ToMills(), null, null);

        var targetAt = await Service(schedules.Object).TargetRangesAsync([span], [], To.ToMills(), CancellationToken.None);

        targetAt(From.AddHours(3).ToMills()).Should().Be((85.0, 120.0));
    }

    [Fact]
    public async Task TargetRanges_WithNoTargetScheduleAnywhere_HaveNoTarget()
    {
        var schedules = new Mock<ITargetRangeScheduleRepository>();
        schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var span = new ProfileSpan("Default", From.ToMills(), null, null);

        var targetAt = await Service(schedules.Object).TargetRangesAsync([span], [], To.ToMills(), CancellationToken.None);

        targetAt(From.AddHours(3).ToMills()).Should().BeNull();
    }

    private static List<TargetRangeEntry> TwoTargets() =>
    [
        new() { Time = "00:00", TimeAsSeconds = 0, Low = 80, High = 120 },
        new() { Time = "06:00", TimeAsSeconds = 6 * 3600, Low = 90, High = 130 },
    ];

    /// <summary>What the daily profile and <see cref="ITargetRangeResolver"/> each give for <paramref name="span"/> at <paramref name="at"/>.</summary>
    private async Task<((double Low, double High)? Daily, (double Low, double High)? Resolved)> TargetBothWaysAsync(
        ProfileSpan span, DateTime at, params TargetRangeSchedule[] stored) =>
        await TargetBothWaysAsync(span, at, null, [], stored);

    private async Task<((double Low, double High)? Daily, (double Low, double High)? Resolved)> TargetBothWaysAsync(
        ProfileSpan span, DateTime at, string? patientTimezone, TherapySettings[] settings, params TargetRangeSchedule[] stored)
    {
        var therapy = new Mock<ITherapySettingsRepository>();
        therapy.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(settings);
        var patient = new Mock<IPatientRecordRepository>();
        patient.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PatientRecord { Timezone = patientTimezone });

        var schedules = new Mock<ITargetRangeScheduleRepository>();
        schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        var targetAt = await Service(schedules.Object, therapy.Object, patient.Object)
            .TargetRangesAsync([span], [], To.ToMills(), CancellationToken.None);

        var active = ActiveProfileResolverMock.WithDefault();
        active.SetupActive(adjustment: span.Adjustment, schedules: span.Schedules);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new TargetRangeResolver(
            schedules.Object, therapy.Object, patient.Object, active.Object,
            new ProfileVersionCache(TestTenantCache.Create(cache)), NullLogger<TargetRangeResolver>.Instance);

        return (targetAt(at.ToMills()), await resolver.FindBGTargetRangeAsync(at.ToMills()));
    }

    [Fact]
    public async Task TargetRanges_ReadASnapshotsTargetsInPlaceOfTheStoredSchedule_AsTheResolverDoes()
    {
        var span = new ProfileSpan("Default", From.ToMills(), null, null, new ProfileActivationSnapshot { Targets = TwoTargets() });

        var (daily, resolved) = await TargetBothWaysAsync(span, From.AddHours(7), StoredTargets(50, 60));

        daily.Should().Be((90.0, 130.0));
        resolved.Should().Be(daily);
    }

    [Fact]
    public async Task TargetRanges_OfASnapshotWithoutTargets_AreNone_EvenWithAStoredSchedule()
    {
        var span = new ProfileSpan("Default", From.ToMills(), null, null,
            new ProfileActivationSnapshot { Basal = [new ScheduleEntry { TimeAsSeconds = 0, Value = 1 }] });

        var (daily, resolved) = await TargetBothWaysAsync(span, From.AddHours(7), StoredTargets(85, 120));

        daily.Should().BeNull();
        resolved.Should().BeNull();
    }

    [Fact]
    public async Task TargetRanges_OfASpanWithoutASnapshot_ReadTheStoredVersion_AsTheResolverDoes()
    {
        var span = new ProfileSpan("Default", From.ToMills(), null, null);

        var (daily, resolved) = await TargetBothWaysAsync(span, From.AddHours(7), StoredTargets(85, 120));

        daily.Should().Be((85.0, 120.0));
        resolved.Should().Be(daily);
    }

    [Fact]
    public async Task TargetRanges_ShiftTheTimeOfDayByTheActivationsTimeshift_AsTheResolverDoes()
    {
        var span = new ProfileSpan("Default", From.ToMills(), null, new CircadianAdjustment(200, 4 * 3_600_000L),
            new ProfileActivationSnapshot { Targets = TwoTargets() });

        var (daily, resolved) = await TargetBothWaysAsync(span, From.AddHours(5), StoredTargets(50, 60));

        daily.Should().Be((90.0, 130.0), "05:00 shifted by four hours is 09:00");
        resolved.Should().Be(daily);
    }

    private static TargetRangeSchedule ZonedTargets() => new()
    {
        ProfileName = "Default",
        Timestamp = From.AddDays(-30),
        Entries =
        [
            new TargetRangeEntry { Time = "00:00", TimeAsSeconds = 0, Low = 110, High = 180 },
            new TargetRangeEntry { Time = "07:00", TimeAsSeconds = 7 * 3600, Low = 80, High = 140 },
        ],
    };

    [Fact]
    public async Task TargetRanges_ReadTheZoneOfEachSwitch_AsTheResolverDoes_WhenThePatientHasNone()
    {
        var at = From.AddHours(3);
        var span = new ProfileSpan("Default", From.AddDays(-5).ToMills(), From.AddHours(20).ToMills(), null,
            new ProfileActivationSnapshot { Timezone = "Asia/Tokyo", Targets = ZonedTargets().Entries });
        var later = new ProfileSpan("Default", From.AddHours(20).ToMills(), null, null,
            new ProfileActivationSnapshot { Timezone = "Europe/London", Targets = ZonedTargets().Entries });
        var schedules = new Mock<ITargetRangeScheduleRepository>();
        schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync([ZonedTargets()]);

        var targetAt = await Service(schedules.Object)
            .TargetRangesAsync([span, later], [], To.ToMills(), CancellationToken.None);
        var (_, resolved) = await TargetBothWaysAsync(span, at);

        targetAt(at.ToMills()).Should().Be((80.0, 140.0), "03:00 UTC is 12:00 in Tokyo, where the span's snapshot put it, not 03:00 UTC or 04:00 in the later London");
        resolved.Should().Be(targetAt(at.ToMills()));
    }

    [Fact]
    public async Task TargetRanges_ReadThePatientsZone_InPlaceOfTheSwitchs_AsTheResolverDoes()
    {
        var at = From.AddHours(3);
        var span = new ProfileSpan("Default", From.AddDays(-5).ToMills(), null, null,
            new ProfileActivationSnapshot { Timezone = "Europe/London", Targets = ZonedTargets().Entries });

        var (daily, resolved) = await TargetBothWaysAsync(span, at, "Australia/Sydney", []);

        daily.Should().Be((80.0, 140.0), "03:00 UTC is 13:00 in Sydney, and the patient's zone wins over London's 04:00");
        resolved.Should().Be(daily);
    }

    [Fact]
    public async Task TargetRanges_ReadTheSettingsZoneInForceAtTheMoment_AsTheResolverDoes()
    {
        var at = From.AddHours(3);
        var span = new ProfileSpan("Default", From.AddDays(-5).ToMills(), null, null);
        TherapySettings[] settings =
        [
            new() { ProfileName = "Default", Timestamp = From.AddHours(20), Timezone = "Europe/London" },
            new() { ProfileName = "Default", Timestamp = From.AddDays(-30), Timezone = "Asia/Tokyo" },
        ];

        var (daily, resolved) = await TargetBothWaysAsync(span, at, null, settings, ZonedTargets());

        daily.Should().Be((80.0, 140.0), "the settings in force then said Tokyo, where it was 12:00, not UTC 03:00 or the newest version's London 04:00");
        resolved.Should().Be(daily);
    }

    [Fact]
    public async Task DailyProfileForDays_SaysHowTheRangesDaysFell_AndKeepsOnlyThem()
    {
        var with = await Service().GetDailyProfileForDaysAsync(new LoopAnalysisFilter { From = From, To = To, Now = To }, Utc,
            new DayCondition { Kind = DayConditionKind.Carbs, MinCarbs = 10 });
        var without = await Service().GetDailyProfileForDaysAsync(new LoopAnalysisFilter { From = From, To = To, Now = To }, Utc,
            new DayCondition { Kind = DayConditionKind.Carbs, MinCarbs = 10, Others = true });

        var days = (int)Math.Round((To - From).TotalDays);
        with.Primary.DaySelection.Should().BeEquivalentTo(new DaySelection([], 0, days, 0, 0));
        without.Primary.DaySelection!.Kept.Should().HaveCount(days, "no carbs were logged, so every day is a day without 10 g");
    }
}
