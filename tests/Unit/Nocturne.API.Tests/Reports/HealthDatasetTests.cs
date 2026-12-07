using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>Heart rate, steps and sleep as report datasets.</summary>
public class HealthDatasetTests
{
    private static readonly DateTimeOffset To = new(2026, 10, 29, 0, 0, 0, TimeSpan.Zero);

    private static ReportDatasetRequest Request(ReportDatasetParameters parameters, IServiceProvider services, ReportReadLog log, TimeSpan span) =>
        new(parameters, ReportPanelKind.Chart, To - span, To, false, new HashSet<string>(), services, log, Zone: TimeZoneInfo.Utc);

    [Fact]
    public async Task Heart_rate_rows_hold_the_mean_lowest_and_highest_minute_average_of_each_slot()
    {
        var heart = new Mock<IHeartRateService>();
        heart.Setup(h => h.GetHeartRateMinuteAveragesByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                // Minutes 9954 and 9955 of the week: one seven-minute slot.
                new HeartRate { Timestamp = To.AddHours(-2).AddMinutes(-6).UtcDateTime, Bpm = 60 },
                new HeartRate { Timestamp = To.AddHours(-2).AddMinutes(-5).UtcDateTime, Bpm = 80 },
                new HeartRate { Timestamp = To.AddHours(-1).UtcDateTime, Bpm = 100 },
            ]);
        var log = new ReportReadLog();

        var output = await new HeartRateDataset().RunAsync(
            Request(new HeartRateParameters(), new ServiceCollection().AddSingleton(heart.Object).BuildServiceProvider(), log, TimeSpan.FromHours(3)),
            CancellationToken.None);

        output.Rows.Should().HaveCount(3, "three hours of minutes fit the budget, so each minute is its own slot");
        output.Sentence.Should().Be("Heart rate: mean 80 bpm, from 60 to 100 bpm, over 3 minutes.");
        log.Datasets.Should().Equal("heart_rates");

        var week = await new HeartRateDataset().RunAsync(
            Request(new HeartRateParameters(), new ServiceCollection().AddSingleton(heart.Object).BuildServiceProvider(), new ReportReadLog(), TimeSpan.FromDays(7)),
            CancellationToken.None);
        var first = week.Rows.First();
        new[] { first["bpm"], first["bpmMin"], first["bpmMax"] }.Should().Equal([70.0, 60.0, 80.0], "a week is cut into seven-minute slots");
        week.Resolution!.IntervalMinutes.Should().Be(7);
    }

    [Fact]
    public async Task A_whole_read_of_heart_rate_keeps_at_most_the_whole_row_cap_and_says_where_it_stops()
    {
        var from = To.AddDays(-90);
        var minutes = Enumerable.Range(0, ReportDatasetRequest.MaxWholeRows + 10)
            .Select(i => new HeartRate { Timestamp = from.AddMinutes(i).UtcDateTime, Bpm = 60 }).ToList();
        var heart = new Mock<IHeartRateService>();
        heart.Setup(h => h.GetHeartRateMinuteAveragesByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(minutes);
        var services = new ServiceCollection().AddSingleton(heart.Object).BuildServiceProvider();

        var whole = await new HeartRateDataset().RunAsync(
            Request(new HeartRateParameters(), services, new ReportReadLog(), TimeSpan.FromDays(90)) with { Whole = true }, CancellationToken.None);
        var sampled = await new HeartRateDataset().RunAsync(
            Request(new HeartRateParameters(), services, new ReportReadLog(), TimeSpan.FromDays(90)), CancellationToken.None);

        whole.Rows.Should().HaveCount(ReportDatasetRequest.MaxWholeRows);
        whole.CutNote.Should().Be(
            $"Only the first {ReportDatasetRequest.MaxWholeRows} minutes are drawn, to {ReportFacts.Instant(from.AddMinutes(ReportDatasetRequest.MaxWholeRows - 1), new ReportClock(TimeZoneInfo.Utc))}.");
        whole.Resolution!.SourceRows.Should().Be(ReportDatasetRequest.MaxWholeRows + 10);
        sampled.CutNote.Should().BeNull("a sampled read keeps within its budget by its slots");
    }

    [Fact]
    public async Task Steps_are_added_up_per_slot_without_records_that_may_be_running_totals()
    {
        var steps = new Mock<IStepCountService>();
        steps.Setup(s => s.GetStepCountsByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new StepCount { Timestamp = To.AddHours(-2).UtcDateTime, Metric = 300 },
                new StepCount { Timestamp = To.AddHours(-2).AddMinutes(5).UtcDateTime, Metric = 200 },
                new StepCount { Timestamp = To.AddHours(-1).UtcDateTime, Metric = 9000, Source = StepCount.PossibleRunningTotalFlag, Type = StepCount.XDripStepsTotalType },
            ]);

        var output = await new StepsDataset().RunAsync(
            Request(new StepsParameters(), new ServiceCollection().AddSingleton(steps.Object).BuildServiceProvider(), new ReportReadLog(), TimeSpan.FromDays(1)),
            CancellationToken.None);

        output.Rows.Should().ContainSingle().Which["steps"].Should().Be(500.0);
        output.Facts[0].Value.Should().Be("500");
    }

    [Fact]
    public async Task A_sleep_session_is_a_span_and_hours_on_its_night_without_its_heart_figures()
    {
        var sleep = new Mock<ISleepSessionRepository>();
        sleep.Setup(s => s.GetSessionsAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new SleepSession
                {
                    StartTime = To.AddDays(-1).AddHours(-2).UtcDateTime, EndTime = To.AddDays(-1).AddHours(6).UtcDateTime,
                    Type = SleepSessionType.Overnight, TotalSleepMs = 7 * 3_600_000L + 1_800_000, AvgHeartRate = 55,
                },
                new SleepSession
                {
                    StartTime = To.AddHours(-10).UtcDateTime, EndTime = To.AddHours(-9).UtcDateTime, Type = SleepSessionType.Nap, TotalSleepMs = 3_600_000,
                },
            ]);

        var output = await new SleepDataset().RunAsync(
            Request(new SleepParameters(), new ServiceCollection().AddSingleton(sleep.Object).BuildServiceProvider(), new ReportReadLog(), TimeSpan.FromDays(3)),
            CancellationToken.None);

        output.Rows.Select(r => r["kind"]).Should().Equal("Overnight", "Nap");
        output.Rows[0]["totalSleep"].Should().Be(7.5);
        output.Rows[0]["night"].Should().Be(To.AddDays(-1).ToUnixTimeMilliseconds());
        output.Rows.Should().OnlyContain(r => r.Keys.All(k => !k.Contains("heart", StringComparison.OrdinalIgnoreCase)));
        new SleepDataset().Fields.Select(f => f.Name).Should().NotContain(n => n.Contains("Heart") || n.Contains("Hrv") || n.Contains("Spo2"));
        output.Sentence.Should().Be("Overnight sleep: median 7.5 h, from 7.5 h to 7.5 h over 1 night.");
    }

    private static ReportDatasetRequest Tiles(ReportDatasetParameters parameters, IServiceProvider services, TimeSpan span) =>
        new(parameters, ReportPanelKind.StatTiles, To - span, To, false, new HashSet<string>(), services, new ReportReadLog(), Zone: TimeZoneInfo.Utc);

    [Fact]
    public async Task Steps_per_day_is_the_mean_over_the_days_with_steps_and_its_coverage_is_those_days()
    {
        var steps = new Mock<IStepCountService>();
        steps.Setup(s => s.GetStepCountsByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new StepCount { Timestamp = To.AddDays(-3).AddHours(9).UtcDateTime, Metric = 1000 },
                new StepCount { Timestamp = To.AddDays(-3).AddHours(18).UtcDateTime, Metric = 500 },
                new StepCount { Timestamp = To.AddDays(-1).AddHours(12).UtcDateTime, Metric = 3000 },
                new StepCount { Timestamp = To.AddDays(-1).AddHours(13).UtcDateTime, Metric = 9000, Source = StepCount.PossibleRunningTotalFlag, Type = StepCount.XDripStepsTotalType },
            ]);

        var output = await new StepsDataset().RunAsync(
            Tiles(new StepsParameters(), new ServiceCollection().AddSingleton(steps.Object).BuildServiceProvider(), TimeSpan.FromDays(3)),
            CancellationToken.None);

        var row = output.Rows.Should().ContainSingle().Subject;
        row["stepsPerDay"].Should().Be(2250.0, "1500 and 3000 on the two days with steps; the day with none is not in the mean");
        row[StepsDataset.CoverageField].Should().Be(66.7);
        output.Sentence.Should().Be("Steps: 2,250 a day, over 2 days with steps in 3.");
    }

    [Fact]
    public async Task Overnight_sleep_is_the_median_night_with_a_nights_sessions_added_up_and_naps_left_out()
    {
        var sleep = new Mock<ISleepSessionRepository>();
        sleep.Setup(s => s.GetSessionsAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new SleepSession
                {
                    StartTime = To.AddDays(-3).AddHours(-1).UtcDateTime, EndTime = To.AddDays(-3).AddHours(2).UtcDateTime,
                    Type = SleepSessionType.Overnight, TotalSleepMs = 3 * 3_600_000L,
                },
                new SleepSession
                {
                    StartTime = To.AddDays(-3).AddHours(3).UtcDateTime, EndTime = To.AddDays(-3).AddHours(7).UtcDateTime,
                    Type = SleepSessionType.Overnight, TotalSleepMs = 4 * 3_600_000L,
                },
                new SleepSession
                {
                    StartTime = To.AddDays(-1).AddHours(-2).UtcDateTime, EndTime = To.AddDays(-1).AddHours(6).UtcDateTime,
                    Type = SleepSessionType.Overnight, TotalSleepMs = 8 * 3_600_000L,
                },
                new SleepSession
                {
                    StartTime = To.AddHours(-10).UtcDateTime, EndTime = To.AddHours(-9).UtcDateTime, Type = SleepSessionType.Nap, TotalSleepMs = 3_600_000,
                },
            ]);

        var output = await new SleepDataset().RunAsync(
            Tiles(new SleepParameters(), new ServiceCollection().AddSingleton(sleep.Object).BuildServiceProvider(), TimeSpan.FromDays(3)),
            CancellationToken.None);

        var row = output.Rows.Should().ContainSingle().Subject;
        row["overnightSleep"].Should().Be(7.5, "the median of a 7-hour night (3 and 4 hours) and an 8-hour night");
        row[SleepDataset.CoverageField].Should().Be(66.7);
    }

    [Fact]
    public async Task Mean_heart_rate_is_over_every_minute_with_one_and_its_coverage_is_the_days_with_one()
    {
        var heart = new Mock<IHeartRateService>();
        heart.Setup(h => h.GetHeartRateMinuteAveragesByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new HeartRate { Timestamp = To.AddDays(-3).AddHours(9).UtcDateTime, Bpm = 60 },
                new HeartRate { Timestamp = To.AddDays(-3).AddHours(10).UtcDateTime, Bpm = 70 },
                new HeartRate { Timestamp = To.AddDays(-1).AddHours(12).UtcDateTime, Bpm = 95 },
                new HeartRate { Timestamp = To.AddDays(-1).AddHours(13).UtcDateTime, Bpm = 0 },
            ]);
        var log = new ReportReadLog();

        var output = await new HeartRateDataset().RunAsync(
            Tiles(new HeartRateParameters(), new ServiceCollection().AddSingleton(heart.Object).BuildServiceProvider(), TimeSpan.FromDays(3)) with { ReadLog = log },
            CancellationToken.None);

        var row = output.Rows.Should().ContainSingle().Subject;
        row["meanHeartRate"].Should().Be(75.0, "60, 70 and 95 over three minutes; a minute of 0 bpm is no reading");
        row[HeartRateDataset.CoverageField].Should().Be(66.7, "two of the three days have a heart rate");
        output.Sentence.Should().Be("Heart rate: mean 75 bpm, over 2 days with a heart rate in 3.");
        output.Facts.Should().ContainSingle().Which.Value.Should().Be("75");
        log.Datasets.Should().Equal("heart_rates");
    }

    [Fact]
    public async Task A_period_with_no_heart_rate_gives_no_mean_and_no_coverage()
    {
        var heart = new Mock<IHeartRateService>();
        heart.Setup(h => h.GetHeartRateMinuteAveragesByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var output = await new HeartRateDataset().RunAsync(
            Tiles(new HeartRateParameters(), new ServiceCollection().AddSingleton(heart.Object).BuildServiceProvider(), TimeSpan.FromDays(7)),
            CancellationToken.None);

        output.Rows[0]["meanHeartRate"].Should().BeNull();
        output.Rows[0][HeartRateDataset.CoverageField].Should().BeNull();
        output.Facts.Should().BeEmpty();
        output.Sentence.Should().Be("No heart rate in this period.");
    }

    [Fact]
    public void Mean_heart_rate_is_a_period_fact_judged_on_its_coverage_and_of_the_stat_tiles_only()
    {
        var dataset = new HeartRateDataset();

        FlagFacts.Of(dataset).Select(f => (f.Name, f.FlagFact!.Kind, f.FlagFact.CoverageField)).Should().Equal(
            ("meanHeartRate", ReportFlagFactKind.Period, HeartRateDataset.CoverageField),
            (HeartRateDataset.CoverageField, ReportFlagFactKind.Period, null));
        dataset.FieldsFor(ReportPanelKind.Table).Select(f => f.Name).Should().Equal("time", "bpm", "bpmMin", "bpmMax");
        dataset.PanelKinds.Should().Equal(ReportPanelKind.StatTiles, ReportPanelKind.Table);
    }

    [Fact]
    public void Steps_per_day_and_overnight_sleep_are_period_facts_judged_on_their_coverage()
    {
        FlagFacts.Of(new StepsDataset()).Select(f => (f.Name, f.FlagFact!.Kind, f.FlagFact.CoverageField)).Should().Equal(
            ("stepsPerDay", ReportFlagFactKind.Period, StepsDataset.CoverageField),
            (StepsDataset.CoverageField, ReportFlagFactKind.Period, null));
        FlagFacts.Of(new SleepDataset()).Select(f => (f.Name, f.FlagFact!.Kind, f.FlagFact.CoverageField)).Should().Equal(
            ("overnightSleep", ReportFlagFactKind.Period, SleepDataset.CoverageField),
            (SleepDataset.CoverageField, ReportFlagFactKind.Period, null));
    }

    [Theory]
    [InlineData("heart_rate", Scope.HeartRateRead)]
    [InlineData("steps", Scope.StepCountRead)]
    [InlineData("sleep", Scope.SleepRead)]
    public void Each_signal_needs_its_own_read_scope(string name, string scope)
    {
        ReportCatalogueTests.Catalogue(false, Scope.GlucoseRead, Scope.TreatmentsRead).Datasets.Single(d => d.Name == name).Permitted.Should().BeFalse();
        ReportCatalogueTests.Catalogue(false, scope).Datasets.Single(d => d.Name == name).Permitted.Should().BeTrue();
    }

    [Fact]
    public void The_lowest_heart_rate_folds_onto_a_grid_as_the_lowest_and_the_highest_as_the_highest()
    {
        var fields = new HeartRateDataset().Fields;
        fields.Single(f => f.Name == "bpmMin").Aggregate.Should().Be(ReportAggregate.Min);
        fields.Single(f => f.Name == "bpmMax").Aggregate.Should().Be(ReportAggregate.Max);

        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows =
        [
            new Dictionary<string, object?> { ["time"] = 0L, ["bpmMin"] = 60.0, ["bpmMax"] = 90.0 },
            new Dictionary<string, object?> { ["time"] = 60_000L, ["bpmMin"] = 50.0, ["bpmMax"] = 120.0 },
        ];
        var folded = ReportGrid.FoldRows(rows, "time", [.. fields.Where(f => f.Name is "bpmMin" or "bpmMax")], null, [], ReportXKind.Time, 15, 0, 3_600_000);

        folded.Should().ContainSingle();
        (folded[0]["bpmMin"], folded[0]["bpmMax"]).Should().Be(((object?)50.0, (object?)120.0));
    }
}
