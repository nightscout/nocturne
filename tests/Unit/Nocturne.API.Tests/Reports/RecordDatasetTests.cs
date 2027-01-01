using Nocturne.API.Services.Devices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Reports.Goals;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.Services.Profiles.Resolvers;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using static Nocturne.API.Tests.Reports.ReportSpecs;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// The record datasets (treatments, basal_delivery, device_status, glucose_distribution,
/// daily_summary), glucose_statistics' insulin fields and glucose_series' markers: what each reads
/// for a panel, what it drops for a missing scope, and the summary it writes.
/// </summary>
public class RecordDatasetTests
{
    internal static readonly DateTimeOffset Now = new(2026, 10, 29, 12, 0, 0, TimeSpan.Zero);

    internal sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    internal static readonly ReportSpecValidator Validator = new(ReportSpecValidatorTests.Registry, new FixedTime(Now));

    /// <summary>The services the datasets read, every repository a mock; glucose every five minutes over 15 days, cycling 50 to 340.</summary>
    internal sealed class Harness
    {
        public readonly Mock<ISensorGlucoseRepository> Glucose = new();
        public readonly Mock<ICanonicalGlucoseService> Canonical = new();
        public readonly Mock<ITherapySettingsResolver> Therapy = new();
        public readonly Mock<IBolusRepository> Boluses = new();
        public readonly Mock<ICarbIntakeRepository> Carbs = new();
        public readonly Mock<ITempBasalRepository> Temps = new();
        public readonly Mock<IBasalInjectionRepository> Injections = new();
        public readonly Mock<INoteRepository> Notes = new();
        public readonly Mock<IStateSpanService> Spans = new();
        public readonly Mock<IPumpSnapshotRepository> Pump = new();
        public readonly Mock<IUploaderSnapshotRepository> Uploader = new();
        public readonly Mock<IDeviceAgeService> Age = new();
        public readonly Mock<IChartDataService> Chart = new();
        public readonly Mock<ILoopAnalysisService> Loop = new();
        public readonly Mock<IStateSpanRepository> StateSpans = new();
        public readonly Mock<IExerciseAdjustmentRepository> Marks = new();
        public readonly Mock<IActiveProfileResolver> Profiles = ActiveProfileResolverMock.WithDefault();
        public readonly Mock<ITargetRangeScheduleRepository> TargetRanges = new();
        public readonly Mock<ITrackerRepository> Trackers = new();
        public readonly Mock<IGoalRepository> Goals = new();
        public readonly Mock<IBasalSegmentService> Schedule = MockBasalSegments.None();
        public readonly Mock<IPatientRecordRepository> Records = new();

        public Harness(string? zone = "UTC")
        {
            var readings = Enumerable.Range(0, 15 * 288).Select(i => new SensorGlucose
            {
                Timestamp = Now.AddMinutes(-5 * i).UtcDateTime,
                Mgdl = 50 + i % 30 * 10,
            }).ToList();
            Glucose.Setup(g => g.GetForAnalyticsAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
                .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, DateTime? _, Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) =>
                    readings.Where(r => r.Timestamp >= from && r.Timestamp < to).OrderBy(r => r.Timestamp).ToList());
            Therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(zone);
            JudgedAs(TargetGroups.Default);
            StateSpans.Setup(s => s.GetByCategories(It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<StateSpanCategory, List<StateSpan>>());
        }

        /// <summary>Glucose every five minutes over 15 days from <paramref name="mgdl"/> of the reading's time in place of the cycle.</summary>
        public void WithGlucose(Func<DateTimeOffset, double> mgdl, Func<double, SensorRangeSide?>? side = null)
        {
            var readings = Enumerable.Range(0, 15 * 288).Select(i => Now.AddMinutes(-5 * i))
                .Select(at => new SensorGlucose { Timestamp = at.UtcDateTime, Mgdl = mgdl(at), OutsideSensorRange = side?.Invoke(mgdl(at)) }).ToList();
            Glucose.Setup(g => g.GetForAnalyticsAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
                .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, DateTime? _, Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) =>
                    readings.Where(r => r.Timestamp >= from && r.Timestamp < to).OrderBy(r => r.Timestamp).ToList());
        }

        /// <summary>The person's target group (<see cref="IPatientRecordRepository.GetTargetPopulationAsync"/>).</summary>
        public void JudgedAs(DiabetesPopulation group) =>
            Records.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(group);

        public (ReportSpecRunner Runner, ReportRunContext Context, ReportReadLog ReadLog) Arrange(params string[] scopes) =>
            Arrange(false, scopes);

        public (ReportSpecRunner Runner, ReportRunContext Context, ReportReadLog ReadLog) ArrangeClamped(params string[] scopes) =>
            Arrange(true, scopes);

        public (ReportSpecRunner Runner, ReportRunContext Context, ReportReadLog ReadLog) ArrangeShare(params string[] scopes) =>
            Arrange(false, scopes, Mock.Of<ICategoryReadContext>(c => c.IsShare));

        private (ReportSpecRunner Runner, ReportRunContext Context, ReportReadLog ReadLog) Arrange(
            bool clamped, string[] scopes, ICategoryReadContext? reader = null)
        {
            var services = new ServiceCollection()
                .AddSingleton(Glucose.Object).AddSingleton(Canonical.Object).AddSingleton(Therapy.Object)
                .AddSingleton(Boluses.Object).AddSingleton(Carbs.Object).AddSingleton(Temps.Object).AddSingleton(Injections.Object)
                .AddSingleton(Notes.Object).AddSingleton(Spans.Object).AddSingleton(Pump.Object).AddSingleton(Uploader.Object)
                .AddSingleton(Age.Object).AddSingleton(Chart.Object).AddSingleton(Loop.Object).AddSingleton(StateSpans.Object)
                .AddSingleton(new ExerciseTimeReader(StateSpans.Object, Marks.Object)).AddSingleton(Profiles.Object).AddSingleton(TargetRanges.Object).AddSingleton(Trackers.Object)
                .AddSingleton(Goals.Object).AddSingleton(Schedule.Object).AddSingleton(Records.Object).AddSingleton(new GoalJudge(new GoalCatalogue(ReportSpecValidatorTests.Registry, Validator)))
                .AddSingleton(new TenantClockResolver(Therapy.Object, new CategoryReadContext(), new ShareClockDouble(Therapy.Object), NullLogger<TenantClockResolver>.Instance))
                .AddSingleton<IStatisticsService>(new StatisticsService(new FixedTime(Now)))
                .AddSingleton<TimeProvider>(new FixedTime(Now))
                .AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = new DefaultHttpContext() })
                .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
                .AddAnalyticsReaders()
                .AddSingleton(reader ?? new CategoryReadContext())
                .BuildServiceProvider();
            var readLog = new ReportReadLog();
            return (new ReportSpecRunner(ReportSpecValidatorTests.Registry, new FixedTime(Now)),
                new ReportRunContext(false, scopes.ToHashSet(), services, readLog, clamped), readLog);
        }

        public void WithBoluses(params (DateTimeOffset At, double Units)[] boluses) =>
            Boluses.Setup(b => b.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DateTime? _, DateTime? _, string? _, string? _, int _, int _, bool _, BolusKind? kind, DateTime? _, Guid? _, CancellationToken _) =>
                    kind == BolusKind.Algorithm ? [] : boluses.Select(b => new Bolus { Timestamp = b.At.UtcDateTime, Insulin = b.Units }).ToList());

        public void WithCarbs(params (DateTimeOffset At, double Grams)[] carbs) =>
            Carbs.Setup(c => c.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(carbs.Select(c => new CarbIntake { Timestamp = c.At.UtcDateTime, Carbs = c.Grams }).ToList());

        public void VerifyNoInsulinRead()
        {
            Boluses.Verify(b => b.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(),
                It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
            Carbs.Verify(c => c.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(),
                It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
            Temps.Verify(t => t.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(),
                It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            Injections.Verify(i => i.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(),
                It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>A basal schedule of <paramref name="rate"/> U/h over whatever window it is asked for.</summary>
        public void WithBasalSchedule(double rate) =>
            Schedule.Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .Returns((long from, long to, CancellationToken _) =>
                    new[] { new BasalSegment(from, to, rate, rate, "Default") }.ToAsyncEnumerable());

        /// <summary>How many times the basal schedule was read.</summary>
        public int BasalScheduleReads => Schedule.Invocations.Count(i => i.Method.Name == nameof(IBasalSegmentService.GetSegmentsAsync));

        /// <summary>The active profile's target range schedule: one entry per (time, low, high), in mg/dL.</summary>
        public void WithTargetRange(params (string Time, double Low, double High)[] entries)
        {
            TargetRanges.Setup(t => t.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
                .ReturnsAsync([new TargetRangeSchedule
                {
                    ProfileName = "Default",
                    Entries = [.. entries.Select(e => new TargetRangeEntry { Time = e.Time, Low = e.Low, High = e.High })],
                }]);
        }

        /// <summary>Range analytics over the same repositories, as <c>GET /api/v4/statistics/range-analytics</c> reads them.</summary>
        public RangeAnalyticsReader RangeAnalytics()
        {
            var time = new FixedTime(Now);
            var statistics = new StatisticsService(time);
            Glucose.Setup(g => g.CountByPatientDeviceAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            return new RangeAnalyticsReader(
                Glucose.Object, Boluses.Object, Carbs.Object, Mock.Of<IPatientDeviceRepository>(), statistics,
                new TenantClockResolver(Therapy.Object, new CategoryReadContext(), new ShareClockDouble(Therapy.Object), NullLogger<TenantClockResolver>.Instance),
                TargetRangeResolvers.Over(Profiles.Object, TargetRanges.Object),
                new InsulinDeliveryReader(Boluses.Object, Carbs.Object, Temps.Object, Injections.Object, MockStateSpans.Empty().Object,
                    Mock.Of<IPumpSnapshotRepository>(), MockBasalSegments.None().Object, ExtendedBolusSchedules.Of(MockBasalSegments.None().Object), statistics, new CategoryReadContext(), time),
                NullLogger<RangeAnalyticsReader>.Instance);
        }

        /// <summary>How many times the active profile or a target range schedule was read.</summary>
        public int ScheduleReads => Profiles.Invocations.Count + TargetRanges.Invocations.Count;

        /// <summary>How many times the glucose readings were read from the repository.</summary>
        public int GlucoseReads => Glucose.Invocations.Count(i => i.Method.Name == nameof(ISensorGlucoseRepository.GetForAnalyticsAsync));
    }

    // ---- treatments ----

    [Fact]
    public async Task Treatments_hold_of_a_running_extended_bolus_what_it_has_given()
    {
        var harness = new Harness();
        harness.Boluses.Setup(b => b.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Bolus
            {
                Timestamp = Now.AddHours(-1).UtcDateTime, Insulin = 6, ImmediateInsulin = 2, BolusType = Nocturne.Core.Models.V4.BolusType.Dual, Duration = 240,
            }]);
        var (runner, context, _) = harness.Arrange(Scope.TreatmentsRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 6 }, "panels": [
              { "dataset": { "name": "treatments", "types": ["bolus"] }, "kind": "table" } ] }
            """), context, CancellationToken.None);

        result.Panels.Single().Summary.Should().Contain("3 U in all");
    }

    [Fact]
    public async Task Treatments_read_only_the_kinds_asked_for_over_the_panel_range_and_filter_amounts_by_kind()
    {
        var harness = new Harness();
        harness.WithCarbs((Now.AddHours(-3), 12), (Now.AddHours(-2), 45));
        harness.Notes.Setup(n => n.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Note { Timestamp = Now.AddHours(-1).UtcDateTime, Text = "Walk" }]);
        var (runner, context, readLog) = harness.Arrange(Scope.TreatmentsRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 6 }, "panels": [
              { "dataset": { "name": "treatments", "types": ["carbs", "note"], "minCarbs": 30 }, "kind": "table" } ] }
            """), context, CancellationToken.None);

        harness.Carbs.Verify(c => c.GetAsync(Now.AddHours(-6).UtcDateTime, Now.UtcDateTime, null, null, TreatmentsDataset.RecordLimit, 0, true,
            null, null, It.IsAny<CancellationToken>()), Times.Once);
        harness.Boluses.Verify(b => b.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
        var panel = result.Panels.Single();
        panel.Rows.Select(r => (r["type"], r["carbs"], r["detail"])).Should().Equal(("carbs", (object?)45.0, (object?)null), ("note", null, "Walk"));
        panel.Summary.Should().Contain("Carb entries: 1, 45 g in all.").And.Contain("Notes: 1.").And.NotContain("Boluses");
        readLog.Datasets.Should().Equal("treatments");
        readLog.RecordCount.Should().Be(3, "the audit counts the records read, before the amount filter");
    }

    [Fact]
    public async Task Treatments_give_the_highest_rate_the_axis_reaches_to_beside_a_momentary_one()
    {
        var harness = new Harness();
        var from = Now.AddHours(-3).UtcDateTime;
        harness.Temps.Setup(t => t.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new TempBasal { StartTimestamp = from, EndTimestamp = from.AddMinutes(30), Rate = 1.5 },
                new TempBasal { StartTimestamp = from.AddMinutes(30), EndTimestamp = from.AddMinutes(30).AddSeconds(1), Rate = 1080 },
            ]);
        var (runner, context, _) = harness.Arrange(Scope.TreatmentsRead);

        var layer = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 6 }, "panels": [ { "kind": "chart", "tracks": [ { "layers": [
              { "dataset": { "name": "treatments" }, "mark": "points", "bindings": { "x": "time", "y": ["rate"] } } ] } ] } ] }
            """), context, CancellationToken.None)).Panels.Single().Tracks[0].Layers[0];

        layer.Rows.Select(r => r["rate"]).Should().Equal(1.5, 1080d);
        layer.Fields.Single(f => f.Name == "rate").AxisMax.Should().Be(1.5);
    }

    [Fact]
    public void The_treatments_summary_counts_and_totals_each_kind_and_never_lists_the_records()
    {
        var at = Now.AddHours(-4).ToUnixTimeMilliseconds();
        List<TreatmentsDataset.Record> records =
        [
            new(at, ReportTreatmentType.Carbs, Carbs: 45),
            new(at, ReportTreatmentType.Bolus, Insulin: 4.5, Automatic: false, Detail: "MealBolus"),
            new(at + 3_600_000, ReportTreatmentType.Bolus, Insulin: 0.3, Automatic: true, Detail: "Smb"),
            new(at + 3_900_000, ReportTreatmentType.TempBasal, Rate: 1.2, DurationMinutes: 30, Detail: "Algorithm"),
            new(at + 4_000_000, ReportTreatmentType.Note, Detail: "Felt low"),
        ];

        var summary = TreatmentsDataset.Summarise(records, Now.AddHours(-6), Now, TreatmentsDataset.Kinds(new TreatmentsParameters()),
            new StatisticsService(new FixedTime(Now)), records.Count);

        summary.Should().Be(
            "Treatments from 2026-10-29 06:00 to 2026-10-29 12:00 UTC.\n"
            + "Boluses: 2, 4.8 U in all (1 given by the algorithm). Largest 4.5 U at 2026-10-29 08:00. Latest 0.3 U at 2026-10-29 09:00.\n"
            + "Carb entries: 1, 45 g in all. Largest 45 g at 2026-10-29 08:00. Latest 45 g at 2026-10-29 08:00.\n"
            + "Temp basals: 1. Latest at 2026-10-29 09:05.\n"
            + "Overrides: 0.\n"
            + "Notes: 1. Latest at 2026-10-29 09:06.\n"
            + "BG checks: 0.\n"
            + "Long-acting injections: 0.");
        summary.Should().NotContain("Felt low", "a note's text is a row, not part of the summary");
    }

    [Fact]
    public async Task A_range_with_more_records_than_the_budget_keeps_the_latest_and_says_so()
    {
        var harness = new Harness();
        harness.WithCarbs([.. Enumerable.Range(0, 700).Select(i => (Now.AddMinutes(-i), 10.0))]);
        var (runner, context, _) = harness.Arrange(Scope.TreatmentsRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 24 }, "panels": [ { "dataset": { "name": "treatments", "types": ["carbs"] }, "kind": "table" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Rows.Should().HaveCount(TreatmentsDataset.Budget);
        panel.Rows[^1]["time"].Should().Be(Now.ToUnixTimeMilliseconds(), "the latest are kept");
        panel.Resolution!.Downsampled.Should().BeTrue();
        panel.Summary.Should().Contain("Carb entries: 700").And.Contain($"The rows hold the latest {TreatmentsDataset.Budget} of 700 records");
    }

    [Fact]
    public async Task A_derived_source_reads_every_record_and_a_markers_layer_cut_to_the_budget_says_so()
    {
        var harness = new Harness();
        harness.WithBoluses([.. Enumerable.Range(0, 800).Select(i => (Now.AddMinutes(-15 * i - 1), 1.0))]);
        harness.WithCarbs((Now.AddHours(-1), 30));
        var (runner, context, _) = harness.Arrange(Scope.TreatmentsRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 216 }, "panels": [
              { "id": "c", "kind": "chart", "grid": 60, "tracks": [ { "layers": [
                { "id": "markers", "dataset": { "name": "treatments" }, "mark": "markers", "bindings": { "y": ["insulin"] } },
                { "id": "mean", "derived": { "op": "rolling_mean", "minutes": 60, "a": { "dataset": { "name": "treatments" }, "field": "insulin" } } } ] } ] } ] }
            """), context, CancellationToken.None);

        var panel = result.Panels.Single();
        var markers = panel.Tracks[0].Layers[0];
        var mean = panel.Tracks[0].Layers[1];
        mean.Limited.Should().BeFalse("a derived source reads every record of the range");
        mean.Rows.Select(r => r["value"]).OfType<double>().Count(v => v == 4.0).Should().BeGreaterThan(190,
            "four boluses of 1 U in each of the 200 hours they cover; a read cut to the latest 500 would give 0 before the last 125");
        markers.Limited.Should().BeTrue();
        markers.Sentence.Should().Contain($"Only the latest {TreatmentsDataset.Budget} of 800 records are shown");
        panel.Limited.Should().BeTrue();
        panel.Sentence.Should().Contain("Only the latest");
    }

    [Fact]
    public void A_chart_layer_reads_only_the_kinds_of_record_its_fields_draw()
    {
        var asked = TreatmentsDataset.Kinds(new TreatmentsParameters());

        TreatmentsDataset.KindsFor(asked, ["insulin", "carbs"]).Should().BeEquivalentTo([ReportTreatmentType.Bolus, ReportTreatmentType.Carbs]);
        TreatmentsDataset.KindsFor(asked, ["time"]).Should().BeEquivalentTo(asked);
        new TreatmentsDataset().ReadVariant(new ReportReadShape(["carbs", "insulin"])).Should().Be("carbs,insulin");
        new TreatmentsDataset().ReadVariant(ReportReadShape.Panel).Should().BeNull();
    }

    [Fact]
    public async Task The_read_cap_counts_the_reads_the_runner_makes()
    {
        var harness = new Harness();
        harness.WithBoluses((Now.AddHours(-3), 5), (Now.AddHours(-2), 1));
        harness.WithCarbs((Now.AddHours(-2), 40));
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);
        var validation = Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "range": { "hours": 24 }, "panels": [ { "kind": "chart", "grid": 60, "tracks": [
              { "layers": [
                { "dataset": { "name": "treatments" }, "mark": "markers", "bindings": { "x": "time", "y": ["insulin", "carbs"] } },
                { "dataset": { "name": "treatments" }, "mark": "bars", "bindings": { "x": "time", "y": ["insulin"] } },
                { "dataset": { "name": "treatments" }, "mark": "bars", "bindings": { "x": "time", "y": ["insulin"] } } ] },
              { "layers": [
                { "derived": { "op": "rolling_mean", "minutes": 120, "a": { "dataset": { "name": "treatments" }, "field": "insulin" } } },
                { "derived": { "op": "rolling_mean", "minutes": 240, "a": { "dataset": { "name": "treatments" }, "field": "insulin" } } } ] } ] } ] }
            """).RootElement);

        await runner.RunAsync(validation.ValidSpec(), context, CancellationToken.None);

        validation.Reads.Should().Be(3, "boluses and carbs for the markers, boluses for both bars layers, and every bolus once for both sources");
        context.Cache.Reads.Should().Be(validation.Reads);
    }

    [Fact]
    public void A_treatments_layer_draws_its_amounts_as_the_dashboards_markers()
    {
        var layer = Spec(ReportSpecValidatorTests.Layers("""{ "dataset": { "name": "treatments" } }""")).Panels[0].Tracks![0].Layers[0];

        layer.Mark.Should().Be(ReportMark.Markers);
        layer.Bindings!.Y.Should().Equal("insulin", "injectionUnits", "carbs", "bgCheck");
        layer.HasAxis.Should().BeFalse();
        var dataset = ReportSpecValidatorTests.Registry.Find("treatments")!;
        dataset.Fields.Single(f => f.Name == "insulin").Marker.Should().Be(ReportMarkerKind.Bolus);
        dataset.Fields.Single(f => f.Name == "carbs").Marker.Should().Be(ReportMarkerKind.Carbs);
    }

    [Fact]
    public async Task An_injection_is_not_a_bolus_and_the_markers_carry_the_algorithms_flag()
    {
        var harness = new Harness();
        harness.Boluses.Setup(b => b.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Bolus { Timestamp = Now.AddHours(-3).UtcDateTime, Insulin = 4.5 },
                new Bolus { Timestamp = Now.AddHours(-2).UtcDateTime, Insulin = 0.3, Automatic = true },
            ]);
        harness.Injections.Setup(i => i.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BasalInjection { Timestamp = Now.AddHours(-1).UtcDateTime, Units = 20 }]);
        var (runner, context, _) = harness.Arrange(Scope.TreatmentsRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 6 }, "panels": [
              { "id": "line", "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "treatments" } } ] } ] },
              { "id": "rows", "dataset": { "name": "treatments" }, "kind": "table" } ] }
            """), context, CancellationToken.None);

        var line = result.Panels[0].Tracks[0].Layers[0];
        line.Markers.Select(m => (m.Kind, m.Amount, m.Automatic)).Should().Equal(
            (ReportMarkerKind.Bolus, 4.5, false), (ReportMarkerKind.Bolus, 0.3, true), (ReportMarkerKind.BasalInjection, 20, false));
        var injection = result.Panels[1].Rows.Single(r => (string?)r["type"] == "basal_injection");
        injection["insulin"].Should().BeNull("a 20 U long-acting dose is not a bolus");
        injection["injectionUnits"].Should().Be(20.0);
    }

    [Fact]
    public void The_treatments_summary_says_when_a_kind_reached_the_read_limit()
    {
        var records = new List<TreatmentsDataset.Record> { new(Now.ToUnixTimeMilliseconds(), ReportTreatmentType.Bolus, Insulin: 0.2, Automatic: true) };

        TreatmentsDataset.Summarise(records, Now.AddDays(-14), Now, TreatmentsDataset.Kinds(new TreatmentsParameters()),
                new StatisticsService(new FixedTime(Now)), 1, new HashSet<ReportTreatmentType> { ReportTreatmentType.Bolus })
            .Should().Contain($"Only the latest {TreatmentsDataset.RecordLimit} records of each kind are read, and this period has more of these kinds: bolus.");
    }

    [Fact]
    public async Task Without_treatments_read_the_treatments_panel_is_not_read()
    {
        var harness = new Harness();
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "treatments" }, "kind": "table" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Status.Should().Be(ReportPanelStatus.NotPermitted);
        panel.Summary.Should().Contain("'treatments.read'");
        harness.VerifyNoInsulinRead();
        readLog.Datasets.Should().BeEmpty();
    }

    // ---- basal_delivery ----

    private static List<BasalPoint> Basal(long from) =>
    [
        new() { Timestamp = from, Rate = 0.8, ScheduledRate = 0.8, Origin = BasalDeliveryOrigin.Scheduled },
        new() { Timestamp = from + 1_800_000, Rate = 1.5, ScheduledRate = 0.8, Origin = BasalDeliveryOrigin.Algorithm },
        new() { Timestamp = from + 3_600_000, Rate = 0, ScheduledRate = 0.8, Origin = BasalDeliveryOrigin.Algorithm },
    ];

    private static async Task<ReportLayerResult> BasalLayer(Harness harness, List<BasalPoint> series, string? grid = null)
    {
        harness.Chart.Setup(c => c.GetBasalSeriesAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(series);
        var (runner, context, _) = harness.Arrange(Scope.TreatmentsRead, Scope.TherapyRead);
        return (await runner.RunAsync(Spec($$"""
            { "version": 1, "range": { "hours": 6 }, "panels": [ { "kind": "chart"{{grid}}, "tracks": [ { "layers": [ { "dataset": { "name": "basal_delivery" }, "mark": "line" } ] } ] } ] }
            """), context, CancellationToken.None)).Panels.Single().Tracks[0].Layers[0];
    }

    [Theory]
    [InlineData(null)]
    [InlineData(", \"grid\": 60")]
    public async Task Basal_delivery_gives_a_gap_as_no_rate_and_leaves_it_out_of_the_extremes(string? grid)
    {
        var from = Now.AddHours(-6).ToUnixTimeMilliseconds();
        const long hour = 3_600_000;

        var layer = await BasalLayer(new Harness(),
        [
            new() { Timestamp = from, Rate = 0.8, ScheduledRate = 0.8, Origin = BasalDeliveryOrigin.Inferred },
            new() { Timestamp = from + hour, Origin = BasalDeliveryOrigin.Unknown },
            new() { Timestamp = from + 3 * hour, Rate = 1.5, Origin = BasalDeliveryOrigin.Algorithm },
        ], grid);

        layer.Rows.Select(r => r["delivered"]).Should().Equal(0.8, null, 1.5);
        layer.Summary.Should().Contain("Delivered rate from 0.8 to 1.5 U/h.")
            .And.Contain("Unknown marks time in which neither a pump record nor the basal schedule tells the delivered rate.");
        layer.Summary.Should().Contain("Rate changes: 2.");
        layer.Facts.Single(f => f.Label == "Lowest delivered").Value.Should().Be("0.8");
    }

    [Fact]
    public async Task A_figure_derived_from_basal_delivery_holds_no_rate_across_a_gap()
    {
        var harness = new Harness();
        var from = Now.AddHours(-6).ToUnixTimeMilliseconds();
        const long hour = 3_600_000;
        harness.Chart.Setup(c => c.GetBasalSeriesAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new() { Timestamp = from, Rate = 0.8, Origin = BasalDeliveryOrigin.Algorithm },
            new() { Timestamp = from + 2 * hour, Origin = BasalDeliveryOrigin.Unknown },
            new() { Timestamp = from + 5 * hour, Rate = 1.5, Origin = BasalDeliveryOrigin.Algorithm },
        ]);
        var (runner, context, _) = harness.Arrange(Scope.TreatmentsRead);

        var layer = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 6 }, "panels": [ { "kind": "chart", "grid": 60, "tracks": [ { "layers": [
                { "derived": { "op": "rolling_mean", "minutes": 60, "a": { "dataset": { "name": "basal_delivery" }, "field": "delivered" } } } ] } ] } ] }
            """), context, CancellationToken.None)).Panels.Single().Tracks[0].Layers[0];

        var y = layer.Bindings.Y!.Single();
        layer.Rows.Where(r => r[y] is not null).Select(r => (double)r[y]!).Should().Equal(0.8, 0.8, 1.5);
    }

    private static BasalPoint Change(int at, double? rate, double? scheduled = null, BasalDeliveryOrigin origin = BasalDeliveryOrigin.Algorithm) =>
        new() { Timestamp = at, Rate = rate, ScheduledRate = scheduled, Origin = origin };

    /// <summary>Below, at and twice above a schedule that steps from 0.8 to 1.2 U/h.</summary>
    [Fact]
    public void Basal_delivery_says_how_far_and_how_often_the_rate_left_the_schedule()
    {
        List<BasalPoint> series = [Change(0, 0.8, 0.8), Change(1, 1.5, 0.8), Change(2, 0, 1.2), Change(3, 2.0, 1.2)];

        BasalDeliveryDataset.FactsOf(series, therapy: true).Select(f => (f.Label, f.Value)).Should().Equal(
            ("Lowest delivered", "0"), ("Highest delivered", "2"), ("Scheduled", "0.8-1.2"), ("Above schedule", "2"), ("Below schedule", "1"));
        BasalDeliveryDataset.Summarise(series, Now.AddHours(-1), Now, therapy: true, []).Should()
            .Contain("Delivered rate from 0 to 2 U/h.")
            .And.Contain("Scheduled rate from 0.8 to 1.2 U/h.")
            .And.Contain("above the schedule: 2. Below it: 1.");
    }

    /// <summary>1.7 U/h of an extended bolus over a schedule of 0.8 U/h, whose sum a binary fraction does not hold.</summary>
    [Fact]
    public async Task Basal_delivery_gives_an_extended_bolus_apart_from_the_basal_it_ran_over()
    {
        var from = Now.AddHours(-6).ToUnixTimeMilliseconds();
        List<BasalPoint> series =
        [
            new() { Timestamp = from, Rate = 0.8, ScheduledRate = 0.8, Origin = BasalDeliveryOrigin.Scheduled },
            new() { Timestamp = from + 1_800_000, Rate = 0.8 + 1.7, ScheduledRate = 0.8, ExtendedBolusRate = 1.7, Origin = BasalDeliveryOrigin.ExtendedBolus },
            new() { Timestamp = from + 3_600_000, Rate = 1.1, ScheduledRate = 0.8, Origin = BasalDeliveryOrigin.Algorithm },
            new() { Timestamp = from + 4_000_000, Rate = 1080, ScheduledRate = 0.8, Origin = BasalDeliveryOrigin.Algorithm, IsMomentary = true },
        ];

        var harness = new Harness();
        var layer = await BasalLayer(harness, series);
        var (runner, context, _) = harness.Arrange(Scope.TreatmentsRead);
        var table = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 6 }, "panels": [ { "dataset": { "name": "basal_delivery" }, "kind": "table" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        table.Rows.Select(r => (r["delivered"], r["extended_bolus"])).Should().Equal((0.8, null), (0.8, 1.7), (1.1, null), (1080d, null));
        table.Rows.Should().OnlyContain(r => r.GetValueOrDefault("scheduled") == null, "this token may not read therapy settings");
        BasalDeliveryDataset.FactsOf(series, therapy: true).Select(f => (f.Label, f.Value)).Should().Equal(
            ("Lowest delivered", "0.8"), ("Highest delivered", "1.1"), ("Scheduled", "0.8"), ("Above schedule", "2"), ("Below schedule", "0"));
        layer.Summary.Should().Contain("Delivered rate from 0.8 to 1.1 U/h.").And.Contain("above the schedule: 2. Below it: 0.");
        layer.Fields.Single(f => f.Name == "delivered").AxisMax.Should().Be(1.1);
        layer.Fields.Should().NotContain(f => f.Name == "extended_bolus", "a chart of the basal does not draw it unless asked");
    }

    [Fact]
    public async Task Basal_delivery_does_not_scale_a_chart_to_a_momentary_extended_bolus()
    {
        var from = Now.AddHours(-6).ToUnixTimeMilliseconds();
        var harness = new Harness();
        harness.Chart.Setup(c => c.GetBasalSeriesAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new() { Timestamp = from, Rate = 2.5, ScheduledRate = 0.8, ExtendedBolusRate = 1.7, Origin = BasalDeliveryOrigin.ExtendedBolus },
            new() { Timestamp = from + 60_000, Rate = 1080.8, ScheduledRate = 0.8, ExtendedBolusRate = 1080, Origin = BasalDeliveryOrigin.ExtendedBolus, IsMomentary = true },
        ]);
        var (runner, context, _) = harness.Arrange(Scope.TreatmentsRead);

        var layer = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 6 }, "panels": [ { "kind": "chart", "tracks": [ { "layers": [
              { "dataset": { "name": "basal_delivery" }, "mark": "line", "bindings": { "x": "time", "y": ["extended_bolus"] } } ] } ] } ] }
            """), context, CancellationToken.None)).Panels.Single().Tracks[0].Layers[0];

        layer.Rows.Select(r => r["extended_bolus"]).Should().Equal(1.7, 1080d);
        layer.Fields.Single(f => f.Name == "extended_bolus").AxisMax.Should().Be(1.7);
    }

    [Fact]
    public void Basal_delivery_gives_no_momentary_rate_as_the_highest()
    {
        List<BasalPoint> series = [Change(0, 0.8), Change(1, 1080), Change(2, 1.5)];
        series[1].IsMomentary = true;

        BasalDeliveryDataset.FactsOf(series, therapy: true).Select(f => (f.Label, f.Value))
            .Should().Contain(("Highest delivered", "1.5"));
        BasalDeliveryDataset.Summarise(series, Now.AddHours(-1), Now, therapy: true, []).Should()
            .Contain("Delivered rate from 0.8 to 1.5 U/h.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(", \"grid\": 60")]
    public async Task Basal_delivery_gives_the_highest_rate_the_axis_reaches_to_beside_a_momentary_one(string? grid)
    {
        var from = Now.AddHours(-6).ToUnixTimeMilliseconds();
        var series = Basal(from);
        var steady = await BasalLayer(new Harness(), series, grid);
        steady.Fields.Should().OnlyContain(f => f.AxisMax == null);

        series.Insert(2, new() { Timestamp = from + 3_000_000, Rate = 1080, ScheduledRate = 0.8, Origin = BasalDeliveryOrigin.Algorithm, IsMomentary = true });
        var layer = await BasalLayer(new Harness(), series, grid);

        layer.Rows.Select(r => r["delivered"]).Should().Contain(1080d);
        layer.Fields.Single(f => f.Name == "delivered").AxisMax.Should().Be(1.5);
        layer.Fields.Where(f => f.Name != "delivered").Should().OnlyContain(f => f.AxisMax == null);
    }

    [Theory]
    [InlineData(0.8, false)]
    [InlineData(null, true)]
    public void Basal_delivery_gives_no_figure_of_a_schedule_the_reader_may_not_see_or_that_is_not_stored(double? scheduled, bool therapy)
    {
        List<BasalPoint> series = [Change(0, 1.0, scheduled)];

        BasalDeliveryDataset.FactsOf(series, therapy).Select(f => f.Label).Should().Equal("Lowest delivered", "Highest delivered");
        BasalDeliveryDataset.Summarise(series, Now.AddHours(-1), Now, therapy, therapy ? [] : ["scheduled"]).Should()
            .NotContain("Scheduled rate").And.NotContain("above the schedule");
    }

    [Fact]
    public void Basal_delivery_within_its_budget_keeps_two_changes_of_one_slot()
    {
        const int minute = 60_000;

        BasalDeliveryDataset.Thin([Change(0, 1.0), Change(5 * minute, 1.5)], 0, intervalMinutes: 11).Should().HaveCount(2);
    }

    [Fact]
    public async Task Basal_delivery_with_no_known_rate_has_no_basal_records()
    {
        var layer = await BasalLayer(new Harness(), [new() { Timestamp = Now.AddHours(-6).ToUnixTimeMilliseconds(), Origin = BasalDeliveryOrigin.Unknown }]);

        layer.Rows.Should().BeEmpty();
        layer.Summary.Should().Contain("No basal records in this period.");
    }

    [Fact]
    public async Task Basal_delivery_gives_the_rate_beside_the_schedule_and_counts_the_changes_by_origin()
    {
        BasalPoint[] series =
        [
            new() { Timestamp = 0, Rate = 0.8, ScheduledRate = 1.0, Origin = BasalDeliveryOrigin.Algorithm },
            new() { Timestamp = 20_000, Rate = 1.0, ScheduledRate = 1.0, Origin = BasalDeliveryOrigin.Scheduled },
            new() { Timestamp = 40_000, Rate = 1.5, ScheduledRate = 1.0, Origin = BasalDeliveryOrigin.Algorithm },
        ];

        var output = await DeliveryOf(series);

        output.Rows.Select(r => (r["delivered"], r["scheduled"])).Should().Equal((0.8, 1.0), (1.0, 1.0), (1.5, 1.0));
        output.Sentence.Should().Be("Changes by origin: Algorithm 2, Scheduled 1.");
        output.Context.Should().EndWith("3 rate changes.");
    }

    [Fact]
    public async Task Basal_delivery_with_no_change_says_there_are_no_records()
    {
        (await DeliveryOf()).Sentence.Should().Be("No basal records in this period.");
    }

    private static Task<ReportDatasetOutput> DeliveryOf(params BasalPoint[] series)
    {
        var chart = new Mock<IChartDataService>();
        chart.Setup(c => c.GetBasalSeriesAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync([.. series]);
        var services = new ServiceCollection().AddSingleton(chart.Object).BuildServiceProvider();
        var request = new ReportDatasetRequest(
            new BasalDeliveryParameters(), ReportPanelKind.Chart, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(1), false,
            new HashSet<string> { Scope.TreatmentsRead, Scope.TherapyRead }, services, new ReportReadLog(), Zone: TimeZoneInfo.Utc);
        return new BasalDeliveryDataset().RunAsync(request, CancellationToken.None);
    }

    [Fact]
    public void Basal_delivery_thinned_keeps_the_change_that_starts_or_ends_a_gap_inside_a_slot()
    {
        const long minute = 60_000;
        BasalPoint At(long minutes, double? rate) => new() { Timestamp = minutes * minute, Rate = rate };
        var steady = Enumerable.Range(0, BasalDeliveryDataset.Budget).Select(i => At(100 + i, 1.0));

        var kept = BasalDeliveryDataset.Thin([At(0, 0.8), At(2, 0.9), At(4, null), At(20, null), At(25, 1.1), .. steady], 0, 10);

        kept.Take(4).Select(p => (p.Timestamp / minute, p.Rate)).Should().Equal((0, 0.8), (4, null), (20, null), (25, 1.1));
        kept.Skip(4).Should().HaveCount(BasalDeliveryDataset.Budget / 10);
    }

    [Fact]
    public async Task Basal_delivery_reads_the_dashboards_basal_series_over_the_panel_range()
    {
        var harness = new Harness();
        var from = Now.AddHours(-6).ToUnixTimeMilliseconds();
        harness.Chart.Setup(c => c.GetBasalSeriesAsync(from, Now.ToUnixTimeMilliseconds(), It.IsAny<CancellationToken>())).ReturnsAsync(Basal(from));
        var (runner, context, readLog) = harness.Arrange(Scope.TreatmentsRead, Scope.TherapyRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 6 }, "panels": [ { "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "basal_delivery" }, "mark": "line" } ] } ] } ] }
            """), context, CancellationToken.None)).Panels.Single().Tracks[0].Layers[0];

        panel.Fields.Select(f => f.Name).Should().Equal("time", "delivered", "scheduled");
        panel.Fields.Where(f => f.Name != "time").Should().OnlyContain(f => f.Step);
        panel.Rows.Select(r => r["delivered"]).Should().Equal(0.8, 1.5, 0.0);
        panel.Summary.Should().Be(
            "Basal delivery from 2026-10-29 06:00 to 2026-10-29 12:00 UTC.\n"
            + "Rate changes: 3. Delivered rate from 0 to 1.5 U/h.\n"
            + "Scheduled rate from 0.8 to 0.8 U/h.\n"
            + "Changes to a rate above the schedule: 1. Below it: 1.\n"
            + "Changes by origin: Algorithm 2, Scheduled 1.");
        readLog.Datasets.Should().Equal("treatments", "profiles");
    }

    [Fact]
    public async Task Without_therapy_read_basal_delivery_drops_the_scheduled_rate_and_says_so()
    {
        var harness = new Harness();
        var from = Now.AddHours(-6).ToUnixTimeMilliseconds();
        harness.Chart.Setup(c => c.GetBasalSeriesAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(Basal(from));
        var (runner, context, readLog) = harness.Arrange(Scope.TreatmentsRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 6 }, "panels": [ { "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "basal_delivery" }, "mark": "line" } ] } ] } ] }
            """), context, CancellationToken.None)).Panels.Single().Tracks[0].Layers[0];

        panel.Fields.Select(f => f.Name).Should().Equal("time", "delivered");
        panel.Rows.Should().OnlyContain(r => !r.ContainsKey("scheduled"));
        panel.Omitted.Should().ContainSingle().Which.Should().Be(new ReportOmittedField("scheduled", Scope.TherapyRead));
        panel.Summary.Should().NotContain("Scheduled rate").And.Contain("The schedule on its own is omitted: it needs the therapy.read scope");
        readLog.Datasets.Should().Equal(["treatments", "profiles"], "the series is built on the profile whatever the token holds");
    }

    /// <summary>HIGH for the whole of each hour from midnight to six, so for a quarter of the time.</summary>
    [Fact]
    public async Task A_dataset_with_a_mean_says_how_much_of_the_time_the_sensor_showed_high()
    {
        var harness = new Harness();
        harness.WithGlucose(at => at.UtcDateTime.Hour < 6 ? 401 : 120, mgdl => mgdl == 401 ? SensorRangeSide.Above : null);
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead);

        var panels = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [
              { "kind": "table", "dataset": { "name": "glucose_statistics" }, "bindings": { "columns": ["mean", "median", "sensorLowPercent", "sensorHighPercent"] } },
              { "kind": "table", "dataset": { "name": "daily_summary" }, "bindings": { "columns": ["date", "mean", "sensorLowPercent", "sensorHighPercent"] } },
              { "kind": "table", "dataset": { "name": "glucose_distribution_by_hour" }, "bindings": { "columns": ["hour", "glucoseP50", "mean", "sensorHighPercent"] } } ] }
            """), context, CancellationToken.None)).Panels;

        const string note = "The mean is an estimate: the sensor showed LOW for 0% and HIGH for 25% of the time.";
        panels[0].Rows.Single().Should().Contain(new KeyValuePair<string, object?>("sensorHighPercent", 25.0))
            .And.Contain(new KeyValuePair<string, object?>("sensorLowPercent", 0.0))
            .And.NotContainKey("medianSensorRange", "the middle reading was measured");
        panels[0].Sentence.Should().Contain(note);
        panels[0].Summary.Should().Contain(note);

        panels[1].Rows.Skip(1).Take(10).Should().OnlyContain(r => (double)r["sensorHighPercent"]! == 25.0);
        panels[1].Sentence.Should().Contain("The mean is an estimate on");

        panels[2].Rows[0]["glucoseP50SensorRange"].Should().Be("HIGH");
        panels[2].Rows[0]["sensorHighPercent"].Should().Be(100.0);
        ((string)panels[2].Rows[0][ReportField.SentenceField]!).Should().Contain("HIGH for 100% of the time");
        panels[2].Rows[12].Should().NotContainKey("glucoseP50SensorRange");
        panels[2].Facts.Single(f => f.Label == "Highest median").Value.Should().Be("HIGH");
        panels[2].Summary.Should().Contain("(HIGH)");
    }

    [Theory]
    [InlineData(401, "HIGH")]
    [InlineData(300, null)]
    public async Task A_median_that_is_a_stand_in_carries_its_word_in_the_statistics_and_the_rolling_figures(double mgdl, string? word)
    {
        var harness = new Harness();
        harness.WithGlucose(_ => mgdl, v => v == 401 ? SensorRangeSide.Above : null);
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead);

        var panels = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 48 }, "panels": [
              { "kind": "stat_tiles", "dataset": { "name": "glucose_statistics" }, "bindings": { "columns": ["median"] } },
              { "kind": "table", "dataset": { "name": "rolling_figures", "windowDays": 7 }, "bindings": { "columns": ["time", "median"] } } ] }
            """), context, CancellationToken.None)).Panels;

        panels.SelectMany(p => p.Rows).Should().NotBeEmpty()
            .And.OnlyContain(r => (string?)r.GetValueOrDefault("medianSensorRange") == word);
    }

    [Fact]
    public async Task Panels_over_the_same_range_read_the_glucose_once_and_audit_it_once()
    {
        var harness = new Harness();
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead);

        await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [
              { "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles" },
              { "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "glucose_distribution_by_hour" } } ] } ] },
              { "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "glucose_distribution" } } ] } ] } ] }
            """), context, CancellationToken.None);

        harness.GlucoseReads.Should().Be(1);
        readLog.Datasets.Should().Equal("glucose", "target_group");
        readLog.RecordCount.Should().Be(14 * 288, "fourteen days of five-minute readings, counted once");
    }

    [Fact]
    public async Task A_panel_at_its_datasets_longest_range_says_so()
    {
        var (runner, context, _) = new Harness().Arrange(Scope.GlucoseRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "panels": [
              { "id": "long", "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles", "range": { "hours": 2160 } },
              { "id": "short", "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles", "range": { "hours": 24 } } ] }
            """), context, CancellationToken.None);

        var full = result.Panels[0];
        full.AtRangeLimit.Should().BeTrue();
        full.RangeLimit.Should().Be("This panel covers at most 90 days.");
        result.Panels[1].AtRangeLimit.Should().BeFalse();
        result.Panels[1].RangeLimit.Should().BeNull();
    }

    /// <summary>
    /// Every figure of every dataset a chart draws names the fields it is about (<see cref="ReportFact.About"/>), so a
    /// layer prints only the figures about what it draws. The datasets this harness reads run whole; the rest are
    /// checked through the functions that build their figures.
    /// </summary>
    [Fact]
    public async Task Every_figure_of_a_dataset_a_chart_draws_names_the_fields_it_is_about()
    {
        var harness = new Harness();
        harness.WithBoluses((Now.AddHours(-3), 5));
        harness.WithCarbs((Now.AddHours(-2), 40));
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [
              { "id": "treatments", "dataset": { "name": "treatments" }, "kind": "table" },
              { "id": "days", "dataset": { "name": "daily_summary" }, "kind": "table" },
              { "id": "bands", "dataset": { "name": "glucose_distribution" }, "kind": "stat_tiles" },
              { "id": "hours", "dataset": { "name": "glucose_distribution_by_hour" }, "kind": "table" } ] }
            """), context, CancellationToken.None);

        var facts = result.Panels.SelectMany(p => p.Facts.Select(f => (p.Id, f))).ToList();
        facts.Should().NotBeEmpty();
        facts.Should().OnlyContain(x => x.f.About != null && x.f.About.Count > 0);
        ReportFactTests.ShouldCarryTheirNumbers(facts.Select(x => x.f));

        var loop = new Harness();
        var aggregate = new LoopAnalysisAggregate { P10 = 80, P25 = 100, P50 = 130, P75 = 160, P90 = 200, N = 12 };
        loop.Loop.Setup(l => l.GetDailyProfileAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DailyProfileResponse
            {
                Primary = new DailyProfileRange
                {
                    Slots = [new DailyProfileSlot { MinuteOfDay = 0, Glucose = aggregate }, new DailyProfileSlot { MinuteOfDay = 5, Glucose = aggregate }],
                    Summary = new DailyProfileSummary { DaysWithData = 7, NetLoopCorrectionPerDay = 2.5 },
                },
            });
        loop.Loop.Setup(l => l.GetEventResponseAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<EventResponseDefinition>(), It.IsAny<TimeZoneInfo>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((LoopAnalysisFilter _, EventResponseDefinition definition, TimeZoneInfo _, CancellationToken _) => new EventResponseReport
            {
                Primary = new EventResponseRange
                {
                    Cohorts = [.. definition.Cohorts.Select(c => new EventCohortResult
                    {
                        Cohort = c.Cohort,
                        Events = 3,
                        Response = EventResponseKind.Rise,
                        Slots = [new EventResponseSlot { Glucose = aggregate, GlucoseChange = aggregate }],
                    })],
                },
            });
        loop.Pump.Setup(p => p.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new PumpSnapshot { Timestamp = Now.AddHours(-2).UtcDateTime, Reservoir = 120, BatteryPercent = 70 },
                new PumpSnapshot { Timestamp = Now.AddHours(-1).UtcDateTime, Reservoir = 118.5, BatteryPercent = 69 },
            ]);
        loop.Uploader.Setup(u => u.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new UploaderSnapshot { Timestamp = Now.AddMinutes(-90).UtcDateTime, Battery = 55 }]);
        loop.Age.Setup(a => a.GetSensorAgeAsync(It.IsAny<DeviceAgePreferences>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorAgeInfo { SensorStart = new DeviceAgeInfo { Found = true, Age = 52, Days = 2, Hours = 4 } });
        var (loopRunner, loopContext, _) = loop.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead, Scope.TherapyRead, Scope.FoodRead);

        var loopResult = await loopRunner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 168 }, "panels": [
              { "id": "profile", "dataset": { "name": "daily_profile" }, "kind": "table" },
              { "id": "events", "dataset": { "name": "event_response", "cohorts": [ { "anchor": "Meal" }, { "anchor": "CorrectionBolus" } ] }, "kind": "table" },
              { "id": "devices", "dataset": { "name": "device_status" }, "kind": "stat_tiles" } ] }
            """), loopContext, CancellationToken.None);

        loopResult.Panels.Should().OnlyContain(p => p.Status == ReportPanelStatus.Ok);
        ReportFactTests.ShouldCarryTheirNumbers(loopResult.Panels.SelectMany(p => p.Facts));
        foreach (var panel in loopResult.Panels)
            panel.Facts.Should().NotBeEmpty($"{panel.Id} has data").And.OnlyContain(f => f.About != null && f.About.Count > 0, panel.Id);

        var series = new List<BasalPoint> { new() { Timestamp = 0, Rate = 0.8, ScheduledRate = 1 }, new() { Timestamp = 1, Rate = 1.2, ScheduledRate = 1 } };
        BasalDeliveryDataset.FactsOf(series, therapy: true).Should().OnlyContain(f => f.About != null && f.About.Count > 0);
        SettingsEvidenceDataset.FactsOf([new Dictionary<string, object?> { ["setting"] = "isf", ["isfObserved"] = 40.0 }])
            .Should().OnlyContain(f => f.About != null && f.About.Count > 0);
    }

    [Fact]
    public async Task Every_panel_carries_at_most_six_facts_one_sentence_and_its_range_line()
    {
        var (runner, context, _) = new Harness().Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [
              { "id": "stats", "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles" },
              { "id": "hours", "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "glucose_distribution_by_hour" } } ] } ] },
              { "id": "bands", "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "glucose_distribution" } } ] } ] },
              { "id": "days", "dataset": { "name": "daily_summary" }, "kind": "table" },
              { "id": "compare", "dataset": { "name": "period_comparison", "preset": "last7-prior7" }, "kind": "comparison" } ] }
            """), context, CancellationToken.None);

        result.Panels.Should().OnlyContain(p => p.Facts.Count > 0 && p.Facts.Count <= ReportFacts.Max);
        ReportFactTests.ShouldCarryTheirNumbers(result.Panels.SelectMany(p => p.Facts));
        result.Panels.Should().OnlyContain(p => !string.IsNullOrEmpty(p.Sentence) && !p.Sentence!.Contains('\n'));
        result.Panels.Should().OnlyContain(p => !string.IsNullOrEmpty(p.Context));
        var stats = result.Panels[0];
        stats.Facts.Select(f => f.Label).Should().Equal("In range", "Below range", "Above range", "Mean", "GMI", "CV");
        stats.Facts[0].Unit.Should().Be("%");
        stats.Facts[0].Note.Should().Be("70-180 mg/dL");
        stats.Context.Should().Be("2026-10-15 12:00 to 2026-10-29 12:00 UTC. 4032 readings.");
        result.Panels[2].Facts.Select(f => f.Label).Should().Equal("Very low", "Low", "In range", "High", "Very high");
        var compared = result.Panels[4];
        compared.Periods.Should().HaveCount(2, "the time between two periods is in neither");
        (compared.Periods!.Min(p => p.From), compared.Periods!.Max(p => p.To)).Should().Be((compared.Window.From, compared.Window.To));
        compared.Periods!.Should().OnlyContain(p => p.To - p.From < compared.Window.To - compared.Window.From);
        result.Panels[0].Periods.Should().BeNull();
        result.Panels[4].Facts[0].Should().Match<ReportFact>(f => f.Label == "In range" && f.Value.Contains(" to ") && f.Unit == "%");
    }

    [Fact]
    public async Task A_panel_that_was_not_read_says_why_in_its_sentence()
    {
        var (runner, context, _) = new Harness().Arrange(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "device_status" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Facts.Should().BeEmpty();
        panel.Sentence.Should().Be(panel.Summary).And.Contain("devices.read");
    }

    // ---- device_status ----

    [Fact]
    public async Task Device_status_merges_pump_and_uploader_reports_and_its_tiles_add_the_sensor_age()
    {
        var harness = new Harness();
        harness.Pump.Setup(p => p.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new PumpSnapshot { Timestamp = Now.AddHours(-2).UtcDateTime, Reservoir = 120, BatteryPercent = 70 },
                new PumpSnapshot { Timestamp = Now.AddHours(-1).UtcDateTime, Reservoir = 118.5, BatteryPercent = 69 },
            ]);
        harness.Uploader.Setup(u => u.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new UploaderSnapshot { Timestamp = Now.AddMinutes(-90).UtcDateTime, Battery = 55 }]);
        harness.Age.Setup(a => a.GetSensorAgeAsync(It.IsAny<DeviceAgePreferences>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorAgeInfo { SensorStart = new DeviceAgeInfo { Found = true, Age = 52, Days = 2, Hours = 4 } });
        var (runner, context, readLog) = harness.Arrange(Scope.DevicesRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 6 }, "panels": [
              { "id": "line", "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "device_status" } } ] } ] },
              { "id": "tiles", "dataset": { "name": "device_status" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None);

        harness.Pump.Verify(p => p.GetAsync(Now.AddHours(-6).UtcDateTime, Now.UtcDateTime, null, null, DeviceStatusDataset.RecordLimit, 0, false,
            It.IsAny<CancellationToken>()), Times.Exactly(2));
        var line = result.Panels[0].Tracks[0].Layers[0];
        line.Bindings.Y.Should().Equal("pumpBattery", "uploaderBattery");
        line.Rows.Select(r => (r["pumpBattery"], r["uploaderBattery"])).Should().Equal((70, null), (null, 55), (69, null));
        var tiles = result.Panels[1];
        tiles.Rows.Single().Should().Contain(new KeyValuePair<string, object?>("reservoir", 118.5))
            .And.Contain(new KeyValuePair<string, object?>("uploaderBattery", 55))
            .And.Contain(new KeyValuePair<string, object?>("sensorAgeHours", 52));
        tiles.Summary.Should().Be(
            "Device status from 2026-10-29 06:00 to 2026-10-29 12:00 UTC.\n"
            + "Reservoir: 118.5 U at 2026-10-29 11:00, lowest 118.5 U.\n"
            + "Pump battery: 69% at 2026-10-29 11:00, lowest 69%.\n"
            + "Uploader battery: 55% at 2026-10-29 10:30, lowest 55%.\n"
            + "Sensor age now: 2 days 4 hours.");
        readLog.Datasets.Should().Equal("device_status", "device_events");
    }

    /// <summary>The newest CareLink status has a battery level and no reservoir, and the last reservoir can be before the range.</summary>
    [Theory]
    [InlineData("CareLink BLE", 6, 12.0)]
    [InlineData("CareLink BLE", 1, null)]
    [InlineData("loop://phone", 6, null)]
    public async Task Device_status_tiles_take_the_last_level_a_CareLink_status_leaves_out(string device, int hours, double? reservoir)
    {
        var harness = new Harness();
        PumpSnapshot[] stored =
        [
            new() { Device = device, Timestamp = Now.AddHours(-2).UtcDateTime, Reservoir = 12, BatteryPercent = 70 },
            new() { Device = device, Timestamp = Now.AddMinutes(-10).UtcDateTime, BatteryPercent = 69 },
        ];
        harness.Pump.Setup(p => p.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? _, string? _, string? _, int _, int _, bool _, CancellationToken _) => stored.Where(p => p.Timestamp >= from));
        harness.Uploader.Setup(u => u.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        harness.Age.Setup(a => a.GetSensorAgeAsync(It.IsAny<DeviceAgePreferences>(), null, It.IsAny<CancellationToken>())).ReturnsAsync(new SensorAgeInfo());
        var (runner, context, _) = harness.Arrange(Scope.DevicesRead);

        var tiles = (await runner.RunAsync(Spec($$"""
            { "version": 1, "range": { "hours": {{hours}} }, "panels": [ { "dataset": { "name": "device_status" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None)).Panels.Single().Rows.Single();

        tiles["reservoir"].Should().Be(reservoir);
        tiles["pumpBattery"].Should().Be(69);
        DeviceStatusDataset.PumpRowOf(LastPumpLevels.Among(stored, stored[^1]), Now.AddHours(-hours), Now, new ReportReadLog())
            .Should().BeEquivalentTo(new Dictionary<string, object?> { ["reservoir"] = reservoir, ["pumpBattery"] = 69 }, "the overview judges the same tiles");
    }

    /// <summary>A person types in a new reservoir, and the next CareLink status has neither level.</summary>
    [Fact]
    public async Task Device_status_tiles_after_a_typed_reservoir_keep_the_battery_of_the_pump()
    {
        var harness = new Harness();
        PumpSnapshot[] stored =
        [
            new() { Device = "CareLink BLE", Timestamp = Now.AddHours(-1).UtcDateTime, Reservoir = 12, BatteryPercent = 80 },
            new() { DataSource = DataSources.ManualEntry, Timestamp = Now.AddMinutes(-10).UtcDateTime, Reservoir = 200 },
            new() { Device = "CareLink BLE", Timestamp = Now.AddMinutes(-1).UtcDateTime },
        ];
        harness.Pump.Setup(p => p.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        harness.Uploader.Setup(u => u.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        harness.Age.Setup(a => a.GetSensorAgeAsync(It.IsAny<DeviceAgePreferences>(), null, It.IsAny<CancellationToken>())).ReturnsAsync(new SensorAgeInfo());
        var (runner, context, _) = harness.Arrange(Scope.DevicesRead);

        var tiles = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 6 }, "panels": [ { "dataset": { "name": "device_status" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None)).Panels.Single().Rows.Single();

        (tiles["reservoir"], tiles["pumpBattery"]).Should().Be((200.0, 80));
    }

    [Fact]
    public async Task A_clamped_callers_tiles_say_why_the_sensor_age_is_missing()
    {
        var harness = new Harness();
        harness.Age.Setup(a => a.GetSensorAgeAsync(It.IsAny<DeviceAgePreferences>(), null, It.IsAny<CancellationToken>())).ReturnsAsync(new SensorAgeInfo());
        var (runner, context, _) = harness.ArrangeClamped(Scope.DevicesRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 72 }, "panels": [ { "dataset": { "name": "device_status" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Summary.Should().Contain("Sensor age now: not shown. This token reads only the last 24 hours, and the latest sensor start can be older.");
    }

    [Fact]
    public async Task Without_devices_read_device_status_is_not_read()
    {
        var harness = new Harness();
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "device_status" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Status.Should().Be(ReportPanelStatus.NotPermitted);
        harness.Pump.VerifyNoOtherCalls();
        harness.Age.VerifyNoOtherCalls();
    }

    // ---- glucose_distribution ----

    [Fact]
    public async Task A_distribution_bar_carries_each_bands_colour_in_its_row()
    {
        var harness = new Harness();
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [ { "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "glucose_distribution" } } ] } ] } ] }
            """), context, CancellationToken.None)).Panels.Single().Tracks[0].Layers[0];

        panel.Bindings.Should().BeEquivalentTo(new ReportLayerBindings { X = "band", Y = ["percent"], Stacked = false, Orientation = ReportBarOrientation.Vertical });
        panel.Fields.Select(f => f.Name).Should().Equal("band", "percent", "color");
        panel.Fields.Single(f => f.Name == "band").ColorField.Should().Be("color");
        panel.Rows.Select(r => r["color"]).Should().Equal(
            ChartColor.GlucoseVeryLow, ChartColor.GlucoseLow, ChartColor.GlucoseInRange, ChartColor.GlucoseHigh, ChartColor.GlucoseVeryHigh);
        panel.Rows.Sum(r => (double)r["percent"]!).Should().BeApproximately(100, 0.5);
        readLog.Datasets.Should().Equal("glucose", "target_group");
    }

    [Fact]
    public async Task A_distribution_bar_bound_to_the_period_is_one_row_with_the_bands_as_columns()
    {
        var (runner, context, _) = new Harness().Arrange(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [ { "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "glucose_distribution" }, "mark": "bars",
              "bindings": { "x": "period", "y": ["veryLow", "low", "inRange", "high", "veryHigh"], "stacked": true, "orientation": "horizontal" } } ] } ] } ] }
            """), context, CancellationToken.None)).Panels.Single().Tracks[0].Layers[0];

        panel.Bindings.Orientation.Should().Be(ReportBarOrientation.Horizontal);
        panel.Bindings.Stacked.Should().BeTrue();
        panel.Fields.Select(f => f.Name).Should().Equal("period", "veryLow", "low", "inRange", "high", "veryHigh");
        panel.Fields.Skip(1).Select(f => f.Color).Should().Equal(
            ChartColor.GlucoseVeryLow, ChartColor.GlucoseLow, ChartColor.GlucoseInRange, ChartColor.GlucoseHigh, ChartColor.GlucoseVeryHigh);
        var row = panel.Rows.Should().ContainSingle().Subject;
        row["period"].Should().Be("2026-10-15 to 2026-10-29");
        new[] { "veryLow", "low", "inRange", "high", "veryHigh" }.Sum(k => (double)row[k]!).Should().BeApproximately(100, 0.5);
    }

    [Fact]
    public async Task Distribution_tiles_are_one_row_with_a_field_per_band()
    {
        var (runner, context, _) = new Harness().Arrange(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "glucose_distribution" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Fields.Select(f => f.Name).Should().Equal("veryLow", "low", "inRange", "high", "veryHigh");
        panel.Rows.Should().ContainSingle();
    }

    [Fact]
    public void The_distribution_summary_names_each_band_with_its_limits()
    {
        var tir = new TimeInRangeMetrics
        {
            Thresholds = new GlycemicThresholds(),
            Percentages = new TimeInRangePercentages { VeryLow = 0.4, Low = 1.6, Target = 71.8, High = 20.9, VeryHigh = 5.3 },
        };

        GlucoseDistributionDataset.Summarise(GlucoseDistributionDataset.Bands(tir), 4032, Now.AddDays(-14), Now, false).Should().Be(
            "Glucose distribution from 2026-10-15 12:00 to 2026-10-29 12:00 UTC.\n"
            + "Readings: 4032.\n"
            + "Time in each band: very low (below 54 mg/dL) 0.4%, low (54-70 mg/dL) 1.6%, in range (70-180 mg/dL) 71.8%, "
            + "high (180-250 mg/dL) 20.9%, very high (above 250 mg/dL) 5.3%.");
    }

    // ---- daily_summary ----

    [Fact]
    public async Task Daily_summary_with_glucose_only_reads_no_insulin_and_names_the_omitted_columns()
    {
        var harness = new Harness();
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 72 }, "panels": [ { "dataset": { "name": "daily_summary" }, "kind": "table" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        harness.VerifyNoInsulinRead();
        panel.Fields.Select(f => f.Name).Should().NotContain(DailySummaryDataset.TreatmentFields);
        panel.Rows.Select(r => r["date"]).Should().Equal("2026-10-26", "2026-10-27", "2026-10-28", "2026-10-29");
        panel.Summary.Should().StartWith("Daily summary over local days 2026-10-26 to 2026-10-29.")
            .And.EndWith("Fields omitted: totalInsulin, totalBolus, totalBasal, basalEstimated, basalScheduleMissingHours, totalCarbs (scope not granted).");
        readLog.Datasets.Should().Equal("glucose");
    }

    [Fact]
    public async Task Daily_summary_with_treatments_reads_the_records_over_the_whole_local_days()
    {
        var harness = new Harness("Pacific/Auckland");
        harness.WithBoluses((Now.AddHours(-3), 5));
        harness.WithCarbs((Now.AddHours(-3), 40));
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 24 }, "panels": [ { "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "daily_summary" }, "mark": "bars", "bindings": { "x": "date" } } ] } ] } ] }
            """), context, CancellationToken.None)).Panels.Single().Tracks[0].Layers[0];

        // 2026-10-28 12:00Z to 2026-10-29 12:00Z is 2026-10-29 01:00 to 2026-10-30 01:00 in Auckland (UTC+13).
        var (start, _) = StatisticsService.PunchCardRange(new DateOnly(2026, 10, 29), new DateOnly(2026, 10, 30),
            TimeZoneInfo.FindSystemTimeZoneById("Pacific/Auckland"));
        harness.Carbs.Verify(c => c.GetAsync(start, It.IsAny<DateTime?>(), null, null, int.MaxValue, 0, false, null, null, It.IsAny<CancellationToken>()));
        panel.Bindings.Should().BeEquivalentTo(new ReportLayerBindings { X = "date", Y = ["timeBelow", "timeInRange", "timeAbove"], Stacked = true, Orientation = ReportBarOrientation.Vertical });
        var rows = panel.Rows.ToDictionary(r => (string)r["date"]!);
        rows.Keys.Should().Equal("2026-10-29", "2026-10-30");
        readLog.Datasets.Should().Equal("glucose", "treatments");
        panel.Summary.Should().Contain("Most carbs: 40 g on 2026-10-29.", "09:00Z is 22:00 on the 29th in Auckland");
    }

    [Fact]
    public async Task A_clamped_callers_first_day_is_flagged_partial()
    {
        var (runner, context, _) = new Harness().ArrangeClamped(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 72 }, "panels": [ { "dataset": { "name": "daily_summary" }, "kind": "table" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        // The clamp moves the start to 2026-10-28 12:00 UTC, half way through that day.
        panel.Rows.Select(r => (r["date"], r["partial"])).Should().Equal(("2026-10-28", (object?)true), ("2026-10-29", (object?)false));
        panel.Summary.Should().Contain("The day 2026-10-28 is partial: this token reads only the last 24 hours, so its row starts at 2026-10-28 12:00 UTC.");
    }

    [Fact]
    public async Task Daily_summary_without_a_time_zone_says_why_it_has_no_days()
    {
        var (runner, context, _) = new Harness(zone: null).Arrange(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "daily_summary" }, "kind": "table" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Rows.Should().BeEmpty();
        panel.Summary.Should().Be("Daily summary: no data. The days cannot be placed without a time zone (NotConfigured). Set one in the profile.");
    }

    // ---- glucose_statistics insulin fields ----

    [Fact]
    public async Task Statistics_with_glucose_only_read_no_insulin_and_the_summary_names_the_omitted_fields()
    {
        var harness = new Harness();
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        harness.VerifyNoInsulinRead();
        panel.Fields.Select(f => f.Name).Should().NotContain(GlucoseStatisticsDataset.InsulinFields);
        panel.Summary.Should().EndWith("Fields omitted: tdd, basalPercent, carbsPerDay, "
            + "timeInOwnRange, timeBelowOwnRange, timeAboveOwnRange, ownRangeLow, ownRangeHigh, ownRangeVaries (scope not granted).");
        readLog.Datasets.Should().Equal("glucose", "target_group");
    }

    // ---- glucose_statistics own range ----

    private static string OwnRangeSpec(params string[] columns)
    {
        var bound = JsonSerializer.Serialize(columns);
        return $$"""
            { "version": 1, "range": { "hours": 336 }, "panels": [ { "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles",
              "bindings": { "columns": {{bound}} } } ] }
            """;
    }

    [Fact]
    public async Task Statistics_without_an_own_range_column_read_no_target_range()
    {
        var harness = new Harness();
        harness.WithTargetRange(("00:00", 80, 160));
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TherapyRead);

        var panel = (await runner.RunAsync(Spec(OwnRangeSpec("timeBelow", "cv")), context, CancellationToken.None)).Panels.Single();

        panel.Rows.Single()["timeBelow"].Should().NotBeNull();
        harness.ScheduleReads.Should().Be(0);
        panel.Summary.Should().NotContain("Own target range");
        readLog.Datasets.Should().Equal("glucose", "target_group");
    }

    [Fact]
    public async Task Sensor_worn_is_measured_over_the_range_and_equals_the_figure_the_review_lens_reads()
    {
        var harness = new Harness();
        var wornFrom = Now.AddDays(-14).AddDays(14 * 2 / 3.0);
        harness.WithGlucose(at => at >= wornFrom ? 120 : 0);
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead);

        var row = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [ { "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None)).Panels.Single().Rows.Single();
        var lens = (await harness.RangeAnalytics().ReadAsync(
            Now.AddDays(-14).UtcDateTime, Now.UtcDateTime, DiabetesPopulation.Type1Adult, null, CancellationToken.None))
            .Analysis.DataQuality.CgmActivePercent;

        ((double)row[GlucoseStatisticsDataset.CoverageField]!).Should().BeApproximately(100.0 / 3, 0.5);
        row[GlucoseStatisticsDataset.CoverageField].Should().Be(ScaledRounding.Round(lens, 1));
    }

    [Fact]
    public async Task Own_range_figures_equal_range_analytics_personal_range_for_a_schedule_that_varies()
    {
        var harness = new Harness();
        harness.WithTargetRange(("00:00", 80, 160), ("08:00", 90, 180));
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TherapyRead);

        var row = (await runner.RunAsync(Spec(OwnRangeSpec(GlucoseStatisticsDataset.OwnRangeFields.ToArray())), context, CancellationToken.None))
            .Panels.Single().Rows.Single();
        var personal = (await harness.RangeAnalytics().ReadAsync(
            Now.AddDays(-14).UtcDateTime, Now.UtcDateTime, DiabetesPopulation.Type1Adult, null, CancellationToken.None)).PersonalRange!;

        personal.InRangePercent.Should().BePositive();
        personal.BelowRangePercent.Should().BePositive();
        row["timeInOwnRange"].Should().Be(ScaledRounding.Round(personal.InRangePercent, 1));
        row["timeBelowOwnRange"].Should().Be(ScaledRounding.Round(personal.BelowRangePercent, 1));
        row["timeAboveOwnRange"].Should().Be(ScaledRounding.Round(personal.AboveRangePercent, 1));
        (row["ownRangeLow"], row["ownRangeHigh"], row["ownRangeVaries"]).Should().Be((80.0, 180.0, "yes"));
        readLog.Datasets.Should().Equal("glucose", "target_group", "profiles");
    }

    [Fact]
    public async Task The_own_range_is_read_at_the_end_of_the_range_not_now()
    {
        var harness = new Harness();
        harness.WithTargetRange(("00:00", 80, 160));
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead, Scope.TherapyRead);
        var end = Now.AddDays(-3);
        var spec = Spec($$"""
            { "version": 1, "range": { "from": "{{Now.AddDays(-5):O}}", "to": "{{end:O}}" }, "panels": [ { "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles",
              "bindings": { "columns": ["timeInOwnRange"] } } ] }
            """);

        await runner.RunAsync(spec, context, CancellationToken.None);

        harness.Profiles.Invocations
            .Where(i => i.Method.Name == nameof(IActiveProfileResolver.GetPermanentActiveAtAsync))
            .Select(i => Assert.IsType<long>(i.Arguments[0]))
            .Should().Equal(end.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task Own_range_fields_need_therapy_read_and_without_it_are_omitted_and_no_schedule_is_read()
    {
        var harness = new Harness();
        harness.WithTargetRange(("00:00", 80, 160));
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec(OwnRangeSpec("timeBelow", "timeBelowOwnRange", "ownRangeLow")), context, CancellationToken.None))
            .Panels.Single();

        panel.Fields.Select(f => f.Name).Should().Equal("timeBelow");
        panel.Omitted.Should().Contain(new ReportOmittedField("timeBelowOwnRange", Scope.TherapyRead))
            .And.Contain(new ReportOmittedField("ownRangeLow", Scope.TherapyRead));
        harness.ScheduleReads.Should().Be(0);
        readLog.Datasets.Should().Equal("glucose", "target_group");
    }

    [Fact]
    public async Task A_failed_target_range_read_empties_only_the_own_range_fields()
    {
        var harness = new Harness();
        harness.TargetRanges.Setup(t => t.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("connection refused"));
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TherapyRead);

        var panel = (await runner.RunAsync(Spec(OwnRangeSpec("timeBelow", "cv", "timeBelowOwnRange", "ownRangeLow")), context, CancellationToken.None))
            .Panels.Single();

        panel.Status.Should().Be(ReportPanelStatus.Ok);
        var row = panel.Rows.Single();
        row["timeBelow"].Should().NotBeNull();
        row["cv"].Should().NotBeNull();
        (row["timeBelowOwnRange"], row["ownRangeLow"]).Should().Be(((object?)null, (object?)null));
        readLog.Datasets.Should().Equal("glucose", "target_group");
    }

    [Fact]
    public async Task A_failed_glucose_read_fails_the_panel_and_no_target_range_read_outlives_the_run()
    {
        var harness = new Harness();
        harness.WithTargetRange(("00:00", 80, 160));
        harness.Glucose.Setup(g => g.GetForAnalyticsAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ThrowsAsync(new NpgsqlException("connection refused"));
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead, Scope.TherapyRead);

        var panel = (await runner.RunAsync(Spec(OwnRangeSpec("timeBelowOwnRange")), context, CancellationToken.None)).Panels.Single();

        panel.Status.Should().Be(ReportPanelStatus.Failed);
        harness.ScheduleReads.Should().Be(0, "the target range is read after the readings, so none is still running in a scope the run has left");
    }

    [Fact]
    public async Task A_defect_reading_the_target_range_fails_the_panel_rather_than_emptying_the_own_range_fields()
    {
        var harness = new Harness();
        harness.TargetRanges.Setup(t => t.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("defect"));
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead, Scope.TherapyRead);

        var panel = (await runner.RunAsync(Spec(OwnRangeSpec("timeBelowOwnRange")), context, CancellationToken.None)).Panels.Single();

        panel.Status.Should().Be(ReportPanelStatus.Failed);
    }

    [Fact]
    public async Task Statistics_with_treatments_read_no_therapy_settings_for_the_insulin_figures()
    {
        var harness = new Harness();
        harness.WithBoluses((Now.AddDays(-1), 10));
        harness.Temps.Setup(t => t.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TempBasal { StartTimestamp = Now.AddHours(-3).UtcDateTime, EndTimestamp = Now.AddHours(-2).UtcDateTime, Rate = 2 }]);
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var row = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 48 }, "panels": [
              { "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles", "bindings": { "columns": ["tdd", "basalEstimated"] } } ] }
            """), context, CancellationToken.None)).Panels.Single().Rows.Single();

        row["tdd"].Should().Be(6.0, "10 U of bolus and 2 U of temp basal over two days");
        row["basalEstimated"].Should().Be(true, "the schedule between the temp and the window's ends is not counted");
        harness.BasalScheduleReads.Should().Be(0);
        harness.Therapy.Verify(t => t.HasDataAsync(It.IsAny<CancellationToken>()), Times.Never);
        harness.StateSpans.Verify(s => s.GetByCategories(
                It.Is<IEnumerable<StateSpanCategory>>(c => c.Contains(StateSpanCategory.Override)),
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never, "a temp basal with no scheduled rate is not filled from the profile for a dataset");
        readLog.Datasets.Should().Equal("glucose", "target_group", "treatments");
    }

    [Fact]
    public void The_basal_mark_is_declared_in_words_for_treatments_and_shown_only_by_name()
    {
        var field = GlucoseStatisticsDataset.BasalEstimatedField;

        (field.Name, field.Label, field.Kind, field.Scope, field.OnRequest)
            .Should().Be(("basalEstimated", "Basal not exact", ReportFieldKind.Category, Scope.TreatmentsRead, true));
        field.Description.Should().StartWith("true when the basal insulin is not exact:")
            .And.EndWith("where the pump reported nothing.");
        new DailySummaryDataset().Fields.Select(f => f.Name).Should().Contain("basalEstimated");
        DailySummaryDataset.TreatmentFields.Should().BeEquivalentTo(
            new DailySummaryDataset().Fields.Where(f => f.Scope == Scope.TreatmentsRead).Select(f => f.Name));
    }

    [Fact]
    public async Task Statistics_with_treatments_do_not_show_the_basal_mark_unless_a_panel_names_it()
    {
        var harness = new Harness();
        harness.WithBoluses((Now.AddDays(-1), 10));
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 48 }, "panels": [ { "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Fields.Select(f => f.Name).Should().Contain("tdd").And.NotContain("basalEstimated");
    }

    [Fact]
    public async Task Statistics_with_treatments_and_therapy_read_count_the_basal_schedule_and_record_the_profile_read()
    {
        var harness = new Harness();
        harness.WithBoluses((Now.AddDays(-1), 10));
        harness.WithBasalSchedule(1.0);
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead);

        var row = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 48 }, "panels": [
              { "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles", "bindings": { "columns": ["tdd", "basalPercent", "basalEstimated"] } } ] }
            """), context, CancellationToken.None)).Panels.Single().Rows.Single();

        row["tdd"].Should().Be(29.0, "10 U of bolus and 48 hours of schedule at 1 U/h, over two days");
        row["basalEstimated"].Should().Be(false);
        harness.BasalScheduleReads.Should().Be(1);
        readLog.Datasets.Should().Equal("glucose", "target_group", "treatments", "profiles");
    }

    [Fact]
    public async Task Statistics_with_basal_injections_read_no_schedule_even_with_therapy_read_and_are_exact()
    {
        var harness = new Harness();
        harness.WithBoluses((Now.AddDays(-1), 10));
        harness.WithBasalSchedule(1.0);
        harness.Injections.Setup(i => i.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. new[] { -54, -30 }.Select(h => new BasalInjection { Timestamp = Now.AddHours(h).UtcDateTime, Units = 20 })]);
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead);

        var row = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 48 }, "panels": [
              { "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles", "bindings": { "columns": ["tdd", "basalEstimated"] } } ] }
            """), context, CancellationToken.None)).Panels.Single().Rows.Single();

        row["tdd"].Should().Be(15.0, "10 U of bolus and the 20 U injection of the period, over two days");
        row["basalEstimated"].Should().Be(false);
        harness.BasalScheduleReads.Should().Be(0);
        readLog.Datasets.Should().NotContain("profiles");
    }

    /// <summary>One temp basal of an hour on 28 October, with no basal schedule in force at any time.</summary>
    private static Harness PumpWithNoSchedule()
    {
        var harness = new Harness();
        harness.Temps.Setup(t => t.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TempBasal
            {
                StartTimestamp = new DateTime(2026, 10, 28, 10, 0, 0, DateTimeKind.Utc),
                EndTimestamp = new DateTime(2026, 10, 28, 11, 0, 0, DateTimeKind.Utc),
                Rate = 2,
            }]);
        return harness;
    }

    [Fact]
    public async Task Statistics_say_how_long_the_insulin_figures_leave_out()
    {
        var (runner, context, _) = PumpWithNoSchedule().Arrange(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "from": "2026-10-28T00:00:00Z", "to": "2026-10-29T00:00:00Z" }, "panels": [
              { "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles", "bindings": { "columns": ["tdd", "basalScheduleMissingHours"] } } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Rows.Single()["tdd"].Should().Be(2.0);
        panel.Rows.Single()["basalScheduleMissingHours"].Should().Be(13.0, "a loop's time before its first record is not known to be a pump's");
        panel.Summary.Should().Contain("Basal schedule not available for 13 h.");
    }

    [Fact]
    public async Task Daily_summary_says_how_long_each_days_insulin_leaves_out()
    {
        var (runner, context, _) = PumpWithNoSchedule().Arrange(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "from": "2026-10-27T00:00:00Z", "to": "2026-10-29T00:00:00Z" }, "panels": [
              { "dataset": { "name": "daily_summary" }, "kind": "table", "bindings": { "columns": ["date", "basalScheduleMissingHours"] } } ] }
            """), context, CancellationToken.None)).Panels.Single();

        var rows = panel.Rows.ToDictionary(r => (string)r["date"]!, r => r["basalScheduleMissingHours"]);
        rows["2026-10-27"].Should().Be(0.0);
        rows["2026-10-28"].Should().Be(13.0);
        panel.Summary.Should().Contain("Basal schedule not available for 13 h over 1 day.");
    }

    [Fact]
    public async Task Daily_summary_with_therapy_read_counts_the_schedule_and_records_the_profile_read()
    {
        var harness = new Harness();
        harness.WithBasalSchedule(1.0);
        harness.WithCarbs((new DateTimeOffset(2026, 10, 27, 12, 0, 0, TimeSpan.Zero), 20));
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 72 }, "panels": [
              { "dataset": { "name": "daily_summary" }, "kind": "table", "bindings": { "columns": ["date", "totalBasal", "basalEstimated"] } } ] }
            """), context, CancellationToken.None)).Panels.Single();

        var rows = panel.Rows.ToDictionary(r => (string)r["date"]!);
        rows["2026-10-27"]["totalBasal"].Should().Be(24.0);
        rows["2026-10-27"]["basalEstimated"].Should().Be(false);
        readLog.Datasets.Should().Equal("glucose", "treatments", "profiles");
    }

    [Fact]
    public async Task On_a_share_the_insulin_figures_say_how_long_they_leave_out_and_give_no_split()
    {
        var harness = new Harness();
        harness.WithBasalSchedule(1.0);
        harness.WithBoluses((new DateTimeOffset(2026, 10, 27, 12, 0, 0, TimeSpan.Zero), 10));
        var (runner, context, _) = harness.ArrangeShare(Scope.GlucoseRead, Scope.TreatmentsRead);

        var panels = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "from": "2026-10-27T00:00:00Z", "to": "2026-10-28T00:00:00Z" }, "panels": [
              { "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles", "bindings": { "columns": ["tdd", "basalPercent", "basalScheduleMissingHours"] } },
              { "dataset": { "name": "daily_summary" }, "kind": "table", "bindings": { "columns": ["date", "totalInsulin", "basalScheduleMissingHours"] } } ] }
            """), context, CancellationToken.None)).Panels;

        var figures = panels[0].Rows.Single();
        figures["tdd"].Should().Be(10.0);
        figures["basalPercent"].Should().BeNull();
        figures["basalScheduleMissingHours"].Should().Be(24.0);
        panels[0].Summary.Should().Contain("Insulin per day 10 U. Carbs per day 0 g. Basal schedule not available for 24 h.");
        panels[1].Rows.Single()["basalScheduleMissingHours"].Should().Be(24.0);
        harness.BasalScheduleReads.Should().Be(0);
    }

    [Fact]
    public async Task On_a_share_the_comparison_reports_own_template_carries_the_hours_each_period_leaves_out()
    {
        var harness = new Harness();
        harness.WithBoluses((Now.AddDays(-2), 10));
        var (runner, context, _) = harness.ArrangeShare(Scope.GlucoseRead, Scope.TreatmentsRead);
        var spec = ReportTemplates.Normalised(Validator, useMmol: false).Single(t => t.Template.Id == "comparison").Spec;

        var panel = (await runner.RunAsync(spec, context, CancellationToken.None)).Panels.Single();

        var insulin = panel.Rows.Single(r => (string?)r["metric"] == "insulinPerDay");
        foreach (var hours in new[] { insulin["basalScheduleMissingHoursA"], insulin["basalScheduleMissingHoursB"] })
            hours.Should().BeOfType<double>().Which.Should().BePositive();
    }

    [Fact]
    public async Task Daily_summary_gives_no_total_to_a_day_with_no_insulin_or_carb_record()
    {
        var harness = new Harness();
        harness.WithBasalSchedule(1.0);
        harness.WithCarbs((new DateTimeOffset(2026, 10, 27, 12, 0, 0, TimeSpan.Zero), 20));
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "from": "2026-10-26T00:00:00Z", "to": "2026-10-28T00:00:00Z" }, "panels": [
              { "dataset": { "name": "daily_summary" }, "kind": "table" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Rows.Select(r => (r["date"], r["totalInsulin"], r["totalCarbs"])).Should()
            .Equal(("2026-10-26", null, null), ("2026-10-27", 24.0, 20.0));
        panel.Summary.Should().Contain("No insulin or carb records on 1 of 2 days.")
            .And.Contain("Insulin by day: 24 U on every day with records.");
    }

    [Fact]
    public async Task Daily_summary_without_therapy_read_reads_no_schedule_and_says_the_basal_is_not_exact()
    {
        var harness = new Harness();
        harness.WithBasalSchedule(1.0);
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 72 }, "panels": [
              { "dataset": { "name": "daily_summary" }, "kind": "table", "bindings": { "columns": ["date", "totalBasal", "basalEstimated"] } } ] }
            """), context, CancellationToken.None)).Panels.Single();

        var rows = panel.Rows.ToDictionary(r => (string)r["date"]!);
        rows["2026-10-27"]["totalBasal"].Should().BeNull("nothing is recorded");
        rows["2026-10-27"]["basalEstimated"].Should().Be(true);
        harness.BasalScheduleReads.Should().Be(0);
        readLog.Datasets.Should().Equal("glucose");
    }

    [Fact]
    public async Task Statistics_with_treatments_add_insulin_and_carbs_per_day()
    {
        var harness = new Harness();
        harness.WithBoluses((Now.AddDays(-1), 10), (Now.AddHours(-30), 18));
        harness.WithCarbs((Now.AddDays(-1), 140));
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 48 }, "panels": [ { "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Rows.Single()["tdd"].Should().Be(14.0, "28 U of bolus over two days, no basal recorded");
        panel.Rows.Single()["carbsPerDay"].Should().Be(70.0);
        panel.Summary.Should().Contain("Insulin per day 14 U, 0% of it basal. Carbs per day 70 g.");
        readLog.Datasets.Should().Equal("glucose", "target_group", "treatments");
    }

    // ---- glucose_statistics comparison figures ----

    [Fact]
    public async Task The_comparison_figures_equal_the_calculators_for_the_same_period_and_add_no_read()
    {
        var harness = new Harness();
        harness.WithBoluses((Now.AddDays(-1), 10), (Now.AddHours(-30), 18));
        harness.WithCarbs((Now.AddDays(-1), 140));
        harness.Temps.Setup(t => t.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TempBasal { StartTimestamp = Now.AddHours(-3).UtcDateTime, EndTimestamp = Now.AddHours(-2).UtcDateTime, Rate = 2 }]);
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);
        var keys = GlucoseStatisticsDataset.ComparisonFigures.Select(f => f.Key).ToArray();

        var panel = (await runner.RunAsync(Spec(OwnRangeSpec(keys)), context, CancellationToken.None)).Panels.Single();
        var (glucoseReads, scheduleReads) = (harness.GlucoseReads, harness.ScheduleReads);
        var from = Now.AddDays(-14).UtcDateTime;
        var analysis = await harness.RangeAnalytics().ReadAsync(from, Now.UtcDateTime, DiabetesPopulation.Type1Adult, null, CancellationToken.None);
        var reader = context.Services.GetRequiredService<InsulinDeliveryReader>();
        var records = await reader.ReadDeliveryRecordsAsync(from, Now.UtcDateTime, CancellationToken.None);
        var basal = await reader.DeliverAsync(records.Insulin.Basal, from, Now.UtcDateTime, BasalScheduleAccess.NotReadable, CancellationToken.None);
        var insulin = reader.Calculate(records, basal, from, Now.UtcDateTime);
        var period = new PeriodComparisonCalculator.PeriodFigures(analysis, insulin);
        var compared = PeriodComparisonCalculator.Build(period, period, GlucoseUnit.MgDl).Metrics.ToDictionary(m => m.Metric);

        var row = panel.Rows.Single();
        panel.Fields.Select(f => f.Name).Should().Equal(keys);
        foreach (var figure in GlucoseStatisticsDataset.ComparisonFigures)
            row[figure.Key].Should().Be((object?)compared[figure.Metric].ValueA, figure.Key);
        foreach (var key in new[] { "gri", "highMinutesPerDay", "lowEpisodesPerDay", "median", "mage", "basalPerDay", "bolusesPerDay", "daysWithData" })
            row[key].Should().NotBeNull(key);
        panel.Fields.Single(f => f.Name == "median").Unit.Should().Be("mg/dL");
        (glucoseReads, scheduleReads).Should().Be((1, 0), "the figures come from the analysis and the insulin read the row already makes");
        readLog.Datasets.Should().Equal("glucose", "target_group", "treatments");
    }

    [Fact]
    public async Task Comparison_insulin_figures_need_treatments_read_and_are_named_as_omitted_only_by_a_panel_that_asks_for_them()
    {
        var harness = new Harness();
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [
              { "id": "named", "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles",
                "bindings": { "columns": ["gri", "basalPerDay", "icr", "basalEstimated"] } },
              { "id": "plain", "dataset": { "name": "glucose_statistics" }, "kind": "stat_tiles",
                "bindings": { "columns": ["timeBelow"] } } ] }
            """), context, CancellationToken.None);

        var named = result.Panels.Single(p => p.Id == "named");
        named.Fields.Select(f => f.Name).Should().Equal("gri");
        named.Rows.Single()["gri"].Should().NotBeNull();
        named.Omitted.Should().Equal(
            new[] { "tdd", "basalPercent", "carbsPerDay", "basalPerDay", "icr", "basalEstimated" }.Select(f => new ReportOmittedField(f, Scope.TreatmentsRead)));
        named.Summary.Should().EndWith("Fields omitted: tdd, basalPercent, carbsPerDay, basalPerDay, icr, basalEstimated (scope not granted).");
        result.Panels.Single(p => p.Id == "plain").Omitted.Select(o => o.Field).Should().Equal(GlucoseStatisticsDataset.InsulinFields);
        harness.VerifyNoInsulinRead();
        harness.GlucoseReads.Should().Be(1);
        readLog.Datasets.Should().Equal("glucose", "target_group");
    }

    // ---- current_status ----

    private static TrackerInstance Tracker(TrackerCategory category, int lifespanHours, double ageHours) => new()
    {
        Id = Guid.NewGuid(),
        Definition = TrackerDefinition.Restore(Guid.NewGuid(), category.ToString(), category,
            lifespanHours: lifespanHours, dashboardVisibility: DashboardVisibility.Off),
        StartedAt = Now.UtcDateTime.AddHours(-ageHours),
    };

    [Fact]
    public async Task Current_status_reads_the_hours_since_the_latest_reading_and_the_soonest_sensor_and_site_trackers()
    {
        var harness = new Harness();
        harness.Canonical.Setup(c => c.GetLatestUsableAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorGlucose { Timestamp = Now.UtcDateTime.AddMinutes(-95), Mgdl = 120 });
        harness.Trackers.Setup(t => t.GetActiveInstancesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            Tracker(TrackerCategory.Sensor, 240, 200),
            Tracker(TrackerCategory.Sensor, 240, 250),
            Tracker(TrackerCategory.Pod, 72, 30),
            Tracker(TrackerCategory.Reservoir, 72, 70),
        ]);
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.AlertsRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "current_status" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        var row = panel.Rows.Single();
        row["hoursSinceReading"].Should().Be(1.6);
        row["sensorHoursLeft"].Should().Be(-10.0, "the soonest sensor, past due, though the dashboard hides it");
        row["siteHoursLeft"].Should().Be(42.0);
        panel.Summary.Should().Contain("Sensor hours left: -10.").And.Contain("Site hours left: 42.");
        readLog.Datasets.Should().Equal("glucose", "trackers");
    }

    [Fact]
    public async Task Current_status_leaves_the_trackers_on_board_figures_and_fluid_out_without_their_scopes_and_has_no_value_without_a_reading()
    {
        var harness = new Harness();
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "current_status" }, "kind": "stat_tiles" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        var row = panel.Rows.Single();
        row["hoursSinceReading"].Should().BeNull();
        row.Should().NotContainKeys("sensorHoursLeft", "siteHoursLeft", "insulinOnBoard", "carbsOnBoard", "hoursSinceFluid", "fluidToday");
        panel.Omitted.Select(o => o.Field).Should().Equal(
            "sensorHoursLeft", "siteHoursLeft", "insulinOnBoard", "carbsOnBoard", "hoursSinceFluid", "fluidToday");
        harness.Trackers.Verify(t => t.GetActiveInstancesAsync(It.IsAny<CancellationToken>()), Times.Never);
        readLog.Datasets.Should().BeEmpty();
    }
}
