using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// rolling_figures gives each period fact of glucose_statistics over a rolling window at each step of a range: each row
/// is what a read of glucose_statistics over its window gives, the last is the figure a goal is judged on now, and the
/// whole series reads the database once through the run's cache.
/// </summary>
public class RollingFiguresDatasetTests
{
    private static readonly DateTimeOffset Now = RecordDatasetTests.Now;

    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    /// <summary>The days of readings and records before <see cref="Now"/>: more than the longest range plus the longest window.</summary>
    private const int HistoryDays = 280;

    private static readonly string[] AllScopes = [Scope.GlucoseRead, Scope.TherapyRead, Scope.TreatmentsRead];

    private static readonly IReadOnlyList<string> ValueFields =
        [.. new RollingFiguresDataset().Fields.Select(f => f.Name).Where(n => n != RollingFiguresDataset.TimeField)];

    /// <summary>Every five minutes over <see cref="HistoryDays"/>, values over every band and drifting by day, with two gaps.</summary>
    private static List<SensorGlucose> Readings()
    {
        var start = Now.AddDays(-HistoryDays);
        bool InGap(DateTimeOffset at) =>
            (at >= Now.AddDays(-40) && at < Now.AddDays(-37)) || (at >= Now.AddDays(-100) && at < Now.AddDays(-95).AddHours(7));
        return Enumerable.Range(0, HistoryDays * 288)
            .Select(i => (At: start.AddMinutes(5 * i), Index: i))
            .Where(r => !InGap(r.At))
            .Select(r => new SensorGlucose
            {
                Id = Guid.NewGuid(),
                Timestamp = r.At.UtcDateTime,
                Mgdl = 40 + r.Index * 37 % 260 + r.Index / 288 % 23 * 6,
            })
            .ToList();
    }

    /// <summary>A harness whose repositories read as the database does: bounds inclusive, in time order, paged by cursor.</summary>
    private static RecordDatasetTests.Harness Arrange()
    {
        var harness = new RecordDatasetTests.Harness("Europe/London");
        var readings = Readings().OrderBy(r => r.Timestamp).ThenBy(r => r.Id).ToList();
        harness.Glucose.Setup(g => g.GetForAnalyticsAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int offset, bool _, DateTime? afterAt, Guid? afterId,
                CancellationToken _, Guid? _, GlucoseStreams _) =>
            {
                var rows = readings.Where(r => r.Timestamp >= from && r.Timestamp <= to);
                rows = afterAt is { } at && afterId is { } id
                    ? rows.Where(r => r.Timestamp > at || (r.Timestamp == at && r.Id.CompareTo(id) > 0))
                    : rows.Skip(offset);
                return rows.Take(limit).ToList();
            });

        var start = Now.AddDays(-HistoryDays).UtcDateTime;
        var boluses = Enumerable.Range(0, HistoryDays * 4).Select(i => new Bolus
        {
            Id = Guid.NewGuid(),
            Timestamp = start.AddHours(6 * i).AddMinutes(13),
            Insulin = 1 + i % 7 * 0.5,
            Kind = i % 3 == 0 ? BolusKind.Algorithm : BolusKind.Manual,
        }).ToList();
        var carbs = Enumerable.Range(0, HistoryDays * 3).Select(i => new CarbIntake
        {
            Id = Guid.NewGuid(),
            Timestamp = start.AddHours(8 * i).AddMinutes(41),
            Carbs = 10 + i % 5 * 10,
        }).ToList();
        var temps = Enumerable.Range(0, HistoryDays * 8).Select(i => new TempBasal
        {
            Id = Guid.NewGuid(),
            StartTimestamp = start.AddHours(3 * i).AddMinutes(7),
            EndTimestamp = start.AddHours(3 * i).AddMinutes(37),
            Rate = 0.5 + i % 4 * 0.25,
        }).ToList();
        harness.Boluses.Setup(b => b.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, BolusKind? kind, DateTime? _, Guid? _, CancellationToken _) =>
                boluses.Where(b => b.Timestamp >= from && b.Timestamp <= to && (kind is null || b.Kind == kind)).ToList());
        harness.Carbs.Setup(c => c.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, DateTime? _, Guid? _, CancellationToken _) =>
                carbs.Where(c => c.Timestamp >= from && c.Timestamp <= to).ToList());
        harness.Temps.Setup(t => t.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, CancellationToken _) =>
                temps.Where(t => t.StartTimestamp >= from && t.StartTimestamp <= to).ToList());
        harness.Injections.Setup(i => i.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        harness.WithTargetRange(("00:00", 80, 160), ("08:00", 90, 180));
        return harness;
    }

    private static IServiceProvider Services(RecordDatasetTests.Harness harness, params string[] scopes) =>
        harness.Arrange(scopes.Length > 0 ? scopes : AllScopes).Context.Services;

    private static ReportDatasetRequest Request(
        IServiceProvider services, RollingFiguresParameters parameters, DateTimeOffset from, DateTimeOffset to,
        IReadOnlyList<string>? fields = null, ReportReadLog? log = null, params string[] scopes) =>
        new(parameters, ReportPanelKind.Table, from, to, false, new HashSet<string>(scopes.Length > 0 ? scopes : AllScopes), services,
            log ?? new ReportReadLog(), Now: Now, Zone: London, Fields: fields ?? ValueFields);

    /// <summary>glucose_statistics read alone over (<paramref name="end"/> less <paramref name="days"/> days, <paramref name="end"/>].</summary>
    private static async Task<IReadOnlyDictionary<string, object?>> StatisticsAsync(
        IServiceProvider services, DateTimeOffset end, int days, params string[] scopes)
    {
        var output = await new GlucoseStatisticsDataset().RunAsync(new ReportDatasetRequest(
            new GlucoseStatisticsParameters(), ReportPanelKind.StatTiles, end.AddDays(-days), end, false,
            new HashSet<string>(scopes.Length > 0 ? scopes : AllScopes), services, new ReportReadLog(), Now: Now, Zone: London,
            Fields: ValueFields), CancellationToken.None);
        return output.Rows[0];
    }

    private static string Figures(IReadOnlyDictionary<string, object?> row) =>
        JsonSerializer.Serialize(ValueFields.Where(row.ContainsKey).ToDictionary(f => f, f => row[f]));

    private static readonly DateTimeOffset LocalMidnight = new(2026, 10, 29, 0, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, int, int, bool> Series => new()
    {
        { "Day", 14, 20, false },
        { "Day", 7, 10, true },
        { "Week", 14, 90, false },
        { "Week", 14, 84, true },
        { "Month", 30, 90, false },
        { "Month", 90, 90, true },
    };

    [Theory]
    [MemberData(nameof(Series))]
    public async Task Each_row_is_what_glucose_statistics_gives_over_its_window(
        string step, int windowDays, int rangeDays, bool endsAtLocalMidnight)
    {
        var every = Enum.Parse<ReportRollingStep>(step);
        var harness = Arrange();
        var services = Services(harness);
        var to = endsAtLocalMidnight ? LocalMidnight : Now;
        var parameters = new RollingFiguresParameters { WindowDays = windowDays, Every = every };

        var output = await new RollingFiguresDataset().RunAsync(Request(services, parameters, to.AddDays(-rangeDays), to), CancellationToken.None);

        var (ends, _) = RollingFiguresDataset.StepEnds(to.AddDays(-rangeDays), to, every, London);
        output.Rows.Select(r => r[RollingFiguresDataset.TimeField]).Should().Equal(ends.Select(e => (object)e.ToUnixTimeMilliseconds()));
        output.Rows.Should().HaveCountGreaterThan(1);
        foreach (var row in output.Rows)
        {
            var end = DateTimeOffset.FromUnixTimeMilliseconds((long)row[RollingFiguresDataset.TimeField]!);
            var alone = await StatisticsAsync(services, end, windowDays);
            Figures(row).Should().Be(Figures(alone), $"the row at {end:O} is glucose_statistics over the {windowDays} days before it");
        }
        output.Rows.Should().Contain(r => r["timeInOwnRange"] != null && r["tdd"] != null, "the own-range and insulin figures are read");
        output.Rows.Select(r => r["timeInRangePercent"]).Distinct().Should().HaveCountGreaterThan(1, "the windows differ");
    }

    [Fact]
    public void Weekly_steps_to_a_local_midnight_are_local_midnights_across_the_change_back_to_standard_time()
    {
        var (ends, cut) = RollingFiguresDataset.StepEnds(LocalMidnight.AddDays(-28), LocalMidnight, ReportRollingStep.Week, London);
        var (fromLocalMidnight, _) = RollingFiguresDataset.StepEnds(
            LocalMidnight.AddDays(-28).AddHours(-1), LocalMidnight, ReportRollingStep.Week, London);

        cut.Should().BeFalse();
        ends.Should().HaveCount(4, "four weeks before is local midnight in summer time, an hour before the range starts");
        fromLocalMidnight.Should().HaveCount(5);
        ends = fromLocalMidnight;
        ends.Should().OnlyContain(e => TimeZoneInfo.ConvertTime(e, London).TimeOfDay == TimeSpan.Zero);
        (ends[^1] - ends[^2]).Should().Be(TimeSpan.FromHours(169), "the week across 25 October holds the hour the clocks go back");
        (ends[1] - ends[0]).Should().Be(TimeSpan.FromDays(7));
    }

    [Fact]
    public void A_daily_step_at_a_local_time_the_change_to_summer_time_skips_is_an_hour_later()
    {
        var to = new DateTimeOffset(2026, 4, 1, 0, 30, 0, TimeSpan.Zero);

        var (ends, _) = RollingFiguresDataset.StepEnds(to.AddDays(-5), to, ReportRollingStep.Day, London);

        ends.Select(e => TimeZoneInfo.ConvertTime(e, London).ToString("MM-dd HH:mm")).Should().Equal(
            "03-27 01:30", "03-28 01:30", "03-29 02:30", "03-30 01:30", "03-31 01:30", "04-01 01:30");
    }

    [Fact]
    public void Monthly_steps_keep_the_day_of_the_month_or_the_last_day_where_a_month_is_shorter()
    {
        var to = new DateTimeOffset(2026, 7, 31, 11, 0, 0, TimeSpan.Zero);

        var (ends, _) = RollingFiguresDataset.StepEnds(to.AddDays(-90), to, ReportRollingStep.Month, London);

        ends.Select(e => TimeZoneInfo.ConvertTime(e, London).ToString("MM-dd HH:mm")).Should().Equal("05-31 12:00", "06-30 12:00", "07-31 12:00");
    }

    [Theory]
    [InlineData("timeInRangePercent")]
    [InlineData("timeInOwnRange")]
    [InlineData("tdd")]
    [InlineData(GlucoseStatisticsDataset.CoverageField)]
    public async Task The_last_row_is_the_figure_a_goal_is_judged_on_now(string field)
    {
        var harness = Arrange();
        var services = Services(harness);
        IReportDataset statistics = new GlucoseStatisticsDataset();
        var condition = new FlagFactCondition
        {
            Dataset = statistics,
            Parameters = new GlucoseStatisticsParameters(),
            Field = statistics.FieldsFor(ReportPanelKind.StatTiles).Single(f => f.Name == field),
            Glucose = FlagFactGlucose.None,
            Days = 14,
            Comparison = FlagComparison.AtLeast,
            Value = 50,
        };

        var output = await new RollingFiguresDataset().RunAsync(
            Request(services, new RollingFiguresParameters { WindowDays = 14 }, Now.AddDays(-60), Now), CancellationToken.None);
        var judged = await FlagFactEvaluator.ReadAsync(
            condition, new ReportReadShape([field]), FlagFacts.Scopes(statistics, condition.Field).ToHashSet(), services, Now, CancellationToken.None);

        output.Rows[^1][RollingFiguresDataset.TimeField].Should().Be(Now.ToUnixTimeMilliseconds());
        output.Rows[^1][field].Should().NotBeNull().And.Be(judged.Row[field]);
    }

    [Fact]
    public async Task The_whole_series_reads_the_database_once_and_audits_it_once()
    {
        var harness = Arrange();
        var services = Services(harness);
        var log = new ReportReadLog();

        var from = Now.AddDays(-59).AddHours(-1);
        var (ends, _) = RollingFiguresDataset.StepEnds(from, Now, ReportRollingStep.Day, London);
        var spanFrom = ends[0].AddDays(-14);

        var output = await new RollingFiguresDataset().RunAsync(
            Request(services, new RollingFiguresParameters { WindowDays = 14, Every = ReportRollingStep.Day }, from, Now, log: log),
            CancellationToken.None);

        output.Rows.Should().HaveCount(RollingFiguresDataset.MaxSteps);
        output.CutNote.Should().BeNull();
        harness.GlucoseReads.Should().Be(1, "the span of every window, 73 days, is read once and each window is a slice of it");
        harness.Glucose.Verify(g => g.GetForAnalyticsAsync(spanFrom.UtcDateTime, Now.UtcDateTime, null, null, It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()));
        harness.Boluses.Invocations.Should().HaveCount(2, "manual and algorithm boluses, once each");
        harness.Carbs.Invocations.Should().ContainSingle();
        harness.Temps.Invocations.Should().ContainSingle();
        harness.Injections.Invocations.Should().ContainSingle();
        harness.ScheduleReads.Should().Be(RollingFiguresDataset.MaxSteps + 1, "the permanent profile at each window's end, and the stored target range schedule once");
        log.Datasets.Should().BeEquivalentTo(new[] { "glucose", "treatments", "profiles", "target_group" }, "a run measures time in range at the person's target group, which it reads and records");
        var once = new ReportReadLog();
        var span = Request(services, new RollingFiguresParameters(), spanFrom, Now, log: once) with { Parameters = new GlucoseStatisticsParameters() };
        await new ReportRunCache().GlucoseAsync(span, CancellationToken.None);
        await new ReportRunCache().InsulinAsync(span, CancellationToken.None);
        log.RecordCount.Should().Be(once.RecordCount, "the readings and the records are counted once, for the span, and not again for each window");
    }

    [Fact]
    public async Task The_longest_range_and_window_are_read_in_spans_of_the_analytics_limit_and_each_row_still_equals_its_window()
    {
        var harness = Arrange();
        var services = Services(harness);

        var output = await new RollingFiguresDataset().RunAsync(
            Request(services, new RollingFiguresParameters { WindowDays = 90 }, Now.AddDays(-183), Now), CancellationToken.None);

        var calls = harness.Glucose.Invocations.Where(i => i.Method.Name == nameof(ISensorGlucoseRepository.GetForAnalyticsAsync)).ToList();
        calls.Should().HaveCount(4, "the 272 days and an hour from the first step's window to the range's end are four reads of at most 90 days");
        calls.Should().OnlyContain(c => (DateTime)c.Arguments[1]! - (DateTime)c.Arguments[0]! <= ReportRunCache.MaxGlucoseReadSpan);
        var (ends, _) = RollingFiguresDataset.StepEnds(Now.AddDays(-183), Now, ReportRollingStep.Week, London);
        ((DateTime)calls[0].Arguments[0]!).Should().Be(ends[0].AddDays(-90).UtcDateTime);
        ((DateTime)calls[^1].Arguments[1]!).Should().Be(Now.UtcDateTime);
        output.Rows.Should().HaveCount(27, "a step each week back to 182 days before the end");
        foreach (var row in new[] { output.Rows[0], output.Rows[^1] })
        {
            var end = DateTimeOffset.FromUnixTimeMilliseconds((long)row[RollingFiguresDataset.TimeField]!);
            Figures(row).Should().Be(Figures(await StatisticsAsync(services, end, 90)));
        }
    }

    [Fact]
    public void A_range_longer_than_183_days_is_refused_and_every_other_dataset_still_covers_90()
    {
        RecordDatasetTests.Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "panels": [ { "kind": "table", "dataset": { "name": "rolling_figures" }, "range": { "hours": 4393 } } ] }
            """).RootElement).Errors.Should().ContainSingle().Which.ToString().Should().Be("panels[0].range.hours: Send a whole number of hours, 1 to 4392.");
        var at183 = RecordDatasetTests.Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "panels": [ { "kind": "table", "dataset": { "name": "rolling_figures", "windowDays": 90 },
              "range": { "from": "2026-04-29T12:00:00Z", "to": "2026-10-29T12:00:00Z" } } ] }
            """).RootElement);
        var past183 = RecordDatasetTests.Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "panels": [ { "kind": "table", "dataset": { "name": "rolling_figures" },
              "range": { "from": "2026-04-29T11:00:00Z", "to": "2026-10-29T12:00:00Z" } } ] }
            """).RootElement);
        var statisticsAt91 = RecordDatasetTests.Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "panels": [ { "kind": "stat_tiles", "dataset": { "name": "glucose_statistics" }, "range": { "hours": 2184 } } ] }
            """).RootElement);
        var seriesAt91 = RecordDatasetTests.Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "range": { "hours": 2184 }, "panels": [ { "kind": "chart", "tracks": [ { "layers": [
              { "dataset": { "name": "glucose_series" }, "mark": "line" } ] } ] } ] }
            """).RootElement);

        at183.Errors.Should().BeEmpty();
        past183.Errors.Should().ContainSingle().Which.ToString().Should().StartWith("panels[0].range: Rolling figures covers at most 183 days");
        statisticsAt91.Errors.Should().ContainSingle().Which.ToString().Should().StartWith("panels[0].range: Glucose statistics covers at most 90 days");
        seriesAt91.Errors.Should().ContainSingle().Which.ToString().Should().Contain("covers at most 90 days");
        FlagFacts.MaxDays.Should().Be(90, "a goal judges a figure over at most the 90 days its dataset reads");
        ReportSpecValidatorTests.Registry.All.Where(d => d.Name is not (RollingFiguresParameters.Name or GoalsParameters.Name))
            .Should().OnlyContain(d => d.MaxRange <= TimeSpan.FromDays(90),
                "only a rolling_figures series, and the goals drawn over it, cover more than 90 days");
        ReportSpecValidatorTests.Registry.All.Should().Contain(d => d.Name == RollingFiguresParameters.Name);
    }

    [Fact]
    public async Task A_series_whose_time_runs_out_while_its_span_is_read_stops_before_its_first_window_and_says_so()
    {
        var harness = Arrange();
        var (_, context, _) = harness.Arrange(AllScopes);
        var time = new FakeTimeProvider(Now);
        var runner = new ReportSpecRunner(ReportSpecValidatorTests.Registry, time);
        harness.Carbs.Setup(c => c.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback(() => time.Advance(runner.Timeout))
            .ReturnsAsync([]);
        var validation = RecordDatasetTests.Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "range": { "hours": 4392 }, "panels": [
              { "kind": "table", "dataset": { "name": "rolling_figures", "windowDays": 90, "every": "day" } } ] }
            """).RootElement);
        validation.Errors.Should().BeEmpty();

        var result = await runner.RunAsync(validation.Spec!, context, CancellationToken.None);

        harness.Carbs.Invocations.Should().ContainSingle("the span's carb records are its last read, and the report's time runs out during it");
        result.Panels.Single().Status.Should().Be(ReportPanelStatus.TimedOut, "the series checks the time before each window");
        result.Panels.Single().Summary.Should().Be("Not shown: the report ran out of time before this was read.");
        result.Panels.Single().Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task A_series_of_more_steps_than_the_limit_keeps_the_latest_and_says_so()
    {
        var harness = Arrange();
        var services = Services(harness);

        var output = await new RollingFiguresDataset().RunAsync(
            Request(services, new RollingFiguresParameters { WindowDays = 1, Every = ReportRollingStep.Day }, Now.AddDays(-90), Now),
            CancellationToken.None);

        output.Rows.Should().HaveCount(RollingFiguresDataset.MaxSteps);
        var first = new DateTimeOffset(2026, 8, 31, 11, 0, 0, TimeSpan.Zero);
        output.Rows[0][RollingFiguresDataset.TimeField].Should().Be(first.ToUnixTimeMilliseconds());
        output.CompleteFrom.Should().Be(first.ToUnixTimeMilliseconds());
        output.CutNote.Should().Be("This shows only the last 60 points, from 2026-08-31 12:00 Europe/London.");
        output.Sentence.Should().Be("Each point shows the figures for the day before it.");
        output.Summary.Should().EndWith(output.CutNote);
    }

    [Fact]
    public async Task The_summary_names_an_on_request_figure_only_when_the_read_asks_for_it()
    {
        var harness = Arrange();
        var services = Services(harness);
        var dataset = new RollingFiguresDataset();
        var parameters = new RollingFiguresParameters { WindowDays = 7, Every = ReportRollingStep.Week };

        var plain = await dataset.RunAsync(
            Request(services, parameters, Now.AddDays(-14), Now, fields: [RollingFiguresDataset.TimeField, "timeInRangePercent"]), CancellationToken.None);
        var asked = await dataset.RunAsync(
            Request(services, parameters, Now.AddDays(-14), Now, fields: [RollingFiguresDataset.TimeField, "timeInRangePercent", "gri"]), CancellationToken.None);

        plain.Summary.Should().NotContain("Glycemia Risk Index");
        asked.Summary.Should().Contain("Glycemia Risk Index ");
        asked.Summary.Should().NotContain(" ,").And.NotContain(" .", "a figure with no unit has no space after its value");
    }

    [Fact]
    public async Task Fields_the_reader_lacks_the_scope_for_are_omitted_as_glucose_statistics_omits_them()
    {
        var harness = Arrange();
        var services = Services(harness, Scope.GlucoseRead);

        var output = await new RollingFiguresDataset().RunAsync(
            Request(services, new RollingFiguresParameters(), Now.AddDays(-30), Now, scopes: Scope.GlucoseRead), CancellationToken.None);
        var alone = await new GlucoseStatisticsDataset().RunAsync(new ReportDatasetRequest(
            new GlucoseStatisticsParameters(), ReportPanelKind.StatTiles, Now.AddDays(-14), Now, false, new HashSet<string> { Scope.GlucoseRead },
            services, new ReportReadLog(), Now: Now, Fields: ValueFields), CancellationToken.None);

        output.Omitted.Should().BeEquivalentTo(alone.Omitted.Where(o => ValueFields.Contains(o.Field)));
        output.Omitted.Select(o => o.Field).Should().Contain(["tdd", "basalPercent", "carbsPerDay", "timeInOwnRange", "timeBelowOwnRange", "timeAboveOwnRange"]);
        output.Rows.Should().OnlyContain(r => !r.ContainsKey("tdd") && !r.ContainsKey("timeInOwnRange") && r.ContainsKey("timeInRangePercent"));
        output.Summary.Should().Contain("Fields omitted: ");
        harness.VerifyNoInsulinRead();
        harness.ScheduleReads.Should().Be(0);
    }

    /// <summary><paramref name="inner"/>, with <paramref name="steps"/> as its step count service.</summary>
    private sealed class WithSteps(IServiceProvider inner, IStepCountService steps) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(IStepCountService) ? steps : inner.GetService(serviceType);
    }

    private static IServiceProvider StepServices(RecordDatasetTests.Harness harness, params string[] scopes)
    {
        var steps = new Mock<IStepCountService>();
        steps.Setup(s => s.GetStepCountsByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, string? _, int _, CancellationToken _) =>
                Enumerable.Range(0, HistoryDays)
                    .Select(d => new StepCount { Timestamp = DateTime.SpecifyKind(Now.UtcDateTime.Date.AddDays(-d).AddHours(12), DateTimeKind.Utc), Metric = 1000 + d })
                    .Where(s => s.Timestamp >= from && s.Timestamp < to)
                    .ToList());
        return new WithSteps(Services(harness, scopes), steps.Object);
    }

    [Fact]
    public async Task A_steps_series_gives_steps_per_day_over_each_window_as_the_steps_dataset_does()
    {
        var harness = Arrange();
        string[] scopes = [.. AllScopes, Scope.StepCountRead];
        var services = StepServices(harness, scopes);
        var parameters = new RollingFiguresParameters { Source = ReportRollingSource.Steps, WindowDays = 7 };

        var output = await new RollingFiguresDataset().RunAsync(
            Request(services, parameters, Now.AddDays(-28), Now, scopes: scopes), CancellationToken.None);
        var alone = await new StepsDataset().RunAsync(new ReportDatasetRequest(
            new StepsParameters(), ReportPanelKind.StatTiles, Now.AddDays(-7), Now, false, new HashSet<string>(scopes),
            services, new ReportReadLog(), Now: Now, Zone: London), CancellationToken.None);

        output.Rows.Should().HaveCountGreaterThan(3).And.OnlyContain(r => r[StepsDataset.CoverageField] as double? == 100.0,
            "a step every day is every day of each window, whichever local days the window touches");
        output.Rows[^1]["stepsPerDay"].Should().Be(alone.Rows[0]["stepsPerDay"]).And.NotBeNull();
        output.Rows[^1][StepsDataset.CoverageField].Should().Be(alone.Rows[0][StepsDataset.CoverageField]);
        output.Rows.Should().OnlyContain(r => !r.ContainsKey("timeInRangePercent"));
        new RollingFiguresDataset().DefaultBindings(ReportMark.Line, parameters)!.Y.Should().Equal("stepsPerDay");
    }

    [Fact]
    public async Task A_series_of_a_source_the_reader_lacks_the_scope_for_reads_nothing_and_says_so()
    {
        var harness = Arrange();
        var services = StepServices(harness);

        var output = await new RollingFiguresDataset().RunAsync(
            Request(services, new RollingFiguresParameters { Source = ReportRollingSource.Steps }, Now.AddDays(-28), Now), CancellationToken.None);

        output.Rows.Should().BeEmpty();
        output.Sentence.Should().Be("Not shown: the token does not hold the 'stepcount.read' scope that steps needs.");
    }

    [Fact]
    public async Task A_reader_limited_to_24_hours_gets_no_rows_and_the_panel_says_why()
    {
        var harness = Arrange();
        var (runner, context, _) = harness.ArrangeClamped(Scope.GlucoseRead);

        var result = await runner.RunAsync(RecordDatasetTests.Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "panels": [
              { "kind": "table", "dataset": { "name": "rolling_figures" }, "range": { "hours": 720 } },
              { "kind": "chart", "range": { "hours": 720 }, "tracks": [ { "layers": [ { "dataset": { "name": "rolling_figures" }, "mark": "line" } ] } ] } ] }
            """).RootElement).Spec!, context, CancellationToken.None);

        result.Panels[0].Rows.Should().BeEmpty();
        result.Panels[0].Summary.Should().Contain(RollingFiguresDataset.HistoryLimitedNote);
        result.Panels[0].Sentence.Should().Be(RollingFiguresDataset.HistoryLimitedNote);
        var layer = result.Panels[1].Tracks.Single().Layers.Single();
        layer.Rows.Should().BeEmpty();
        layer.Summary.Should().Contain(RollingFiguresDataset.HistoryLimitedNote);
        harness.GlucoseReads.Should().Be(0);
    }

    [Fact]
    public async Task A_custom_report_draws_time_in_range_each_week_as_a_line()
    {
        var harness = Arrange();
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead);
        var validation = RecordDatasetTests.Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "panels": [ { "kind": "chart", "range": { "hours": 2016 }, "tracks": [ { "layers": [
              { "dataset": { "name": "rolling_figures", "source": "glucose_statistics", "windowDays": 14, "every": "week" },
                "mark": "line", "bindings": { "x": "time", "y": ["timeInRangePercent"] } } ] } ] } ] }
            """).RootElement);

        validation.Errors.Should().BeEmpty();
        var result = await runner.RunAsync(validation.Spec!, context, CancellationToken.None);

        var layer = result.Panels.Single().Tracks.Single().Layers.Single();
        layer.Status.Should().Be(ReportPanelStatus.Ok);
        layer.XKind.Should().Be(ReportXKind.Time);
        layer.Fields.Select(f => f.Name).Should().Equal(RollingFiguresDataset.TimeField, "timeInRangePercent");
        layer.Fields[1].Color.Should().Be(ChartColor.GlucoseInRange);
        layer.Rows.Should().HaveCount(12, "the thirteenth week back is 12:00 in summer time, an hour before the range starts");
        var services = harness.Arrange(Scope.GlucoseRead).Context.Services;
        foreach (var row in layer.Rows)
        {
            var end = DateTimeOffset.FromUnixTimeMilliseconds((long)row[RollingFiguresDataset.TimeField]!);
            row["timeInRangePercent"].Should().Be((await StatisticsAsync(services, end, 14, Scope.GlucoseRead))["timeInRangePercent"]);
        }
        readLog.Datasets.Should().BeEquivalentTo(new[] { "glucose", "target_group" }, "a run measures time in range at the person's target group, which it reads and records");
    }

    [Fact]
    public async Task A_series_of_time_in_range_reads_no_insulin_or_carb_records_for_a_reader_who_may_read_them()
    {
        var harness = Arrange();
        var (runner, context, readLog) = harness.Arrange(AllScopes);
        var validation = RecordDatasetTests.Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "range": { "hours": 2016 }, "panels": [
              { "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "rolling_figures" }, "mark": "line",
                "bindings": { "x": "time", "y": ["timeInRangePercent"] } } ] } ] },
              { "kind": "table", "dataset": { "name": "rolling_figures" }, "bindings": { "columns": ["time", "timeInRangePercent", "cv"] } } ] }
            """).RootElement);
        validation.Errors.Should().BeEmpty();

        var result = await runner.RunAsync(validation.Spec!, context, CancellationToken.None);

        result.Panels[0].Tracks.Single().Layers.Single().Rows.Should().NotBeEmpty();
        result.Panels[1].Rows.Should().NotBeEmpty();
        harness.VerifyNoInsulinRead();
        readLog.Datasets.Should().BeEquivalentTo(new[] { "glucose", "target_group" }, "a run measures time in range at the person's target group, which it reads and records");
        harness.GlucoseReads.Should().Be(2, "the chart and the table share one span read: 98 days, in two spans of at most 90");
    }

    public static TheoryData<string[]> BoundFields => new()
    {
        new[] { "timeInRangePercent" },
        new[] { "tdd" },
        new[] { "carbsPerDay", "timeInOwnRange" },
        new[] { "timeBelowOwnRange", "basalPercent", "cv", GlucoseStatisticsDataset.CoverageField },
    };

    [Theory]
    [MemberData(nameof(BoundFields))]
    public async Task Each_bound_field_is_what_glucose_statistics_gives_over_its_window_whatever_else_is_bound(string[] bound)
    {
        var harness = Arrange();
        var services = Services(harness);
        var parameters = new RollingFiguresParameters { WindowDays = 14, Every = ReportRollingStep.Week };

        var output = await new RollingFiguresDataset().RunAsync(Request(services, parameters, Now.AddDays(-42), Now, fields: bound), CancellationToken.None);
        var carbReads = harness.Carbs.Invocations.Count;

        output.Rows.Should().HaveCountGreaterThan(1);
        foreach (var row in output.Rows)
        {
            var end = DateTimeOffset.FromUnixTimeMilliseconds((long)row[RollingFiguresDataset.TimeField]!);
            var alone = await StatisticsAsync(services, end, 14);
            foreach (var field in bound)
                row[field].Should().NotBeNull().And.Be(alone[field], $"{field} at {end:O}");
        }
        carbReads.Should().Be(bound.Any(GlucoseStatisticsDataset.InsulinFields.Contains) ? 1 : 0,
            "the series reads the records once, and only for an insulin field");
    }

    [Fact]
    public async Task With_therapy_read_every_window_of_a_series_counts_the_schedule_from_one_read_of_it()
    {
        var harness = Arrange();
        harness.WithBasalSchedule(1.0);
        var services = Services(harness);
        var parameters = new RollingFiguresParameters { WindowDays = 14, Every = ReportRollingStep.Week };
        var log = new ReportReadLog();

        var output = await new RollingFiguresDataset().RunAsync(
            Request(services, parameters, Now.AddDays(-42), Now, fields: ["tdd", "basalEstimated"], log: log), CancellationToken.None);

        output.Rows.Should().HaveCountGreaterThan(1);
        output.Rows.Should().OnlyContain(r => r["basalEstimated"] is bool, "every point says whether its basal is exact");
        harness.BasalScheduleReads.Should().Be(1);
        log.Datasets.Should().Contain("profiles");
    }

    [Fact]
    public async Task Without_therapy_read_a_series_reads_no_schedule_and_says_its_basal_is_not_exact()
    {
        var harness = Arrange();
        harness.WithBasalSchedule(1.0);
        var services = Services(harness, Scope.GlucoseRead, Scope.TreatmentsRead);
        var parameters = new RollingFiguresParameters { WindowDays = 14, Every = ReportRollingStep.Week };

        var output = await new RollingFiguresDataset().RunAsync(
            Request(services, parameters, Now.AddDays(-42), Now, fields: ["tdd", "basalEstimated"], scopes: [Scope.GlucoseRead, Scope.TreatmentsRead]),
            CancellationToken.None);

        output.Rows.Should().OnlyContain(r => (bool?)r["basalEstimated"] == true);
        harness.BasalScheduleReads.Should().Be(0);
    }

    [Fact]
    public void A_report_reads_rolling_figures_at_most_twice()
    {
        var validation = RecordDatasetTests.Validator.Validate(JsonDocument.Parse("""
            { "version": 1, "range": { "hours": 720 }, "panels": [
              { "kind": "table", "dataset": { "name": "rolling_figures", "windowDays": 7 } },
              { "kind": "table", "dataset": { "name": "rolling_figures", "windowDays": 14 } },
              { "kind": "table", "dataset": { "name": "rolling_figures", "windowDays": 28 } } ] }
            """).RootElement);

        validation.Errors.Should().ContainSingle().Which.ToString().Should().StartWith(
            "panels: A report reads Rolling figures at most 2 times; this one reads it 3 times.");
    }

    public static TheoryData<string, string, string> Refusals => new()
    {
        { "\"windowDays\": 0", "windowDays", "Send a whole number of days, 1 to 90." },
        { "\"windowDays\": 91", "windowDays", "Send a whole number of days, 1 to 90." },
        { "\"windowDays\": 1.5", "windowDays", "Send a whole number." },
        { "\"every\": \"year\"", "every", "Send one of: day, week, month." },
        { "\"every\": 7", "every", "Send one of: day, week, month." },
        { "\"source\": \"glucose_series\"", "source", "Send one of: glucose_statistics, aid_use, system_events, steps, sleep, meter_glucose, alert_instances, compression_lows, heart_rate, meal_habits, fluid_intake." },
        { "\"source\": 99", "source", "Send one of: glucose_statistics, aid_use, system_events, steps, sleep, meter_glucose, alert_instances, compression_lows, heart_rate, meal_habits, fluid_intake." },
        { "\"steps\": 5", "steps", "Not a known key. Keys here: name, source, windowDays, every." },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Each_wrong_parameter_is_refused_by_name(string parameter, string path, string message)
    {
        var validation = RecordDatasetTests.Validator.Validate(JsonDocument.Parse($$"""
            { "version": 1, "panels": [ { "kind": "table", "dataset": { "name": "rolling_figures", {{parameter}} } } ] }
            """).RootElement);

        validation.Errors.Should().ContainSingle().Which.ToString().Should().Be($"panels[0].dataset.{path}: {message}");
    }

    [Fact]
    public void The_catalogue_lists_it_with_its_parameters_and_the_period_facts_of_its_source()
    {
        var catalogue = ReportCatalogueTests.Catalogue(false, Scope.GlucoseRead);

        var entry = catalogue.Datasets.Single(d => d.Name == RollingFiguresParameters.Name);
        entry.Permitted.Should().BeTrue();
        entry.MaxRangeHours.Should().Be(183 * 24);
        catalogue.MaxRangeHours.Should().Be(183 * 24, "it is the longest range of any dataset");
        catalogue.Workspace.MaxRangeHours.Should().Be(90 * 24, "no signal draws rolling_figures");
        entry.MaxReadsPerReport.Should().Be(2);
        entry.Marks.Select(m => m.Name).Should().Equal("line", "points", "bars");
        entry.PanelKinds.Select(k => k.Name).Should().Equal("table");
        var properties = entry.Parameters.GetProperty("properties");
        properties.GetProperty("source").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).Should().Equal(
            "glucose_statistics", "aid_use", "system_events", "steps", "sleep", "meter_glucose", "alert_instances", "compression_lows", "heart_rate", "meal_habits", "fluid_intake");
        properties.GetProperty("windowDays").GetProperty("minimum").GetDouble().Should().Be(1);
        properties.GetProperty("windowDays").GetProperty("maximum").GetDouble().Should().Be(90);
        properties.GetProperty("windowDays").GetProperty("default").GetInt32().Should().Be(14);
        properties.GetProperty("every").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).Should().Equal("day", "week", "month");
        properties.GetProperty("every").GetProperty("default").GetString().Should().Be("week");

        string[] sources =
        [
            GlucoseStatisticsParameters.Name, AidUseParameters.Name, SystemEventsParameters.Name, StepsParameters.Name, SleepParameters.Name,
            MeterGlucoseParameters.Name, AlertInstancesParameters.Name, CompressionLowsParameters.Name, HeartRateParameters.Name, MealHabitsParameters.Name,
            FluidIntakeParameters.Name,
        ];
        var facts = sources.SelectMany(source => catalogue.FlagFacts.Where(f => f.Dataset == source && f.Kind == "period").Select(f => f.Field.Name));
        entry.Fields.Select(f => f.Name).Should().Equal([RollingFiguresDataset.TimeField, .. facts, GlucoseStatisticsDataset.BasalEstimatedField.Name,
            GlucoseStatisticsDataset.BasalScheduleMissingField.Name]);
        entry.Fields.Single(f => f.Name == "basalEstimated").Scope.Should().Be(Scope.TreatmentsRead);
        entry.Fields.Single(f => f.Name == "tdd").Permitted.Should().BeFalse("the reader lacks treatments.read");
        entry.Fields.Single(f => f.Name == "stepsPerDay").Permitted.Should().BeFalse("the reader lacks stepcount.read");
        entry.Fields.Single(f => f.Name == "timeInOwnRange").Scope.Should().Be(Scope.TherapyRead);
        entry.Fields.Single(f => f.Name == "alertsPerDay").Scope.Should().Be(Scope.AlertsRead);
        entry.Fields.Single(f => f.Name == "meanHeartRate").Scope.Should().Be(Scope.HeartRateRead);
        entry.Fields.Single(f => f.Name == "fluidPerDay").Scope.Should().Be(Scope.FoodRead);
        entry.Fields.Single(f => f.Name == "checksPerDay").Scope.Should().BeNull("meter readings need glucose.read, as glucose statistics do");
        catalogue.FlagFacts.Should().NotContain(f => f.Dataset == RollingFiguresParameters.Name, "a series is not one figure a rule judges");
    }
}
