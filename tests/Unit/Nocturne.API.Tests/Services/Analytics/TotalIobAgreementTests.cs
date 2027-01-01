using Nocturne.Infrastructure.Data.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V1;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.BolusWizard;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.ChartData;
using Nocturne.API.Services.ChartData.Stages;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Services.Glucose;
using Nocturne.API.Tests.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>
/// Every reader of IOB reports the one total, bolus plus net basal, for the same treatments on the
/// local path: the chart, alert enrichment, the widget, <c>/properties</c>, v1 <c>/iob</c> and
/// Retrospective.
/// </summary>
/// <remarks>
/// A 0.5 U bolus 30 minutes before the reading and a suspend over the same 30 minutes, on a 1 U/h
/// schedule and the DIA 3 h curve, where a dose m minutes old keeps 1 - 0.001852 (m/5)(m/5 + 1) of
/// itself. The bolus keeps 0.5 * 0.922216 = 0.461 U. The suspend withheld six 1/12 U chunks, 5 to 30
/// minutes old: (0.996296 + 0.988888 + 0.977776 + 0.96296 + 0.94444 + 0.922216) / 12 = 0.483 U. The
/// total is 0.461 - 0.483 = -0.022 U, below the bolus IOB alone. The widget and <c>/properties</c> read
/// at the wall clock; the widget reports two decimals, -0.02, and <c>/properties</c> three, as
/// Nightscout does. Every other reader is asked for a fixed instant on the five-minute grid, which
/// the Retrospective timeline samples.
/// </remarks>
[Trait("Category", "Unit")]
public class TotalIobAgreementTests
{
    private const long Minute = 60 * 1000;
    private const double Total = -0.022;
    // A literal, not (decimal)Total: the compiler folds that cast to the exact binary value
    // (-0.02199999...), where the alerts reader converts with DecimalConversion.ToDecimal.
    private const decimal TotalAsDecimal = -0.022m;
    private const double BolusPart = 0.461;
    private const double BasalPart = -0.483;

    private static readonly DateTimeOffset Reading = new(2024, 1, 15, 10, 0, 0, TimeSpan.Zero);
    private static readonly long ReadingMills = Reading.ToUnixTimeMilliseconds();

    private readonly Mock<ITherapySettingsResolver> _therapy = new();
    private readonly Mock<ISensitivityResolver> _sensitivity = new();
    private IobCalculator _calculator;
    private IBasalSegmentService _segments = MockBasalSegments.Flat(1.0).Object;
    private ITherapyTimelineResolver _timeline;
    private readonly Mock<ICobCalculator> _cob = new();
    private readonly Mock<ITherapyTimelineResolver> _timelines = new();
    private readonly Mock<ICarbIntakeRepository> _carbs = new();
    private readonly List<ApsSnapshot> _apsRows = [];
    private readonly List<PumpSnapshot> _pumpRows = [];
    private readonly Mock<IApsSnapshotRepository> _aps = new();
    private readonly Mock<IPumpSnapshotRepository> _pump = new();

    public TotalIobAgreementTests()
    {
        _therapy.Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(3.0);
        _sensitivity.Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(95.0);
        _sensitivity.Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(95.0);
        _aps.Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, CancellationToken _) =>
                (IEnumerable<ApsSnapshot>)_apsRows.Where(s => s.Timestamp >= from && s.Timestamp <= to)
                    .OrderByDescending(s => s.Timestamp).Take(limit).ToList());
        _aps.Setup(r => r.GetIobCobPointsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, CancellationToken _) =>
                (IReadOnlyList<ApsIobCobPoint>)ApsPoints(from, to));
        _pump.Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, CancellationToken _) =>
                (IEnumerable<PumpSnapshot>)_pumpRows.Where(s => s.Timestamp >= from && s.Timestamp <= to)
                    .OrderByDescending(s => s.Timestamp).Take(limit).ToList());
        _pump.Setup(r => r.GetIobPointsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, CancellationToken _) =>
                (IReadOnlyList<PumpIobPoint>)PumpPoints(from, to));
        _calculator = new IobCalculator(
            _therapy.Object, _sensitivity.Object, _segments, _aps.Object, _pump.Object, MockStateSpans.Empty().Object);

        _cob
            .Setup(c => c.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CobResult());
        _carbs
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var snapshot = new TherapySnapshot(
            3.0, 30.0, null, null, 0,
            [new ScheduleEntry { TimeAsSeconds = 0, Value = 95.0 }], null);
        _timelines
            .Setup(r => r.BuildAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long from, long to, string? _, CancellationToken _) =>
                new TherapyTimeline([new TherapySegment(from, to, snapshot)]));
        _timeline = _timelines.Object;
    }

    private List<ApsIobCobPoint> ApsPoints(DateTime from, DateTime to) =>
        [.. _apsRows.Where(s => s.Timestamp >= from && s.Timestamp <= to).OrderBy(s => s.Timestamp)
            .Select(ApsStoredColumns.IobCobPoint)];

    private List<PumpIobPoint> PumpPoints(DateTime from, DateTime to) =>
        [.. _pumpRows.Where(s => s.Timestamp >= from && s.Timestamp <= to).OrderBy(s => s.Timestamp)
            .Select(PumpIobPoint.Of)];

    private static Bolus BolusBefore(long reading) => new()
    {
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(reading - 30 * Minute).UtcDateTime,
        Insulin = 0.5,
    };

    private static TempBasal SuspendBefore(long reading) => new()
    {
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(reading - 30 * Minute).UtcDateTime,
        EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(reading).UtcDateTime,
        Rate = 0,
        Origin = TempBasalOrigin.Suspended,
    };

    private bool _noTreatments;

    private IobCobReader Reader(
        long at, IBolusRepository? boluses = null, ITempBasalRepository? temps = null, IStateSpanRepository? spans = null) =>
        new IobCobReader(
            _calculator, _cob.Object, boluses ?? Boluses(at), temps ?? TempBasals(at), _carbs.Object, _timeline,
            _segments, ExtendedBolusSchedules.Of(_segments), spans ?? MockStateSpans.Empty().Object, _aps.Object, _pump.Object, TestTenantCache.Create(), new ScheduleConvention(), new CategoryReadContext(), TimeProvider.System, NullLogger<IobCobReader>.Instance);

    private IobController V1(IobCobReader reader) =>
        new(_calculator, reader, reader, new FakeTimeProvider(Reading));

    private IBolusRepository Boluses(long reading)
    {
        var boluses = new Mock<IBolusRepository>();
        boluses
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_noTreatments ? [] : [BolusBefore(reading)]);
        return boluses.Object;
    }

    private ITempBasalRepository TempBasals(long reading)
    {
        var temps = new Mock<ITempBasalRepository>();
        temps
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_noTreatments ? [] : [SuspendBefore(reading)]);
        return temps.Object;
    }

    [Fact]
    public async Task EveryReader_ReportsTheSameTotal_BelowTheBolusIob()
    {
        var (v1, v1Hourly) = await V1Async();
        var (retrospective, retrospectiveTimeline) = await RetrospectiveAsync();

        (await ChartAsync()).Should().BeApproximately(Total, 1e-9);
        (await AlertsAsync()).Should().Be(TotalAsDecimal);
        (await WidgetAsync()).Should().Be(-0.02);
        (await PropertiesAsync()).Should().Be(Total);
        (await PebbleAsync()).Should().Be("-0.02");
        v1.Iob.Should().Be(Total);
        v1Hourly.TotalIOB.Should().BeApproximately(Total, 1e-9);
        retrospective.Total.Should().Be(Total);
        retrospectiveTimeline.Iob.Should().Be(Total);
    }

    [Fact]
    public async Task TheParts_AddUpToTheTotal()
    {
        var (v1, v1Hourly) = await V1Async();
        var (retrospective, retrospectiveTimeline) = await RetrospectiveAsync();

        v1.BolusIob.Should().Be(BolusPart);
        v1.BasalIob.Should().Be(BasalPart);
        v1Hourly.BolusIOB.Should().Be(BolusPart);
        v1Hourly.BasalIOB.Should().Be(BasalPart);
        retrospective.Bolus.Should().Be(BolusPart);
        retrospective.Basal.Should().Be(BasalPart);
        (retrospective.Bolus!.Value + retrospective.Basal!.Value).Should().BeApproximately(retrospective.Total!.Value, 1e-9);
        retrospectiveTimeline.BolusIob.Should().Be(BolusPart);
        retrospectiveTimeline.BasalIob.Should().Be(BasalPart);
        (retrospectiveTimeline.BolusIob + retrospectiveTimeline.BasalIob).Should().BeApproximately(retrospectiveTimeline.Iob, 1e-9);
    }

    /// <summary>
    /// A stored basal schedule of 1 U/h and no therapy settings, read through the real resolvers. The
    /// timeline resolver gives DIA, ISF and CR only, so every reader takes the schedule from the segment
    /// service, and the forecast from the point resolver, which reads the same versions.
    /// </summary>
    private BasalRateResolver StoredScheduleWithoutTherapySettings(CircadianAdjustment? adjustment = null)
    {
        var activeProfile = ActiveProfileResolverMock.WithDefault();
        activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long from, long to, CancellationToken _) =>
                (IReadOnlyList<ProfileSpan>)[new ProfileSpan("Default", from, to, adjustment)]);
        var schedules = new Mock<IBasalScheduleRepository>();
        schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new BasalSchedule
            {
                ProfileName = "Default",
                Timestamp = Reading.AddDays(-7).UtcDateTime,
                Entries = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 1.0 }],
            },
        ]);
        _therapy.Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var cache = TestTenantCache.Create(new MemoryCache(new MemoryCacheOptions()));

        _segments = new BasalSegmentService(
            activeProfile.Object, schedules.Object, Mock.Of<ITherapySettingsRepository>(),
            Mock.Of<IPatientRecordRepository>(), new ProfileVersionCache(cache));
        _timeline = new TherapyTimelineResolver(
            _therapy.Object, activeProfile.Object, Mock.Of<ITherapySettingsRepository>(), Mock.Of<IPatientRecordRepository>(),
            Mock.Of<ISensitivityScheduleRepository>(), Mock.Of<ICarbRatioScheduleRepository>(),
            new ProfileVersionCache(cache), NullLogger<TherapyTimelineResolver>.Instance);
        _calculator = new IobCalculator(
            _therapy.Object, _sensitivity.Object, _segments, _aps.Object, _pump.Object, MockStateSpans.Empty().Object);
        return new BasalRateResolver(
            schedules.Object, Mock.Of<ITherapySettingsRepository>(), Mock.Of<IPatientRecordRepository>(),
            activeProfile.Object, new ProfileVersionCache(cache), NullLogger<BasalRateResolver>.Instance);
    }

    [Fact]
    public async Task ABasalScheduleWithoutTherapySettings_LiveChartAndRetrospective_ReportTheSameNetBasal()
    {
        StoredScheduleWithoutTherapySettings();
        var (v1, v1Hourly) = await V1Async();
        var (retrospective, retrospectiveTimeline) = await RetrospectiveAsync();

        v1.Iob.Should().Be(Total);
        v1.BasalIob.Should().Be(BasalPart);
        (await AlertsAsync()).Should().Be(TotalAsDecimal);
        (await ChartAsync()).Should().BeApproximately(Total, 1e-9);
        v1Hourly.TotalIOB.Should().BeApproximately(Total, 1e-9);
        v1Hourly.BasalIOB.Should().Be(BasalPart);
        retrospective.Total.Should().Be(Total);
        retrospective.Basal.Should().Be(BasalPart);
        retrospectiveTimeline.Iob.Should().Be(Total);
        retrospectiveTimeline.BasalIob.Should().Be(BasalPart);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public async Task AStoredPercentageAtOrBelowZero_ReadsTheUnadjustedSchedule(int percentage)
    {
        StoredScheduleWithoutTherapySettings(CircadianAdjustment.Of(new ProfileActivation { Percentage = percentage }));
        var (v1, _) = await V1Async();
        var (retrospective, _) = await RetrospectiveAsync();

        v1.BasalIob.Should().Be(BasalPart);
        retrospective.Basal.Should().Be(BasalPart);
    }

    [Fact]
    public async Task ABasalScheduleWithoutTherapySettings_TheForecastIsGivenItsRateAndTheSuspend()
    {
        var basalRate = StoredScheduleWithoutTherapySettings();
        var entries = new Mock<IEntryService>();
        entries.Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Entry { Sgv = 110, Mgdl = 110, Mills = ReadingMills },
                new Entry { Sgv = 110, Mgdl = 110, Mills = ReadingMills - 5 * Minute },
            ]);
        var treatments = new Mock<ITreatmentService>();
        treatments
            .Setup(t => t.GetDosesByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new Treatment { EventType = TreatmentTypes.CorrectionBolus, Insulin = 0.5, Mills = ReadingMills - 30 * Minute },
            ]);
        var service = new PredictionServiceTests.TestablePredictionService(
            entries.Object, Mock.Of<ICanonicalGlucoseService>(), Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(), treatments.Object, Reader(ReadingMills), _calculator, basalRate, _sensitivity.Object,
            Mock.Of<ICarbRatioResolver>(c => c.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())
                == Task.FromResult<double?>(10)),
            PredictionServiceTests.TargetsSet(), _therapy.Object, Mock.Of<IPatientInsulinRepository>(),
            new FakeTimeProvider(Reading), NullLogger<PredictionService>.Instance)
        {
            Version = "test",
        };

        await Assert.ThrowsAsync<PredictionServiceTests.StopAtIob>(() => service.GetPredictionsAsync());

        service.Profile!.CurrentBasal.Should().Be(1.0);
        service.Treatments!.Where(t => t.EventType != TreatmentTypes.TempBasal).Select(t => t.EventType)
            .Should().Equal(TreatmentTypes.CorrectionBolus);
        var suspend = service.Treatments!.Where(t => t.EventType == TreatmentTypes.TempBasal).ToList();
        suspend.Should().OnlyContain(t => t.Rate == 0);
        suspend.Sum(t => t.Duration).Should().Be(30);
    }

    // The device path: beside the same bolus and suspend, a recent device snapshot holds instead of
    // the calculation, the APS snapshot before the pump snapshot of its own status. Each is placed before
    // the fixed reading and before the wall clock, which the widget and /properties read at.

    private void ApsReports(double iob, double cob, long minutesBefore, Guid? status = null)
    {
        foreach (var anchor in new[] { ReadingMills, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() })
            _apsRows.Add(new ApsSnapshot
            {
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(anchor - minutesBefore * Minute).UtcDateTime,
                Iob = iob,
                Cob = cob,
                AidAlgorithm = AidAlgorithm.OpenAps,
                CorrelationId = status,
            });
    }

    private void PumpReports(double iob, long minutesBefore, Guid? status = null)
    {
        foreach (var anchor in new[] { ReadingMills, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() })
            _pumpRows.Add(new PumpSnapshot
            {
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(anchor - minutesBefore * Minute).UtcDateTime,
                Iob = iob,
                CorrelationId = status,
            });
    }

    private async Task EveryReaderReports(double total, decimal totalAsDecimal, double twoDecimals, string display)
    {
        var (v1, v1Hourly) = await V1Async();
        var (retrospective, retrospectiveTimeline) = await RetrospectiveAsync();

        (await ChartAsync()).Should().Be(total);
        (await AlertsAsync()).Should().Be(totalAsDecimal);
        (await WidgetAsync()).Should().Be(twoDecimals);
        (await PropertiesAsync()).Should().Be(total);
        (await PebbleAsync()).Should().Be(display);
        v1.Iob.Should().Be(total);
        v1Hourly.TotalIOB.Should().Be(total);
        retrospective.Total.Should().Be(total);
        retrospectiveTimeline.Iob.Should().Be(total);
    }

    [Fact]
    public async Task AnApsCoveredInstant_EveryReaderReportsTheApsTotal()
    {
        var status = Guid.NewGuid();
        ApsReports(iob: 1.234, cob: 12, minutesBefore: 2, status);
        PumpReports(iob: 9.876, minutesBefore: 2, status);

        await EveryReaderReports(1.234, 1.234m, 1.23, "1.23");
    }

    [Fact]
    public async Task ALaterPumpIobOfAnotherStatus_EveryReaderReportsThePumpTotal()
    {
        ApsReports(iob: 1.234, cob: 12, minutesBefore: 2);
        PumpReports(iob: 0.777, minutesBefore: 1);

        await EveryReaderReports(0.777, 0.777m, 0.78, "0.78");
    }

    [Fact]
    public async Task ADeviceSnapshotWithNoTreatments_EveryReaderReportsTheDeviceTotal()
    {
        _noTreatments = true;
        ApsReports(iob: 1.234, cob: 12, minutesBefore: 2);

        await EveryReaderReports(1.234, 1.234m, 1.23, "1.23");
    }

    [Fact]
    public async Task WithNoTreatmentAndNoDevice_TheAlertsReadNoTotalAsTheDisplaysDo()
    {
        _noTreatments = true;

        var reading = await Reader(ReadingMills).ReadTotalAsync(ReadingMills, live: false);

        reading.Iob.Iob.Should().Be(0, "the calculator counts nothing");
        reading.HasIob.Should().BeFalse();
        (await AlertsAsync()).Should().BeNull();
    }

    [Fact]
    public async Task APumpOnlyInstant_EveryReaderReportsThePumpTotal()
    {
        PumpReports(iob: 0.777, minutesBefore: 3);

        await EveryReaderReports(0.777, 0.777m, 0.78, "0.78");
    }

    private async Task<double> ChartAsync()
    {
        var basalSeries = new Mock<IBasalSeriesBuilder>();
        basalSeries
            .Setup(b => b.BuildAsync(It.IsAny<List<TempBasal>>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<IReadOnlyList<ScaleFactorInterval>>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var stage = new IobCobComputeStage(
            _calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, basalSeries.Object,
            _timeline, _segments, TestTenantCache.Create(new MemoryCache(new MemoryCacheOptions())), new CategoryReadContext(),
            NullLogger<IobCobComputeStage>.Instance);

        var result = await stage.ExecuteAsync(new ChartDataContext
        {
            StartTime = ReadingMills,
            EndTime = ReadingMills,
            IntervalMinutes = 5,
            DefaultBasalRate = 1.0,
            BolusList = [BolusBefore(ReadingMills)],
            TempBasalList = [SuspendBefore(ReadingMills)],
            ApsSnapshotList = ApsPoints(DateTime.MinValue, DateTime.MaxValue),
            PumpIobPointList = PumpPoints(DateTime.MinValue, DateTime.MaxValue),
        }, CancellationToken.None);

        return result.IobSeries.Single().Value!.Value;
    }

    private async Task<decimal?> AlertsAsync()
    {
        var deps = new SensorContextEnricherDependencies(
            Reader(ReadingMills),
            _calculator,
            _cob.Object,
            Mock.Of<ITreatmentService>(),
            Mock.Of<IDeviceEventRepository>(),
            _pump.Object,
            _aps.Object,
            CurrentBasalReaders.Over(InsulinDeliveryReaders.Over(TempBasals(ReadingMills)), _aps.Object),
            Mock.Of<IUploaderSnapshotRepository>(),
            Mock.Of<IStateSpanService>(),
            Mock.Of<IAlertRepository>(),
            Mock.Of<Nocturne.API.Services.Alerts.IDoNotDisturbNow>(),
            Mock.Of<ITargetRangeResolver>(),
            Mock.Of<IProfileActivationResolver>(),
            Mock.Of<ITherapySettingsResolver>(),
            Mock.Of<ISleepService>(),
            Mock.Of<ITrackerRepository>(),
            Mock.Of<IReservoirEstimationService>(),
            Mock.Of<Nocturne.Core.Contracts.V4.Repositories.ISensorStateReportRepository>(),
            Mock.Of<Nocturne.Core.Contracts.Glucose.ICanonicalGlucoseService>(),
            Nocturne.API.Tests.TestDoubles.InsulinDeliveryReaders.Over(),
            Mock.Of<Nocturne.Core.Contracts.Health.IFluidIntakeService>(),

            Options.Create(new AlertEvaluationOptions()));
        var enricher = new SensorContextEnricher(
            deps, new ServiceCollection().BuildServiceProvider(), new FakeTimeProvider(Reading),
            NullLogger<SensorContextEnricher>.Instance);
        var rule = new AlertRuleSnapshot(
            Id: Guid.NewGuid(), TenantId: Guid.NewGuid(), Name: "iob", ConditionType: AlertConditionType.Iob,
            ConditionParams: """{"schema_version":2,"operator":"<","value":0}""", Severity: AlertRuleSeverity.Warning,
            ClientConfiguration: "{}", SortOrder: 0, AutoResolveEnabled: false, AutoResolveParams: null);
        var asOf = Reading.UtcDateTime;

        var enriched = await enricher.EnrichAsOfAsync(
            new SensorContext { LatestValue = 110m, LatestTimestamp = asOf, TrendRate = 0m, LastReadingAt = asOf },
            [rule], asOf, CancellationToken.None);

        return enriched.IobUnits;
    }

    private async Task<double> WidgetAsync()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var entries = new Mock<IEntryService>();
        entries.Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var trackers = new Mock<ITrackerRepository>();
        trackers.Setup(t => t.GetActiveInstancesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var service = new WidgetSummaryService(
            entries.Object, Mock.Of<ICanonicalGlucoseService>(), Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(), Reader(now), InsulinDeliveryReaders.Over(),
            CurrentBasalReaders.Over(InsulinDeliveryReaders.Over(), _aps.Object), trackers.Object, Mock.Of<IEngineAlarmRelay>(),
            Mock.Of<IGlucoseStatusClassifier>(), Mock.Of<IAlertRepository>(), Mock.Of<ITargetRangeResolver>(),
            Mock.Of<ICategoryReadContext>(),
            TimeProvider.System, NullLogger<WidgetSummaryService>.Instance);

        var summary = await service.GetSummaryAsync();

        return summary.Iob;
    }

    private async Task<string?> PebbleAsync()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var entries = new Mock<IEntryService>();
        entries.Setup(e => e.QueryEntriesAsync(It.Is<EntryQuery>(q => q.Type == "sgv"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Entry { Mills = now, Sgv = 120, Mgdl = 120, Type = "sgv" }]);
        entries.Setup(e => e.QueryEntriesAsync(It.Is<EntryQuery>(q => q.Type == "cal"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var controller = new PebbleController(
            entries.Object, Reader(now), Mock.Of<IUploaderSnapshotRepository>(),
            Mock.Of<ITenantGlucoseUnits>(),
            new BolusWizardPreviewReader(Mock.Of<ITherapySettingsResolver>(), Mock.Of<ISensitivityResolver>(), Mock.Of<ITargetRangeResolver>(), new BolusWizardService()),
            TimeProvider.System, NullLogger<PebbleController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var response = (await controller.GetPebbleData(units: "mg/dl")).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PebbleResponse>().Subject;

        return response.Bgs.Single().Iob;
    }

    [Fact]
    public async Task TheWidgetsCob_ReadsTheTreatmentsItsIobWasCalculatedFrom()
    {
        await WidgetAsync();

        _cob.Verify(c => c.CalculateTotalAsync(
            It.IsAny<List<CarbIntake>>(),
            It.Is<List<Bolus>?>(b => b!.Single().Insulin == 0.5),
            It.Is<List<TempBasal>?>(t => t!.Single().Origin == TempBasalOrigin.Suspended),
            It.IsAny<PumpSuspensions>(),
            It.IsAny<long>(), true, It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ANegativeTotal_IsDisplayedTheSameWayEverywhere()
    {
        var (v1, _) = await V1Async();
        var properties = await PropertiesIobAsync();

        v1.Display.Should().Be("-0.02");
        v1.DisplayLine.Should().Be("IOB: -0.02U");
        properties["display"].Should().Be("-0.02");
        properties["displayLine"].Should().Be("IOB: -0.02U");
    }

    [Fact]
    public async Task ADeviceTotal_IsRoundedOnce_SoPropertiesSummaryAndPebbleShowTheSameValue()
    {
        _noTreatments = true;
        ApsReports(iob: 0.1246, cob: 0, minutesBefore: 2);

        var properties = await PropertiesIobAsync();

        properties["iob"].Should().Be(0.125);
        properties["display"].Should().Be("0.13");
        properties["displayLine"].Should().Be("IOB: 0.13U");
        (await SummaryIobAsync()).Should().Be(0.13);
        (await PebbleAsync()).Should().Be("0.13");
    }

    private async Task<double?> SummaryIobAsync()
    {
        var properties = new Mock<IPropertiesService>();
        properties.Setup(p => p.GetAllPropertiesAsync(It.IsAny<DData>(), It.IsAny<IobCobReading?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, object>());
        var therapySettings = new Mock<ITherapySettingsRepository>();
        therapySettings.Setup(t => t.GetDefaultsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        therapySettings.Setup(t => t.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var ddata = new Mock<IDDataService>();
        ddata.Setup(d => d.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DData());
        var service = new SummaryService(
            ddata.Object, properties.Object, Reader(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ActiveProfileResolverMock.WithDefault().Object, therapySettings.Object,
            new ProfileVersionCache(TestTenantCache.Create()), Mock.Of<IProfileProjectionService>(), TimeProvider.System, NullLogger<SummaryService>.Instance);

        return (await service.GetSummaryAsync()).State.Iob;
    }

    private async Task<object?> PropertiesAsync() => (await PropertiesIobAsync())["iob"];

    private async Task<Dictionary<string, object?>> PropertiesIobAsync()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = new Mock<IDDataService>();
        ddata.Setup(d => d.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DData());
        var service = new PropertiesService(
            ddata.Object, NullLogger<PropertiesService>.Instance, Reader(now),
            Mock.Of<IAr2Service>(), Mock.Of<IDeviceAgeService>(), Mock.Of<ITherapySettingsResolver>(), Mock.Of<ICarbRatioResolver>(), Mock.Of<ISensitivityResolver>(), Mock.Of<ICobCalculator>(),
            Mock.Of<IBasalRateResolver>(),
            new BolusWizardPreviewReader(Mock.Of<ITherapySettingsResolver>(), Mock.Of<ISensitivityResolver>(), Mock.Of<ITargetRangeResolver>(), new BolusWizardService()), new OpenApsService(),
            Mock.Of<IDeviceStatusExtrasRepository>(), Mock.Of<ITenantGlucoseUnits>(), TimeProvider.System, Options.Create(new DbSizeOptions()));

        var properties = await service.GetPropertiesAsync(["iob"], CancellationToken.None);

        return (Dictionary<string, object?>)properties["iob"];
    }

    [Fact]
    public async Task V1Iob_TakesASnapshotStampedAfterTheInstant_OnlyWithoutARequestedTime()
    {
        // A device clock two minutes ahead: live, the snapshot is the present; at a requested
        // time it is later data.
        _apsRows.Add(new ApsSnapshot
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(ReadingMills + 2 * Minute).UtcDateTime,
            Iob = 1.5,
            AidAlgorithm = AidAlgorithm.OpenAps,
        });
        var controller = V1(Reader(ReadingMills));

        var atTime = (await controller.GetCurrentIob(time: ReadingMills)).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<IobResult>().Subject;
        var live = (await controller.GetCurrentIob()).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<IobResult>().Subject;

        atTime.Iob.Should().Be(Total);
        live.Iob.Should().Be(1.5);
    }

    [Fact]
    public async Task V1Treatments_IsTheCalculatedTotal()
    {
        var controller = V1(Reader(ReadingMills));

        var result = (await controller.GetIobFromTreatments(time: ReadingMills)).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<IobResult>().Subject;

        result.Iob.Should().Be(Total);
        result.BolusIob.Should().Be(BolusPart);
        result.BasalIob.Should().Be(BasalPart);
    }

    [Fact]
    public async Task V1Treatments_OverAPumpSuspensionNoTempBasalCovers_WithholdsTheScheduledBasal_AsASuspendedTempDoes()
    {
        var noTemps = new Mock<ITempBasalRepository>();
        noTemps
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var suspended = MockStateSpans.With(MockStateSpans.Suspension(ReadingMills - 30 * Minute, ReadingMills));
        var controller = V1(Reader(ReadingMills, temps: noTemps.Object, spans: suspended.Object));

        var result = (await controller.GetIobFromTreatments(time: ReadingMills)).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<IobResult>().Subject;

        result.Iob.Should().Be(Total);
        result.BasalIob.Should().Be(BasalPart);
    }

    private ITempBasalRepository Temps(params TempBasal[] temps)
    {
        var repository = new Mock<ITempBasalRepository>();
        repository
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(temps);
        return repository.Object;
    }

    private async Task<IobResult> V1TreatmentsOverASuspensionLeftOpen(params TempBasal[] temps)
    {
        var suspended = MockStateSpans.With(MockStateSpans.Suspension(ReadingMills - 30 * Minute, null));
        var controller = V1(Reader(ReadingMills, temps: Temps(temps), spans: suspended.Object));

        return (await controller.GetIobFromTreatments(time: ReadingMills)).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<IobResult>().Subject;
    }

    [Fact]
    public async Task V1Treatments_OverAPumpSuspensionLeftOpen_WithNoLaterDelivery_WithholdsTheScheduledBasalToTheReading()
    {
        var result = await V1TreatmentsOverASuspensionLeftOpen();

        result.Iob.Should().Be(Total);
        result.BasalIob.Should().Be(BasalPart);
    }

    /// <remarks>
    /// The temp at the schedule's rate from 15 minutes before the reading ends the suspension there, so
    /// only the three oldest chunks are withheld: (0.96296 + 0.94444 + 0.922216) / 12 = 0.236 U. The
    /// bolus at the suspension's start is not after it, so it does not end it.
    /// </remarks>
    [Fact]
    public async Task V1Treatments_OverAPumpSuspensionLeftOpen_EndsItAtALaterTempBasal()
    {
        var result = await V1TreatmentsOverASuspensionLeftOpen(new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(ReadingMills - 15 * Minute).UtcDateTime,
            EndTimestamp = Reading.UtcDateTime,
            Rate = 1.0,
            Origin = TempBasalOrigin.Algorithm,
        });

        result.BasalIob.Should().Be(-0.236);
        result.Iob.Should().Be(0.225);
    }

    [Fact]
    public async Task V1Hourly_ReadsTempBasalsUpToTheChartsLimit()
    {
        var temps = new Mock<ITempBasalRepository>();
        temps
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var controller = V1(Reader(ReadingMills, temps: temps.Object));

        await controller.GetHourlyIob(intervalMinutes: 5, hours: 168, startTime: ReadingMills - 168 * 60 * Minute);

        temps.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            ChartDataService.TempBasalQueryLimit, It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task V1Hourly_ReadsNothingStartingAfterTheLastSlot()
    {
        DateTime? bolusTo = null, tempTo = null;
        var boluses = new Mock<IBolusRepository>();
        boluses
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback((DateTime? _, DateTime? to, string? _, string? _, int _, int _, bool _, BolusKind? _, DateTime? _, Guid? _, CancellationToken _) => bolusTo = to)
            .ReturnsAsync([]);
        var temps = new Mock<ITempBasalRepository>();
        temps
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((DateTime? _, DateTime? to, string? _, string? _, int _, int _, bool _, CancellationToken _) => tempTo = to)
            .ReturnsAsync([]);
        var controller = V1(Reader(ReadingMills, boluses: boluses.Object, temps: temps.Object));

        await controller.GetHourlyIob(intervalMinutes: 5, hours: 1, startTime: ReadingMills - 55 * Minute);

        var lastSlot = DateTimeOffset.FromUnixTimeMilliseconds(ReadingMills).UtcDateTime;
        bolusTo.Should().Be(lastSlot);
        tempTo.Should().Be(lastSlot);
    }

    [Fact]
    public async Task V1Hourly_AsksTheReaderForItsSlotsWithoutCarbs()
    {
        var series = new Mock<IIobCobSeriesReader>();
        series
            .Setup(r => r.ReadSeriesAsync(It.IsAny<IobCobSeriesWindow>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobSeriesReading([], [], [], [], PumpSuspensions.None, await _timelines.Object.BuildAsync(0, 1), new ScheduledBasal([], [])));
        var controller = new IobController(
            _calculator, Reader(ReadingMills), series.Object, new FakeTimeProvider(Reading));
        using var cts = new CancellationTokenSource();

        await controller.GetHourlyIob(intervalMinutes: 5, hours: 1, startTime: ReadingMills - 55 * Minute, cts.Token);

        series.Verify(r => r.ReadSeriesAsync(
            new IobCobSeriesWindow(ReadingMills - 55 * Minute, ReadingMills, 5 * Minute), ReadingMills, false, cts.Token), Times.Once);
    }

    [Fact]
    public async Task V1Hourly_CountsAnOpenSuspendThatBeganTenHoursBeforeTheFirstSlot()
    {
        var firstSlot = ReadingMills - 55 * Minute;
        var suspend = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(firstSlot - 10 * 60 * Minute).UtcDateTime,
            Rate = 0,
            Origin = TempBasalOrigin.Suspended,
        };
        var temps = new Mock<ITempBasalRepository>();
        temps
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, CancellationToken _) =>
                new[] { suspend }.Where(t => t.StartTimestamp >= from && t.StartTimestamp <= to).ToList());
        _noTreatments = true;

        var hourly = (await V1(Reader(ReadingMills, temps: temps.Object))
                .GetHourlyIob(intervalMinutes: 5, hours: 1, startTime: firstSlot)).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<HourlyIobResponse>().Subject;

        hourly.Data[0].BasalIOB.Should().BeLessThan(0);
    }

    private async Task<(IobResult Current, HourlyIobData Reading)> V1Async()
    {
        var controller = V1(Reader(ReadingMills));

        var current = (await controller.GetCurrentIob(time: ReadingMills)).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<IobResult>().Subject;
        var hourly = (await controller.GetHourlyIob(intervalMinutes: 5, hours: 1, startTime: ReadingMills - 55 * Minute)).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<HourlyIobResponse>().Subject;

        return (current, hourly.Data.Single(d => d.TimeSlot == ReadingMills));
    }

    private async Task<(IobData Point, RetrospectiveDataPoint Timeline)> RetrospectiveAsync()
    {
        var entries = new Mock<IEntryService>();
        entries.Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var reader = Reader(ReadingMills);
        var controller = new RetrospectiveController(
            entries.Object, TempBasals(ReadingMills), Boluses(ReadingMills), Mock.Of<IPumpSnapshotRepository>(), _segments, ExtendedBolusSchedules.Of(_segments), MockStateSpans.Empty().Object, reader, reader,
            new CategoryReadContext(), TimeProvider.System, NullLogger<RetrospectiveController>.Instance);
        var http = new DefaultHttpContext();
        http.Items["GrantedScopes"] = new HashSet<string> { Scope.GlucoseRead, Scope.TreatmentsRead };
        controller.ControllerContext = new ControllerContext { HttpContext = http };

        var point = (await controller.GetRetrospectiveData(ReadingMills)).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RetrospectiveDataResponse>().Subject;
        var timeline = (await controller.GetRetrospectiveTimeline(Reading.ToString("yyyy-MM-dd"))).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RetrospectiveTimelineResponse>().Subject;

        return (point.Iob!, timeline.Data!.Single(d => d.Time == ReadingMills));
    }
}
