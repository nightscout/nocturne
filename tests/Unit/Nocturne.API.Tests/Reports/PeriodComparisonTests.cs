using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Xunit;
using static Nocturne.API.Tests.Reports.RecordDatasetTests;
using static Nocturne.API.Tests.Reports.ReportSpecs;

namespace Nocturne.API.Tests.Reports;

public class PeriodComparisonTests
{
    private static readonly DateOnly Today = new(2026, 10, 29);

    private static PeriodComparisonParameters Parameters(string json) =>
        Assert.IsType<PeriodComparisonParameters>(Spec($$"""
            { "version": 1, "panels": [ { "dataset": { "name": "period_comparison", {{json}} }, "kind": "comparison" } ] }
            """).Panels[0].Dataset);

    [Theory]
    [InlineData("last7-prior7", "Prior 7 days", "2026-10-16", "2026-10-22", "Last 7 days", "2026-10-23", "2026-10-29")]
    [InlineData("last14-prior14", "Prior 14 days", "2026-10-02", "2026-10-15", "Last 14 days", "2026-10-16", "2026-10-29")]
    [InlineData("last30-prior30", "Prior 30 days", "2026-08-31", "2026-09-29", "Last 30 days", "2026-09-30", "2026-10-29")]
    [InlineData("thisMonth-lastMonth", "Last month", "2026-09-01", "2026-09-30", "This month", "2026-10-01", "2026-10-29")]
    public void A_preset_names_the_periods_the_web_report_names(
        string preset, string aLabel, string aFrom, string aTo, string bLabel, string bFrom, string bTo)
    {
        var (a, b) = PeriodComparisonDataset.Periods(Parameters($"\"preset\": \"{preset}\""), Today);

        (a.Label, a.From.ToString("yyyy-MM-dd"), a.To.ToString("yyyy-MM-dd")).Should().Be((aLabel, aFrom, aTo));
        (b.Label, b.From.ToString("yyyy-MM-dd"), b.To.ToString("yyyy-MM-dd")).Should().Be((bLabel, bFrom, bTo));
    }

    [Fact]
    public void Two_dates_each_name_their_own_periods_and_nothing_names_the_default()
    {
        var (a, b) = PeriodComparisonDataset.Periods(
            Parameters("\"a\": { \"from\": \"2026-08-01\", \"to\": \"2026-08-31\" }, \"b\": { \"from\": \"2026-10-01\", \"to\": \"2026-10-28\" }"), Today);
        (a.Label, a.From, a.To, a.Days).Should().Be(("Period A", new DateOnly(2026, 8, 1), new DateOnly(2026, 8, 31), 31));
        (b.Label, b.From, b.To).Should().Be(("Period B", new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 28)));

        var (defaultA, defaultB) = PeriodComparisonDataset.Periods(Parameters("\"preset\": null"), Today);
        (defaultA.Label, defaultB.Label).Should().Be(("Prior 14 days", "Last 14 days"));
    }

    [Fact]
    public void A_period_may_carry_its_own_name_and_a_blank_one_keeps_the_default()
    {
        var (a, b) = PeriodComparisonDataset.Periods(Parameters(
            "\"a\": { \"from\": \"2026-08-01\", \"to\": \"2026-08-31\", \"label\": \" Before the new pump \" }, "
            + "\"b\": { \"from\": \"2026-10-01\", \"to\": \"2026-10-28\", \"label\": \" \" }"), Today);

        (a.Label, b.Label).Should().Be(("Before the new pump", "Period B"));
    }

    [Fact]
    public void A_period_name_longer_than_a_title_is_an_error_naming_it()
    {
        var label = new string('x', ReportSpec.MaxTitleLength + 1);
        var validation = Validator.Validate(JsonDocument.Parse($$"""
            { "version": 1, "panels": [ { "kind": "comparison", "dataset": { "name": "period_comparison",
              "a": { "from": "2026-10-01", "to": "2026-10-07", "label": "{{label}}" }, "b": { "from": "2026-10-08", "to": "2026-10-14" } } } ] }
            """).RootElement);

        validation.IsValid.Should().BeFalse();
        validation.Errors.Should().Contain(e => e.Path.StartsWith("panels[0].dataset.a", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\"preset\": \"last7-prior7\", \"a\": { \"from\": \"2026-10-01\", \"to\": \"2026-10-07\" }", "panels[0].dataset.preset")]
    [InlineData("\"a\": { \"from\": \"2026-10-01\", \"to\": \"2026-10-07\" }", "panels[0].dataset.b")]
    [InlineData("\"a\": { \"from\": \"2026-10-07\", \"to\": \"2026-10-01\" }, \"b\": { \"from\": \"2026-10-08\", \"to\": \"2026-10-09\" }", "panels[0].dataset.a.to")]
    [InlineData("\"a\": { \"from\": \"2026-01-01\", \"to\": \"2026-06-01\" }, \"b\": { \"from\": \"2026-10-08\", \"to\": \"2026-10-09\" }", "panels[0].dataset.a")]
    [InlineData("\"preset\": \"lastYear\"", "panels[0].dataset.preset")]
    [InlineData("\"a\": { \"from\": \"2026-10-32\", \"to\": \"2026-10-01\" }, \"b\": { \"from\": \"2026-10-08\", \"to\": \"2026-10-09\" }", "panels[0].dataset.a.from")]
    [InlineData("\"a\": { \"from\": \"2026-10-01\" }, \"b\": { \"from\": \"2026-10-08\", \"to\": \"2026-10-09\" }", "panels[0].dataset.a")]
    public void Malformed_periods_are_errors_naming_where(string json, string path)
    {
        var validation = Validator.Validate(JsonDocument.Parse($$"""
            { "version": 1, "panels": [ { "dataset": { "name": "period_comparison", {{json}} }, "kind": "comparison" } ] }
            """).RootElement);

        validation.IsValid.Should().BeFalse();
        validation.Errors.Should().Contain(e => e.Path == path);
        validation.Errors.Should().OnlyContain(e => !e.Message.Contains("System.") && !e.Message.Contains("Nocturne."));
    }

    private static PeriodComparisonCalculator.PeriodFigures Side(
        double target,
        double mean,
        double? cv,
        InsulinDeliveryStatistics? insulin = null,
        int count = 2016,
        double veryLow = 1,
        double gmi = 6.9,
        double? ownRange = null) => new(
        new ReportAnalysisResult
        {
            Analysis = new ExtendedGlucoseAnalytics
            {
                BasicStats = new BasicGlucoseStats { Count = count, Mean = mean, Median = mean - 5 },
                TimeInRange = new TimeInRangeMetrics
                {
                    Percentages = new TimeInRangePercentages { VeryLow = veryLow, Low = 3, Target = target, High = 96 - target - 5, VeryHigh = 5 },
                },
                GlycemicVariability = cv is { } c ? new GlycemicVariability { CoefficientOfVariation = c, StandardDeviation = mean * c / 100 } : null,
                GMI = new GlucoseManagementIndicator { Value = gmi },
            },
            PersonalRange = ownRange is { } own ? new PersonalRangeTimeInRange { InRangePercent = own } : null,
        },
        insulin ?? new InsulinDeliveryStatistics());

    /// <summary>The dataset's rows over the calculator's comparison of two periods, by figure key.</summary>
    private static Dictionary<string, IReadOnlyDictionary<string, object?>> Rows(
        PeriodComparisonCalculator.PeriodFigures a, PeriodComparisonCalculator.PeriodFigures b, bool treatments, bool useMmol = false) =>
        PeriodComparisonDataset.Rows(PeriodComparisonCalculator.Build(a, b, useMmol ? GlucoseUnit.Mmol : GlucoseUnit.MgDl), treatments, new(), new())
            .ToDictionary(r => (string)r["metric"]!);

    [Fact]
    public void A_figure_that_one_period_cannot_give_is_neither_better_nor_worse()
    {
        var a = Side(60, 160, 38);
        a.Analysis.Analysis.GlycemicVariability!.MeanAmplitudeGlycemicExcursions = 80;

        var rows = Rows(a, Side(70, 150, 34), treatments: false);

        rows["mage"].Should().Contain(new Dictionary<string, object?>
        {
            ["a"] = 80.0,
            ["b"] = null,
            ["delta"] = null,
            ["direction"] = null,
            ["verdict"] = null,
        });
    }

    [Fact]
    public void Each_figure_is_a_row_with_both_values_the_change_and_a_verdict_only_where_one_way_is_better()
    {
        var rows = Rows(Side(60, 160, 38), Side(70, 150, 34), treatments: false);

        rows["inRange"].Should().Contain(new Dictionary<string, object?>
        {
            ["group"] = "Time in each range",
            ["a"] = 60.0,
            ["b"] = 70.0,
            ["delta"] = 10.0,
            ["changePercent"] = 16.7,
            ["unit"] = "%",
            ["verdict"] = "better",
            ["color"] = ChartColor.GlucoseInRange,
        });
        rows["high"]["verdict"].Should().Be("better", "less time high is better");
        rows["cv"]["verdict"].Should().Be("better");
        rows["gmi"]["verdict"].Should().BeNull("nothing changed");
        rows["mean"]["verdict"].Should().BeNull("neither a lower nor a higher mean is better in itself");
        rows["mean"]["delta"].Should().Be(-10.0);
        rows["mean"]["unit"].Should().Be("mg/dL");
        rows.Keys.Should().NotContain(["insulinPerDay", "basalPerDay", "basalPercent", "bolusesPerDay", "carbsPerDay", "icr", "inOwnRange"]);
        rows.Values.Where(r => r["color"] is not null).Select(r => r["metric"]).Should().Equal("veryLow", "low", "inRange", "high", "veryHigh");
    }

    [Fact]
    public void A_median_that_is_a_stand_in_carries_its_word_and_no_change()
    {
        var a = Side(60, 160, 38);
        a.Analysis.Analysis.BasicStats.Percentiles.OutsideSensorRange = new GlucosePercentileSides { P50 = SensorRangeSide.Above };

        var rows = Rows(a, Side(70, 150, 34), treatments: false);

        rows["median"]["aSensorRange"].Should().Be("HIGH");
        rows["median"]["bSensorRange"].Should().BeNull();
        rows["median"]["delta"].Should().BeNull();
        rows["median"]["changePercent"].Should().BeNull();
        rows["mean"]["aSensorRange"].Should().BeNull();
        rows["mean"]["delta"].Should().Be(-10.0);
    }

    [Fact]
    public void Every_number_of_a_row_is_the_calculators()
    {
        var insulin = new InsulinDeliveryStatistics { InsulinEventCount = 30, Tdd = 42.04, IcRatio = 9.876, CarbCount = 12, CarbsPerDay = 180.4 };
        var a = Side(60, 160.4, 38, insulin, veryLow: 0, gmi: 6.84, ownRange: 55.4);
        var b = Side(70, 150.6, 34, insulin, veryLow: 2, gmi: 6.91, ownRange: 61.2);
        var comparison = PeriodComparisonCalculator.Build(a, b, GlucoseUnit.MgDl);

        var rows = PeriodComparisonDataset.Rows(comparison, treatments: true, new(), new());

        var figures = PeriodComparisonDataset.Figures.ToDictionary(f => f.Key, f => f.Metric);
        foreach (var row in rows)
        {
            var metric = comparison.Metrics.Single(m => m.Metric == figures[(string)row["metric"]!]);
            (row["a"], row["b"], row["delta"]).Should().Be(((object?)metric.ValueA, (object?)metric.ValueB, (object?)metric.Delta), (string)row["metric"]!);
        }
        rows.Should().HaveCount(comparison.Metrics.Count, "each figure the calculator compares has one row");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_figure_that_counts_basal_says_whether_the_basal_of_either_period_is_not_exact(bool basalEstimated)
    {
        var insulin = new InsulinDeliveryStatistics { InsulinEventCount = 30, Tdd = 42.04, TotalBasalPerDay = 20, BasalPercent = 48, IcRatio = 9.876, CarbCount = 12, CarbsPerDay = 180.4 };
        var comparison = PeriodComparisonCalculator.Build(Side(60, 160.4, 38, insulin), Side(70, 150.6, 34, insulin), GlucoseUnit.MgDl);

        var rows = PeriodComparisonDataset.Rows(comparison, treatments: true,
            new() { BasalScheduleMissingHours = 2.5 }, new() { IsBasalEstimated = basalEstimated, BasalScheduleMissingHours = 7 }).ToDictionary(r => (string)r["metric"]!);

        rows["insulinPerDay"]["basalEstimated"].Should().Be(basalEstimated);
        rows["basalPerDay"]["basalEstimated"].Should().Be(basalEstimated);
        rows["basalPercent"]["basalEstimated"].Should().Be(basalEstimated);
        rows["icr"]["basalEstimated"].Should().BeNull("the carb ratio counts no basal");
        foreach (var basal in new[] { "insulinPerDay", "basalPerDay", "basalPercent" })
            (rows[basal]["basalScheduleMissingHoursA"], rows[basal]["basalScheduleMissingHoursB"]).Should().Be((2.5, 7.0));
        rows["icr"]["basalScheduleMissingHoursA"].Should().BeNull();
        rows["inRange"]["basalEstimated"].Should().BeNull();
    }

    [Fact]
    public void A_figure_is_in_the_glucose_unit_exactly_where_the_calculator_converts_it()
    {
        foreach (var figure in PeriodComparisonDataset.Figures)
            (figure.Unit == PeriodComparisonDataset.GlucoseUnitToken).Should().Be(PeriodComparisonCalculator.IsGlucose(figure.Metric), figure.Key);
    }

    [Fact]
    public void The_change_is_taken_on_the_unrounded_values_at_the_calculators_precision()
    {
        var insulin = new InsulinDeliveryStatistics { InsulinEventCount = 30, Tdd = 42.04, IcRatio = 9.876 };
        var rows = Rows(Side(60, 160.4, 38, insulin, gmi: 6.84), Side(70, 150.6, 34, insulin, gmi: 6.91), treatments: true);

        (rows["mean"]["a"], rows["mean"]["b"], rows["mean"]["delta"]).Should().Be(((object?)160.0, (object?)151.0, (object?)-10.0),
            "160.4 to 150.6 is a fall of 9.8, which is 10 at the figure's rounding, not the 9 between the rounded values");
        (rows["gmi"]["a"], rows["gmi"]["b"], rows["gmi"]["delta"]).Should().Be(((object?)6.8, (object?)6.9, (object?)0.07),
            "GMI is shown to one decimal and its change to two");
        rows["gmi"]["verdict"].Should().Be("worse");
        rows["icr"]["a"].Should().Be(9.88, "the carb ratio is shown to two decimals");
    }

    [Fact]
    public void A_figure_that_starts_at_zero_has_a_change_and_no_percent_change()
    {
        var rows = Rows(Side(60, 160, 38, veryLow: 0), Side(70, 150, 34, veryLow: 2), treatments: false);

        rows["veryLow"].Should().Contain(new Dictionary<string, object?>
        {
            ["a"] = 0.0,
            ["b"] = 2.0,
            ["delta"] = 2.0,
            ["changePercent"] = null,
            ["direction"] = "up",
            ["verdict"] = "worse",
        });
    }

    [Fact]
    public void The_own_range_figure_is_a_row_of_the_ranges_group_without_a_band_colour()
    {
        var rows = Rows(Side(60, 160, 38, ownRange: 55.4), Side(70, 150, 34, ownRange: 61.2), treatments: false);

        rows["inOwnRange"].Should().Contain(new Dictionary<string, object?>
        {
            ["group"] = "Time in each range",
            ["label"] = "In own range",
            ["a"] = 55.4,
            ["b"] = 61.2,
            ["delta"] = 5.8,
            ["unit"] = "%",
            ["verdict"] = "better",
            ["color"] = null,
        });
    }

    [Fact]
    public void Glucose_figures_are_in_the_display_unit_and_a_side_without_readings_has_only_its_insulin_figures()
    {
        var insulin = new InsulinDeliveryStatistics { InsulinEventCount = 30, Tdd = 42.04 };
        var rows = Rows(Side(60, 180, 38, insulin, count: 0), Side(70, 180, 34, insulin), treatments: true, useMmol: true);

        rows["mean"]["b"].Should().Be(10.0);
        rows["mean"]["unit"].Should().Be("mmol/L");
        rows["mean"]["a"].Should().BeNull();
        rows["mean"]["delta"].Should().BeNull();
        rows["mean"]["verdict"].Should().BeNull();
        rows["insulinPerDay"]["a"].Should().Be(42.0, "insulin figures are read from insulin records, not readings");
        rows["insulinPerDay"]["b"].Should().Be(42.0);
    }

    [Fact]
    public void Insulin_rows_need_treatments_and_count_only_a_period_with_insulin_records()
    {
        var insulin = new InsulinDeliveryStatistics { InsulinEventCount = 30, Tdd = 42.04, TotalBasalPerDay = 20, BasalPercent = 47.6, CarbCount = 0 };
        var rows = Rows(Side(60, 160, 38, insulin), Side(70, 150, 34), treatments: true);

        rows["insulinPerDay"]["a"].Should().Be(42.0);
        rows["insulinPerDay"]["b"].Should().BeNull("no insulin record was read in period B");
        rows["insulinPerDay"]["verdict"].Should().BeNull();
        rows["carbsPerDay"]["a"].Should().BeNull("a period with no carb entries has nothing to average");
    }

    [Fact]
    public async Task Without_treatments_read_no_insulin_record_is_read_and_the_summary_says_so()
    {
        var harness = new Harness();
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "period_comparison", "preset": "last7-prior7" }, "kind": "comparison" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        harness.VerifyNoInsulinRead();
        panel.Status.Should().Be(ReportPanelStatus.Ok);
        panel.Rows.Select(r => r["metric"]).Should().NotContain("insulinPerDay");
        panel.Summary.Should().Contain("Insulin and carb figures are not shown: they need the treatments.read scope, which this token does not hold.");
        panel.Summary.Should().StartWith(
            "Period comparison: A is Prior 7 days, 2026-10-16 to 2026-10-22 (7 days); B is Last 7 days, 2026-10-23 to 2026-10-29 (7 days), in the tenant's local days.");
        panel.Fields.Single(f => f.Name == "a").Label.Should().Be("Prior 7 days");
        panel.Fields.Single(f => f.Name == "b").Label.Should().Be("Last 7 days");
        panel.Context.Should().Be("Prior 7 days: 2026-10-16 to 2026-10-22. Last 7 days: 2026-10-23 to 2026-10-29. Local days.");
        panel.Window.Should().Be(new ReportWindow(
            new DateTimeOffset(2026, 10, 16, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            new DateTimeOffset(2026, 10, 30, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()));
        readLog.Datasets.Should().BeEquivalentTo(new[] { "glucose", "target_group" }, "a run measures time in range at the person's target group, which it reads and records");
        panel.LinkQuery!.Select(p => $"{p.Key}={p.Value}").Should().Equal("preset=last7-prior7");
    }

    [Fact]
    public async Task With_treatments_read_the_insulin_rows_are_read_for_each_period()
    {
        var harness = new Harness();
        harness.WithBoluses((Now.AddDays(-2), 4), (Now.AddDays(-9), 5));
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "period_comparison", "preset": "last7-prior7" }, "kind": "comparison" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Rows.Select(r => r["metric"]).Should().Contain("insulinPerDay");
        panel.Summary.Should().NotContain("not shown");
        readLog.Datasets.Should().BeEquivalentTo(new[] { "glucose", "treatments", "target_group" }, "a run measures time in range at the person's target group, which it reads and records");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task The_basal_rows_say_the_basal_is_not_exact_unless_the_schedule_was_counted(bool therapy, bool expected)
    {
        var harness = new Harness();
        harness.WithBoluses((Now.AddDays(-2), 4), (Now.AddDays(-9), 5));
        harness.WithBasalSchedule(1.0);
        string[] scopes = therapy ? [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead] : [Scope.GlucoseRead, Scope.TreatmentsRead];

        var rows = await RunRowsAsync(harness, scopes);

        rows["basalPerDay"]["basalEstimated"].Should().Be(expected);
        rows["insulinPerDay"]["basalEstimated"].Should().Be(expected);
        rows["basalPercent"]["basalEstimated"].Should().Be(expected);
        rows["icr"]["basalEstimated"].Should().BeNull();
        harness.BasalScheduleReads.Should().Be(therapy ? 2 : 0, "each period's range is read once");
    }

    private static async Task<Dictionary<string, IReadOnlyDictionary<string, object?>>> RunRowsAsync(Harness harness, string[] scopes, bool useMmol = false)
    {
        var services = harness.Arrange(scopes).Context.Services;
        var request = new ReportDatasetRequest(
            new PeriodComparisonParameters { Preset = ReportComparisonPreset.Last7Prior7 }, ReportPanelKind.Comparison,
            Now.AddDays(-14), Now, useMmol, new HashSet<string>(scopes), services, new ReportReadLog(), Now: Now, Zone: TimeZoneInfo.Utc);

        return (await new PeriodComparisonDataset().RunAsync(request, CancellationToken.None)).Rows
            .ToDictionary(r => (string)r["metric"]!);
    }

    [Fact]
    public async Task A_basal_row_says_the_basal_is_not_exact_when_either_period_is_not()
    {
        var harness = new Harness();
        harness.WithBoluses((Now.AddDays(-2), 4), (Now.AddDays(-9), 5));
        harness.Injections.Setup(i => i.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, CancellationToken _) =>
                from <= Now.AddDays(-2).UtcDateTime && Now.AddDays(-2).UtcDateTime <= to
                    ? [new BasalInjection { Timestamp = Now.AddDays(-2).UtcDateTime, Units = 20 }]
                    : []);

        var rows = await RunRowsAsync(harness, [Scope.GlucoseRead, Scope.TreatmentsRead]);

        rows["basalPerDay"]["basalEstimated"].Should().Be(true, "period A has no injection and no schedule is read; B's injections give its basal");
    }

    [Theory]
    [InlineData(false, "mg/dL")]
    [InlineData(true, "mmol/L")]
    public async Task The_rows_are_in_the_requests_glucose_unit(bool useMmol, string unit)
    {
        var harness = new Harness();

        var rows = await RunRowsAsync(harness, [Scope.GlucoseRead], useMmol);

        rows["mean"]["unit"].Should().Be(unit);
    }

    [Fact]
    public void The_figures_that_count_basal_are_the_insulin_total_basal_and_basal_share()
    {
        PeriodComparisonDataset.Figures.Where(f => f.Basal)
            .Select(f => (f.Key, f.Group, f.Label, f.Unit, f.Description))
            .Should().Equal(
                ("insulinPerDay", "Insulin and carbs", "Total insulin per day", "U", null),
                ("basalPerDay", "Insulin and carbs", "Basal per day", "U", "Basal insulin over the range, per day."),
                ("basalPercent", "Insulin and carbs", "Basal share of insulin", "%", null));
    }

    [Fact]
    public async Task With_therapy_read_the_own_range_row_is_read_for_each_period_and_recorded()
    {
        var harness = new Harness();
        harness.WithTargetRange(("00:00", 80, 160));
        var (runner, context, readLog) = harness.Arrange(Scope.GlucoseRead, Scope.TherapyRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "period_comparison", "preset": "last7-prior7" }, "kind": "comparison" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        var own = panel.Rows.Single(r => (string?)r["metric"] == "inOwnRange");
        own["a"].Should().BeOfType<double>();
        own["b"].Should().BeOfType<double>();
        own["label"].Should().Be("In own range");
        harness.VerifyNoInsulinRead();
        readLog.Datasets.Should().BeEquivalentTo(new[] { "glucose", "profiles", "target_group" }, "a run measures time in range at the person's target group, which it reads and records");
    }

    [Fact]
    public async Task Without_therapy_read_no_target_range_is_read_and_there_is_no_own_range_row()
    {
        var harness = new Harness();
        harness.WithTargetRange(("00:00", 80, 160));
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "period_comparison", "preset": "last7-prior7" }, "kind": "comparison" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Rows.Select(r => r["metric"]).Should().NotContain("inOwnRange");
        harness.ScheduleReads.Should().Be(0);
    }

    [Fact]
    public async Task A_clamped_caller_gets_no_comparison_and_the_reason()
    {
        var (runner, context, _) = new Harness().ArrangeClamped(Scope.GlucoseRead);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "panels": [ { "dataset": { "name": "period_comparison" }, "kind": "comparison" } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Rows.Should().BeEmpty();
        panel.Summary.Should().Contain("Not compared: this token reads only the last 24 hours");
        panel.Periods.Should().BeEmpty("no figure covers either period");
    }
}
