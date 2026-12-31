using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Platform;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;

namespace Nocturne.API.Tests.Services.Platform;

/// <summary>
/// A clock face reads only the parts its layout holds, and only those its reader may read.
/// </summary>
[Trait("Category", "Unit")]
public class ClockFaceDataServiceTests
{
    private readonly Mock<IIobCobReader> _iobCob = new(MockBehavior.Strict);
    private readonly Mock<IChartDataService> _charts = new(MockBehavior.Strict);
    private readonly Mock<ISensorGlucoseRepository> _glucose = new(MockBehavior.Strict);
    private readonly Mock<IStatisticsService> _statistics = new(MockBehavior.Strict);
    private readonly Mock<ITrackerRepository> _trackers = new(MockBehavior.Strict);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 28, 6, 0, 0, TimeSpan.Zero));
    private readonly Mock<IPredictionService> _predictions = new(MockBehavior.Strict);

    public ClockFaceDataServiceTests()
    {
        _predictions.Setup(p => p.MarkEstimateAsync(It.IsAny<GlucosePredictionResponse>(), It.IsAny<CancellationToken>()))
            .Callback((GlucosePredictionResponse forecast, CancellationToken _) => forecast.IsEstimate = true)
            .Returns(Task.CompletedTask);
    }

    private ClockFaceDataService Service() => new(
        _iobCob.Object, CurrentBasalReaders.Over(InsulinDeliveryReaders.Over()), _charts.Object,
        _glucose.Object, _statistics.Object, _trackers.Object,
        new ConfigurationBuilder().Build(), _time, NullLogger<ClockFaceDataService>.Instance, _predictions.Object);

    [Fact]
    public async Task AFaceWithNoDataElements_ReadsNothing()
    {
        var data = await Service().ReadAsync(
            Face(new ClockElement { Type = "sg" }, new ClockElement { Type = "time" }),
            AllScopes, CancellationToken.None);

        data.Iob.Should().BeNull();
        data.Basal.Should().BeNull();
        data.Summaries.Should().BeEmpty();
        data.Trackers.Should().BeEmpty();
    }

    [Fact]
    public async Task AReaderWithoutTheScope_ReadsNoneOfThePart()
    {
        var data = await Service().ReadAsync(
            Face(
                new ClockElement { Type = "iob" },
                new ClockElement { Type = "basal" },
                new ClockElement { Type = "trackers" },
                new ClockElement { Type = "forecast" }),
            new HashSet<string> { Scope.GlucoseRead }, CancellationToken.None);

        data.Iob.Should().BeNull();
        data.Basal.Should().BeNull();
        data.Trackers.Should().BeEmpty();
        data.Forecasts.Should().BeEmpty();
    }

    [Fact]
    public async Task OnBoardFigures_AreRoundedAsTheOverviewRoundsThemAndAnUnknownOneIsLeftOut()
    {
        _iobCob.Setup(r => r.ReadFreshTotalAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobReading(
                new IobResult { Iob = 1.2349, ReportedByDevice = true }, new CobResult(), new IobCobInputs([], [], [], PumpSuspensions.None)));

        var data = await Service().ReadAsync(
            Face(new ClockElement { Type = "iob" }, new ClockElement { Type = "cob" }), AllScopes, CancellationToken.None);

        data.Iob.Should().Be(1.23);
        data.Cob.Should().BeNull();
    }

    [Fact]
    public async Task ASummary_ReadsTimeInRangeOverTheHoursItNames()
    {
        _glucose.Setup(g => g.GetForAnalyticsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), GlucoseStreams.Canonical))
            .ReturnsAsync([new SensorGlucose(), new SensorGlucose()]);
        _statistics.Setup(s => s.CalculateTimeInRange(It.IsAny<IEnumerable<SensorGlucose>>(), null))
            .Returns(new TimeInRangeMetrics
            {
                Percentages = new TimeInRangePercentages { VeryLow = 1, Low = 2, Target = 80, High = 12, VeryHigh = 5 },
            });

        var data = await Service().ReadAsync(
            Face(new ClockElement { Type = "summary", Hours = 6 }, new ClockElement { Type = "summary", Hours = 7 }),
            new HashSet<string> { Scope.GlucoseRead }, CancellationToken.None);

        data.Summaries.Select(s => s.Hours).Should().BeEquivalentTo([6, 3]);
        data.Summaries.Should().AllSatisfy(s =>
        {
            s.InRangePercent.Should().Be(80);
            s.BelowPercent.Should().Be(3);
            s.AbovePercent.Should().Be(17);
            s.Readings.Should().Be(2);
        });
    }

    [Fact]
    public async Task ATrackerElement_ReadsOnlyTheTrackerItNames()
    {
        var site = Guid.NewGuid();
        var sensor = Guid.NewGuid();
        _trackers.Setup(t => t.GetActiveInstancesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([Running(site, "Site"), Running(sensor, "Sensor")]);

        var data = await Service().ReadAsync(
            Face(new ClockElement { Type = "tracker", DefinitionId = site }),
            new HashSet<string> { Scope.AlertsRead }, CancellationToken.None);

        data.Trackers.Select(t => t.Name).Should().Equal("Site");
    }

    [Fact]
    public async Task ATrackersElement_ServesOnlyTheTrackersItSelects()
    {
        _trackers.Setup(t => t.GetActiveInstancesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                Running(Guid.NewGuid(), "Site", TrackerCategory.Cannula),
                Running(Guid.NewGuid(), "Sensor", TrackerCategory.Sensor),
            ]);

        var data = await Service().ReadAsync(
            Face(new ClockElement { Type = "trackers", Categories = ["Sensor"] }),
            new HashSet<string> { Scope.AlertsRead }, CancellationToken.None);

        // Anyone holding the link reads the payload, so a tracker no element selects is never in it.
        data.Trackers.Select(t => t.Name).Should().Equal("Sensor");
    }

    [Fact]
    public async Task TwoElementsWithDifferentThresholds_GetTheirOwnShowTimeForTheSameTracker()
    {
        var sensor = Guid.NewGuid();
        var run = Running(sensor, "Sensor", TrackerCategory.Sensor, dashboardVisibility: DashboardVisibility.Always,
            (NotificationUrgency.Warn, 48), (NotificationUrgency.Urgent, 70));
        _trackers.Setup(t => t.GetActiveInstancesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([run]);

        var data = await Service().ReadAsync(
            Face(
                new ClockElement { Type = "tracker", DefinitionId = sensor, VisibilityThreshold = "warn" },
                new ClockElement { Type = "trackers", VisibilityThreshold = "Urgent" },
                new ClockElement { Type = "trackers", VisibilityThreshold = "off" },
                new ClockElement { Type = "trackers" }),
            new HashSet<string> { Scope.AlertsRead }, CancellationToken.None);

        data.Trackers.Should().ContainSingle().Which.ShownFrom.Should().BeEquivalentTo(
            new Dictionary<string, DateTime>
            {
                ["warn"] = run.StartedAt.AddHours(48),
                ["Urgent"] = run.StartedAt.AddHours(70),
                [""] = run.StartedAt,
            });
    }

    [Fact]
    public async Task ATrackerThatHasReachedNoStep_CarriesNoUrgency()
    {
        var sensor = Guid.NewGuid();
        var run = Running(sensor, "Sensor", TrackerCategory.Sensor, dashboardVisibility: DashboardVisibility.Always,
            (NotificationUrgency.Warn, 48));
        _trackers.Setup(t => t.GetActiveInstancesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([run]);

        var data = await Service().ReadAsync(
            Face(new ClockElement { Type = "trackers" }),
            new HashSet<string> { Scope.AlertsRead }, CancellationToken.None);

        data.Trackers.Should().ContainSingle().Which.Urgency.Should().BeNull();
    }

    [Fact]
    public async Task ATrackerNoElementEverShows_IsNotServed()
    {
        _trackers.Setup(t => t.GetActiveInstancesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([Running(Guid.NewGuid(), "Site", TrackerCategory.Cannula)]);

        var data = await Service().ReadAsync(
            Face(
                new ClockElement { Type = "trackers", VisibilityThreshold = "off" },
                new ClockElement { Type = "trackers", VisibilityThreshold = "urgent" }),
            new HashSet<string> { Scope.AlertsRead }, CancellationToken.None);

        data.Trackers.Should().BeEmpty();
    }

    [Fact]
    public async Task AnUnknownThreshold_ReadsAsAlways_AndKeepsItsOwnKey()
    {
        var run = Running(Guid.NewGuid(), "Site", TrackerCategory.Cannula);
        _trackers.Setup(t => t.GetActiveInstancesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([run]);

        var data = await Service().ReadAsync(
            Face(new ClockElement { Type = "trackers", VisibilityThreshold = "critical" }),
            new HashSet<string> { Scope.AlertsRead }, CancellationToken.None);

        data.Trackers.Single().ShownFrom.Should().BeEquivalentTo(
            new Dictionary<string, DateTime> { ["critical"] = run.StartedAt });
    }

    [Theory]
    [InlineData(0, 30, 6)]
    [InlineData(25, 30, 11)]
    [InlineData(25, 60, 17)]
    public async Task AForecast_IsReadFromNow_NotFromTheStartOfTheCurve(int curveAgeMinutes, int minutesAhead, int index)
    {
        _predictions.Setup(p => p.GetPredictionsAsync(null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlucosePredictionResponse
            {
                Timestamp = _time.GetUtcNow().AddMinutes(-curveAgeMinutes),
                IntervalMinutes = 5,
                Predictions = new PredictionCurves { Default = [.. Enumerable.Range(0, 48).Select(i => 100.0 + i)] },
            });

        var data = await Service().ReadAsync(
            Face(new ClockElement { Type = "forecast", MinutesAhead = minutesAhead }),
            AllScopes, CancellationToken.None);

        data.Forecasts.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Mgdl = 100.0 + index, IsEstimate = true });
    }

    [Theory]
    [InlineData(MissingTherapySetting.InsulinActionTime)]
    [InlineData(MissingTherapySetting.Sensitivity)]
    public async Task AForecastRefusedForAMissingSetting_LeavesTheForecastAndTheChartsForecastBlank(MissingTherapySetting missing)
    {
        _charts.Setup(c => c.GetDashboardChartDataAsync(
                It.IsAny<long>(), It.IsAny<long>(), 5, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DashboardChartData());
        _predictions.Setup(p => p.GetPredictionsAsync(null, null, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NoForecastException(missing, "no forecast"));

        var data = await Service().ReadAsync(
            Face(new ClockElement { Type = "forecast", MinutesAhead = 30 }), AllScopes, CancellationToken.None);
        var chart = await Service().ReadChartAsync(
            Face(new ClockElement { Type = "chart", ChartConfig = new ClockChartConfig { ShowPredictions = true } }),
            AllScopes, CancellationToken.None);

        data.Forecasts.Should().BeEmpty();
        chart.Predictions.Should().BeNull();
    }

    [Fact]
    public async Task AChart_WhoseOwnerLostTheTreatments_KeepsItsGlucoseAndLosesOnlyThem()
    {
        _charts.Setup(c => c.GetDashboardChartDataAsync(
                It.IsAny<long>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new DashboardChartData
            {
                GlucoseData = [new GlucosePointDto { Time = 1, Sgv = 120 }],
                BolusMarkers = [new BolusMarkerDto { Time = 1, Insulin = 2 }],
                CarbMarkers = [new CarbMarkerDto { Time = 1, Carbs = 30 }],
                IobSeries = [new TimeSeriesPoint { Timestamp = 1, Value = 2 }],
                MaxIob = 2,
                DeviceEventMarkers = [new DeviceEventMarkerDto { Time = 1 }],
            });
        var face = Face(new ClockElement
        {
            Type = "chart",
            ChartConfig = new ClockChartConfig { ShowIob = true, ShowDeviceEvents = true, ShowPredictions = true },
        });

        var served = await Service().ReadChartAsync(
            face, new HashSet<string> { Scope.GlucoseRead, Scope.DevicesRead }, CancellationToken.None);

        served.Chart!.GlucoseData.Should().ContainSingle();
        served.Chart.DeviceEventMarkers.Should().ContainSingle();
        served.Chart.BolusMarkers.Should().BeEmpty();
        served.Chart.CarbMarkers.Should().BeEmpty();
        served.Chart.IobSeries.Should().BeEmpty();
        served.Chart.MaxIob.Should().Be(0);
        served.Predictions.Should().BeNull();

        (await Service().ReadChartAsync(face, new HashSet<string> { Scope.TreatmentsRead }, CancellationToken.None))
            .Chart.Should().BeNull("a chart without its glucose is not drawn");
    }

    [Fact]
    public async Task AChart_CarriesNoFieldItsTracksDoNotDraw()
    {
        _charts.Setup(c => c.GetDashboardChartDataAsync(
                It.IsAny<long>(), It.IsAny<long>(), 5, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DashboardChartData
            {
                GlucoseGapLimitMinutes = 15,
                GlucoseData = [new GlucosePointDto { Time = 1, Sgv = 120, DataSource = "xdrip", Direction = "Flat", StartsRun = true, OutsideSensorRange = SensorRangeSide.Above }],
                BolusMarkers = [new BolusMarkerDto { Time = 1, Insulin = 2, TreatmentId = "t1", RecordId = Guid.NewGuid(), DataSource = "loop" }],
                CarbMarkers = [new CarbMarkerDto { Time = 1, Carbs = 40, Label = "Pizza at Joe's", TreatmentId = "t2" }],
                DeviceEventMarkers = [new DeviceEventMarkerDto
                {
                    Time = 1, Notes = "Site on left arm", TreatmentId = "t3", Renewal = LegacyConsumableKind.Site,
                }],
                BgCheckMarkers = [new BgCheckMarkerDto { Time = 1, Glucose = 110 }],
                SystemEventMarkers = [new SystemEventMarkerDto { Id = "s1", Code = "E12" }],
                PumpModeSpans = [new ChartStateSpanDto { Id = "p1", State = "Suspended" }],
                ProfileSpans = [new ChartStateSpanDto { Id = "p2", State = "Weekend" }],
                TempBasalSpans =
                [
                    new ChartStateSpanDto
                    {
                        Id = "b1",
                        Metadata = new Dictionary<string, object> { ["rate"] = 0.4, ["notes"] = "Exercise" },
                    },
                ],
            });

        var chart = (await Service().ReadChartAsync(
            Face(new ClockElement
            {
                Type = "chart",
                ChartConfig = new ClockChartConfig { ShowCarbs = true, ShowBasal = true, ShowDeviceEvents = true },
            }),
            AllScopes, CancellationToken.None)).Chart!;

        chart.GlucoseData.Should().ContainSingle().Which.DataSource.Should().BeNull();
        chart.GlucoseData[0].StartsRun.Should().BeTrue();
        chart.GlucoseData[0].OutsideSensorRange.Should().BeNull();
        chart.GlucoseMax.Should().Be(120);
        chart.GlucoseGapLimitMinutes.Should().Be(15);
        chart.BolusMarkers.Should().ContainSingle().Which.TreatmentId.Should().BeNull();
        chart.BolusMarkers[0].RecordId.Should().BeNull();
        chart.BolusMarkers[0].DataSource.Should().BeNull();
        chart.CarbMarkers.Should().ContainSingle().Which.Label.Should().BeNull();
        chart.DeviceEventMarkers.Should().ContainSingle().Which.Notes.Should().BeNull();
        chart.DeviceEventMarkers[0].Renewal.Should().Be(LegacyConsumableKind.Site);
        chart.BgCheckMarkers.Should().BeEmpty();
        chart.SystemEventMarkers.Should().BeEmpty();
        chart.PumpModeSpans.Should().BeEmpty();
        chart.ProfileSpans.Should().BeEmpty();
        chart.TempBasalSpans.Should().ContainSingle().Which.Metadata.Should().BeEquivalentTo(
            new Dictionary<string, object> { ["rate"] = 0.4 });
    }

    [Fact]
    public async Task AChartForecast_CarriesOnlyTheCurvesTheTimeTheyStartAtAndTheEstimateMark()
    {
        _charts.Setup(c => c.GetDashboardChartDataAsync(
                It.IsAny<long>(), It.IsAny<long>(), 5, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DashboardChartData());
        var startedAt = _time.GetUtcNow().AddMinutes(-7);
        _predictions.Setup(p => p.GetPredictionsAsync(null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlucosePredictionResponse
            {
                Timestamp = startedAt,
                IntervalMinutes = 10,
                CurrentBg = 111,
                Delta = -3,
                EventualBg = 99,
                Iob = 2.5,
                Cob = 30,
                SensitivityRatio = 1.2,
                Algorithm = AidAlgorithm.Loop,
                Predictions = new PredictionCurves
                {
                    Default = [100, 101],
                    IobOnly = [102],
                    Uam = [103],
                    Cob = [104],
                    ZeroTemp = [105],
                },
            });

        var forecast = (await Service().ReadChartAsync(
            Face(new ClockElement { Type = "chart", ChartConfig = new ClockChartConfig { ShowPredictions = true } }),
            AllScopes, CancellationToken.None)).Predictions!;

        forecast.Should().BeEquivalentTo(new GlucosePredictionResponse
        {
            Timestamp = startedAt,
            IntervalMinutes = 10,
            IsEstimate = true,
            Predictions = new PredictionCurves
            {
                Default = [100, 101],
                IobOnly = [102],
                Uam = [103],
                Cob = [104],
                ZeroTemp = [105],
            },
        });
    }

    private static ClockElement ForecastChart(string? mode, int minutes = 240) => new()
    {
        Type = "chart",
        ChartConfig = new ClockChartConfig { ShowPredictions = true, PredictionDisplayMode = mode!, PredictionMinutes = minutes },
    };

    private async Task<GlucosePredictionResponse?> ForecastServed(
        int intervalMinutes, int lagMinutes, params ClockElement[] elements)
    {
        _charts.Setup(c => c.GetDashboardChartDataAsync(
                It.IsAny<long>(), It.IsAny<long>(), 5, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DashboardChartData());
        _predictions.Setup(p => p.GetPredictionsAsync(null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlucosePredictionResponse
            {
                Timestamp = _time.GetUtcNow().AddMinutes(-lagMinutes),
                IntervalMinutes = intervalMinutes,
                Predictions = new PredictionCurves
                {
                    Default = [.. Enumerable.Range(0, 20).Select(i => 100.0 + i)],
                    IobOnly = [.. Enumerable.Range(0, 20).Select(i => 200.0 + i)],
                    Uam = [.. Enumerable.Range(0, 20).Select(i => 300.0 + i)],
                    Cob = [.. Enumerable.Range(0, 20).Select(i => 400.0 + i)],
                    ZeroTemp = [.. Enumerable.Range(0, 20).Select(i => 500.0 + i)],
                },
            });
        return (await Service().ReadChartAsync(Face(elements), AllScopes, CancellationToken.None)).Predictions;
    }

    [Fact]
    public async Task AFaceInMainMode_IsServedOnlyTheMainCurve()
    {
        var served = (await ForecastServed(5, 0, ForecastChart("main")))!.Predictions;

        served.Default.Should().HaveCount(20);
        served.IobOnly.Should().BeNullOrEmpty();
        served.Uam.Should().BeNullOrEmpty();
        served.Cob.Should().BeNullOrEmpty();
        served.ZeroTemp.Should().BeNullOrEmpty();
    }

    [Theory]
    [InlineData("iob", 2)]
    [InlineData("uam", 3)]
    [InlineData("cob", 4)]
    [InlineData("zt", 5)]
    public async Task AFaceInASingleCurveMode_IsServedOnlyThatCurve(string mode, int hundreds)
    {
        var served = (await ForecastServed(5, 0, ForecastChart(mode)))!.Predictions;

        var present = new[] { served.Default, served.IobOnly, served.Uam, served.Cob, served.ZeroTemp }
            .Where(c => c is { Count: > 0 }).ToList();
        present.Should().ContainSingle().Which.Should().OnlyContain(v => (int)v / 100 == hundreds);
    }

    [Theory]
    [InlineData("lines")]
    [InlineData("cone")]
    [InlineData(null)]
    public async Task AFaceInLinesOrConeMode_IsServedEveryCurve(string? mode)
    {
        var served = (await ForecastServed(5, 0, ForecastChart(mode)))!.Predictions;

        new[] { served.Default, served.IobOnly, served.Uam, served.Cob, served.ZeroTemp }
            .Should().OnlyContain(c => c != null && c.Count == 20);
    }

    [Fact]
    public async Task AFaceInAModeTheChartDoesNotDraw_IsServedNoCurve()
    {
        var served = (await ForecastServed(5, 0, ForecastChart("not-a-mode")))!.Predictions;

        new[] { served.Default, served.IobOnly, served.Uam, served.Cob, served.ZeroTemp }
            .Should().OnlyContain(c => c == null || c.Count == 0);
    }

    [Fact]
    public async Task ChartsInDifferentModes_AreServedTheUnionOfTheirCurves()
    {
        var served = (await ForecastServed(5, 0, ForecastChart("uam"), ForecastChart("zt")))!.Predictions;

        served.Uam.Should().HaveCount(20);
        served.ZeroTemp.Should().HaveCount(20);
        served.Default.Should().BeNullOrEmpty();
        served.IobOnly.Should().BeNullOrEmpty();
        served.Cob.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task AChartThatDrawsNoForecast_AddsNoCurveToTheUnion()
    {
        var quiet = new ClockElement
        {
            Type = "chart",
            ChartConfig = new ClockChartConfig { ShowPredictions = false, PredictionDisplayMode = "lines" },
        };

        var served = (await ForecastServed(5, 0, ForecastChart("main"), quiet))!.Predictions;

        served.Default.Should().HaveCount(20);
        served.Uam.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task EveryCurve_IsCutAtTheWidestMinutesAmongTheCharts_IncludingTheMinuteItself()
    {
        var served = (await ForecastServed(5, 0, ForecastChart("lines", 15), ForecastChart("lines", 30)))!.Predictions;

        served.Default.Should().HaveCount(7);
        served.IobOnly.Should().HaveCount(7);
        served.Uam.Should().HaveCount(7);
        served.Cob.Should().HaveCount(7);
        served.ZeroTemp.Should().HaveCount(7);
    }

    [Fact]
    public async Task TheCut_IsCountedFromTheMinuteTheChartIsDrawnAt_NotFromTheForecastsStart()
    {
        var served = (await ForecastServed(5, 10, ForecastChart("main", 15)))!.Predictions;

        served.Default.Should().HaveCount(6);
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(10, 2)]
    public async Task ThePointsKept_FollowTheForecastsInterval_AndAMissingOneIsFiveMinutes(int interval, int kept)
    {
        var served = (await ForecastServed(interval, 0, ForecastChart("main", 15)))!.Predictions;

        served.Default.Should().HaveCount(kept);
    }

    [Fact]
    public async Task EachCurve_IsCutAtTheWidestMinutesOfTheChartsThatDrawIt()
    {
        var served = (await ForecastServed(5, 0, ForecastChart("main", 240), ForecastChart("iob", 15)))!.Predictions;

        served.Default.Should().HaveCount(20);
        served.IobOnly.Should().HaveCount(4);
        served.Uam.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task AConesCurves_KeepTheConesWindow_BesideAShorterSingleCurveChart()
    {
        var served = (await ForecastServed(5, 0, ForecastChart("cone", 30), ForecastChart("main", 15)))!.Predictions;

        served.Default.Should().HaveCount(7);
        served.IobOnly.Should().HaveCount(7);
        served.ZeroTemp.Should().HaveCount(7);
    }

    [Fact]
    public async Task TheCut_IsCountedFromTheMinuteNotTheSecond()
    {
        _time.Advance(TimeSpan.FromSeconds(30));

        var served = (await ForecastServed(5, 10, ForecastChart("main", 15)))!.Predictions;

        served.Default.Should().HaveCount(5);
    }

    [Fact]
    public async Task AForecastStartedAnHourAgo_IsServedEveryPointUpToTheDrawnWindow()
    {
        var served = (await ForecastServed(5, 60, ForecastChart("main", 15)))!.Predictions;

        served.Default.Should().HaveCount(16);
    }

    [Fact]
    public async Task AFaceWithNoChartThatShowsPredictions_IsServedNoForecast()
    {
        var quiet = new ClockElement { Type = "chart", ChartConfig = new ClockChartConfig { ShowPredictions = false } };

        (await ForecastServed(5, 0, quiet)).Should().BeNull();
    }

    [Fact]
    public async Task ABasalTrack_DrawsAnExtendedBolusWithoutTheRecordOfTheBolus()
    {
        static CountedBolusDrawingDto Drawn(CountedByBolusDto? bolus) => new()
        {
            Rate = 2.5,
            ExtendedBolusRate = 1.5,
            Origin = BasalDeliveryOrigin.ExtendedBolus,
            FillColor = ChartColor.InsulinExtendedBolus,
            StrokeColor = ChartColor.InsulinExtendedBolus,
            CountedByBolus = bolus,
        };
        _charts.Setup(c => c.GetDashboardChartDataAsync(
                It.IsAny<long>(), It.IsAny<long>(), 5, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DashboardChartData
            {
                BasalSeries =
                [
                    new BasalPoint
                    {
                        Timestamp = 1, Rate = 1, ScheduledRate = 1, IsMomentary = true, Origin = BasalDeliveryOrigin.Scheduled,
                        FillColor = ChartColor.InsulinBasal, StrokeColor = ChartColor.InsulinBolus,
                        Drawn = Drawn(new() { TreatmentId = "b", Time = 1, Insulin = 5 }),
                    },
                    new BasalPoint { Timestamp = 2, Origin = BasalDeliveryOrigin.Unknown },
                ],
            });

        var chart = (await Service().ReadChartAsync(
            Face(new ClockElement { Type = "chart", ChartConfig = new ClockChartConfig { ShowBasal = true, ShowBolus = false } }),
            AllScopes, CancellationToken.None)).Chart!;

        chart.BasalSeries.Should().BeEquivalentTo(
        [
            new BasalPoint
            {
                Timestamp = 1, Rate = 1, ScheduledRate = 1, IsMomentary = true, Origin = BasalDeliveryOrigin.Scheduled,
                FillColor = ChartColor.InsulinBasal, StrokeColor = ChartColor.InsulinBolus,
                Drawn = Drawn(null),
            },
            new BasalPoint { Timestamp = 2, Origin = BasalDeliveryOrigin.Unknown },
        ]);
    }

    [Fact]
    public async Task AFaceWithNoChart_ReadsNoChart()
    {
        var chart = await Service().ReadChartAsync(
            Face(new ClockElement { Type = "iob" }), AllScopes, CancellationToken.None);

        chart.Chart.Should().BeNull();
        chart.Predictions.Should().BeNull();
    }

    [Fact]
    public async Task AChart_CarriesOnlyTheTracksItDraws()
    {
        _charts.Setup(c => c.GetDashboardChartDataAsync(
                It.IsAny<long>(), It.IsAny<long>(), 5, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DashboardChartData
            {
                GlucoseData = [new GlucosePointDto { Time = 1, Sgv = 120 }],
                BolusMarkers = [new BolusMarkerDto()],
                CarbMarkers = [new CarbMarkerDto()],
                DeviceEventMarkers = [new DeviceEventMarkerDto()],
                TrackerMarkers = [new TrackerMarkerDto()],
            });

        var chart = await Service().ReadChartAsync(
            Face(new ClockElement
            {
                Type = "chart",
                ChartConfig = new ClockChartConfig { ShowBolus = true, ShowCarbs = false },
            }),
            AllScopes, CancellationToken.None);

        chart.Chart!.GlucoseData.Should().ContainSingle();
        chart.Chart.BolusMarkers.Should().ContainSingle();
        chart.Chart.CarbMarkers.Should().BeEmpty();
        chart.Chart.DeviceEventMarkers.Should().BeEmpty();
        chart.Chart.TrackerMarkers.Should().BeEmpty();
    }

    private static readonly HashSet<string> AllScopes =
        [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead, Scope.AlertsRead];

    private static ClockFaceConfig Face(params ClockElement[] elements) => new()
    {
        Rows = [new ClockRow { Elements = [.. elements] }],
    };

    private TrackerInstance Running(
        Guid definitionId, string name, TrackerCategory category = TrackerCategory.Consumable,
        DashboardVisibility dashboardVisibility = DashboardVisibility.Always,
        params (NotificationUrgency Urgency, int Hours)[] steps)
    {
        var thresholds = steps.Select((t, order) =>
            new TrackerNotificationThreshold(Guid.NewGuid(), t.Urgency, t.Hours, null, order));
        return new TrackerInstance
        {
            Id = Guid.NewGuid(),
            StartedAt = _time.GetUtcNow().UtcDateTime.AddHours(-24),
            Definition = TrackerDefinition.Restore(
                definitionId, name, category: category, lifespanHours: 72,
                dashboardVisibility: dashboardVisibility, notificationThresholds: [.. thresholds]),
        };
    }
}
