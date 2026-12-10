using System.Text.Json;
using FluentAssertions;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>A typical day and the day-by-day rows over only the days that had something, or every other day.</summary>
public class DayFilterTests
{
    private static ReportSpec Spec(string json) =>
        RecordDatasetTests.Validator.Validate(JsonDocument.Parse(json).RootElement) is { IsValid: true } v
            ? v.Spec!
            : throw new InvalidOperationException(string.Join("; ", RecordDatasetTests.Validator.Validate(JsonDocument.Parse(json).RootElement).Errors));

    private static IReadOnlyList<ReportSpecError> Errors(string dataset, string days) =>
        RecordDatasetTests.Validator.Validate(JsonDocument.Parse($$"""
            { "version": 1, "panels": [ { "kind": "table", "dataset": { "name": "{{dataset}}", "days": {{days}} } } ] }
            """).RootElement).Errors;

    [Theory]
    [InlineData("""{ "kind": "exercise", "minCarbs": 100 }""", "Only a filter of carbs has carb limits. Remove them, or send kind carbs.")]
    [InlineData("""{ "kind": "carbs" }""", "Send minCarbs, maxCarbs, or both.")]
    [InlineData("""{ "kind": "carbs", "minCarbs": 2500 }""", "Send grams from 0 to 2000.")]
    [InlineData("""{ "kind": "carbs", "minCarbs": 200, "maxCarbs": 100 }""", "Send a lowest that is not above the highest.")]
    public void A_day_filter_out_of_its_limits_names_them(string days, string message)
    {
        foreach (var dataset in new[] { "daily_profile", "daily_summary" })
            Errors(dataset, days).Should().ContainSingle().Which.Message.Should().Be(message);
    }

    [Theory]
    [InlineData("""{ "kind": "exercise" }""", "days with exercise")]
    [InlineData("""{ "kind": "exercise", "others": true }""", "days without exercise")]
    [InlineData("""{ "kind": "lowOvernight" }""", "days with a low between 00:00 and 06:00")]
    [InlineData("""{ "kind": "carbs", "minCarbs": 150 }""", "days with 150 g of carbs or more")]
    [InlineData("""{ "kind": "carbs", "minCarbs": 150, "others": true }""", "days with less than 150 g of carbs")]
    [InlineData("""{ "kind": "carbs", "minCarbs": 100, "maxCarbs": 200, "others": true }""", "days with less than 100 or more than 200 g of carbs")]
    public void The_days_kept_are_named_in_words(string days, string words)
    {
        Errors("daily_profile", days).Should().BeEmpty();
        JsonSerializer.Deserialize<ReportDayFilter>(days, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Words().Should().Be(words);
    }

    [Fact]
    public void The_summary_line_counts_the_days_and_those_in_neither_group()
    {
        var filter = new ReportDayFilter { Kind = ReportDayKind.Exercise };

        filter.Summary(new DaySelection([new DateOnly(2026, 10, 2)], 1, 12, 1))
            .Should().Be("Only days with exercise: 1 of 14 days. 1 day starts before the history this token reads, so it is in neither group.");
    }

    [Fact]
    public async Task A_typical_day_of_only_the_days_with_exercise_reads_them_and_names_its_fields_by_them()
    {
        var harness = new RecordDatasetTests.Harness();
        DayCondition? asked = null;
        harness.Loop.Setup(l => l.GetDailyProfileForDaysAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<DayCondition>(), It.IsAny<CancellationToken>()))
            .Callback((LoopAnalysisFilter _, TimeZoneInfo _, DayCondition days, CancellationToken _) => asked = days)
            .ReturnsAsync(new DailyProfileResponse
            {
                Primary = new DailyProfileRange
                {
                    Slots = [new DailyProfileSlot { MinuteOfDay = 0, Glucose = new LoopAnalysisAggregate { P10 = 80, P25 = 100, P50 = 130, P75 = 160, P90 = 200, N = 12 } }],
                    Summary = new DailyProfileSummary { DaysWithData = 4 },
                    DaySelection = new DaySelection([new DateOnly(2026, 10, 3), new DateOnly(2026, 10, 9), new DateOnly(2026, 10, 15), new DateOnly(2026, 10, 21)], 4, 10, 0),
                },
            });
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [ { "kind": "chart", "tracks": [ { "layers": [
              { "id": "ex", "dataset": { "name": "daily_profile", "days": { "kind": "exercise" } }, "mark": "band" } ] } ] } ] }
            """), context, CancellationToken.None);

        asked!.Kind.Should().Be(DayConditionKind.Exercise);
        var layer = result.Panels[0].Tracks![0].Layers[0];
        layer.Summary.Should().StartWith("Only days with exercise: 4 of 14 days.");
        layer.Fields.Single(f => f.Name == "glucoseP50").Label.Should().Be("Glucose median, days with exercise");
    }

    [Fact]
    public async Task A_day_filter_on_exercise_without_treatments_shows_nothing_rather_than_every_day()
    {
        var harness = new RecordDatasetTests.Harness();
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [ { "kind": "table", "dataset": { "name": "daily_summary", "days": { "kind": "exercise" } } } ] }
            """), context, CancellationToken.None);

        result.Panels[0].Rows.Should().BeEmpty();
        result.Panels[0].Summary.Should().Be("Daily summary: not shown. Keeping only days with exercise needs the treatments.read scope, which this token does not hold.");
        harness.Loop.VerifyNoOtherCalls();
    }

    private static readonly DateTimeOffset ActivityDay = new(RecordDatasetTests.Now.AddDays(-3).Date, TimeSpan.Zero);
    private static readonly DateTimeOffset OtherDay = ActivityDay.AddDays(-3);

    private static StateSpan Span(StateSpanCategory category, string state, Dictionary<string, object>? metadata = null, DateTimeOffset? day = null) => new()
    {
        Category = category,
        State = state,
        StartTimestamp = (day ?? ActivityDay).AddHours(10).UtcDateTime,
        EndTimestamp = (day ?? ActivityDay).AddHours(11).UtcDateTime,
        Metadata = metadata,
    };

    private static StateSpan ActivityTarget() => Span(
        StateSpanCategory.TemporaryTarget, nameof(TemporaryTargetState.Active),
        new() { ["reason"] = "Activity", ["targetTop"] = 140.0, ["targetBottom"] = 140.0 });

    private static StateSpan PlainOverride() => Span(
        StateSpanCategory.Override, nameof(OverrideState.Custom), new() { ["name"] = "Basal Cut", ["multiplier"] = 0.7 });

    private static StateSpan KeywordOverride() => Span(
        StateSpanCategory.Override, nameof(OverrideState.Custom), new() { ["name"] = "Running", ["multiplier"] = 0.7 });

    private static async Task<(IReadOnlyList<string> Dates, ReportReadLog Log)> ExerciseDaysAsync(
        StateSpan[] spans, params AdjustmentIdentity[] marked) =>
        await ExerciseDaysAsync(spans, ExerciseMarks.Of(marked, []));

    private static async Task<(IReadOnlyList<string> Dates, ReportReadLog Log)> ExerciseDaysAsync(
        StateSpan[] spans, ExerciseMarks marks)
    {
        var harness = new RecordDatasetTests.Harness();
        var byCategory = spans.GroupBy(span => span.Category).ToDictionary(g => g.Key, g => g.ToList());
        harness.StateSpans.Setup(s => s.GetByCategories(It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(byCategory);
        harness.Marks.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(marks);
        var (runner, context, log) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [ { "kind": "table", "dataset": { "name": "daily_summary", "days": { "kind": "exercise" } } } ] }
            """), context, CancellationToken.None);

        return ([.. result.Panels[0].Rows.Select(r => (string)r["date"]!)], log);
    }

    private static async Task<int> RecordsReadWithoutADayFilterAsync()
    {
        var harness = new RecordDatasetTests.Harness();
        var (runner, context, log) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);
        await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [ { "kind": "table", "dataset": { "name": "daily_summary" } } ] }
            """), context, CancellationToken.None);
        return log.RecordCount;
    }

    public static TheoryData<AdjustmentKind, string> MarkedAdjustments => new()
    {
        { AdjustmentKind.TemporaryTarget, "Activity" },
        { AdjustmentKind.Override, "Basal Cut" },
    };

    [Theory]
    [MemberData(nameof(MarkedAdjustments))]
    public async Task A_day_with_only_a_marked_adjustment_is_an_exercise_day_as_in_loop_analysis(AdjustmentKind kind, string name)
    {
        var adjustment = kind == AdjustmentKind.TemporaryTarget ? ActivityTarget() : PlainOverride();
        var elsewhere = Span(StateSpanCategory.Exercise, "Running", day: OtherDay);

        var (dates, log) = await ExerciseDaysAsync([adjustment, elsewhere], AdjustmentIdentity.Create(kind, name, null, null, null));

        dates.Should().Equal(OtherDay.ToString("yyyy-MM-dd"), ActivityDay.ToString("yyyy-MM-dd"));
        log.Datasets.Should().Contain(["state_spans", "exercise_marks"]);
        (log.RecordCount - await RecordsReadWithoutADayFilterAsync()).Should().Be(3, "two spans in two categories and one mark");
    }

    [Fact]
    public async Task An_adjustment_nobody_marked_is_not_an_exercise_day()
    {
        var (dates, _) = await ExerciseDaysAsync([ActivityTarget(), PlainOverride()]);

        dates.Should().BeEmpty();
    }

    [Fact]
    public async Task A_day_with_an_override_named_like_exercise_is_an_exercise_day_with_nothing_marked()
    {
        var (dates, _) = await ExerciseDaysAsync([KeywordOverride()]);

        dates.Should().Equal(ActivityDay.ToString("yyyy-MM-dd"));
    }

    [Fact]
    public async Task A_keyword_override_the_tenant_opted_out_is_not_an_exercise_day()
    {
        var (dates, log) = await ExerciseDaysAsync(
            [KeywordOverride()], ExerciseMarks.Of([], [AdjustmentIdentity.Create(AdjustmentKind.Override, "Running", null, null, null)]));

        dates.Should().BeEmpty();
        log.Datasets.Should().Contain("exercise_marks");
    }

    [Fact]
    public async Task A_day_with_an_exercise_span_is_an_exercise_day_whatever_is_marked()
    {
        var (dates, _) = await ExerciseDaysAsync([Span(StateSpanCategory.Exercise, "Running")]);

        dates.Should().Equal(ActivityDay.ToString("yyyy-MM-dd"));
    }

    [Theory]
    [InlineData("""{ "kind": "carbs", "minCarbs": 1500 }""", "treatments")]
    [InlineData("""{ "kind": "low" }""", "glucose")]
    [InlineData("""{ "kind": "low" }""", "data_exclusions")]
    public async Task A_daily_summary_audits_what_decided_its_days_even_when_it_keeps_none(string days, string category)
    {
        var harness = new RecordDatasetTests.Harness();
        var (runner, context, log) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        await runner.RunAsync(Spec($$"""
            { "version": 1, "range": { "hours": 336 }, "panels": [ { "kind": "table", "dataset": { "name": "daily_summary", "days": {{days}} } } ] }
            """), context, CancellationToken.None);

        log.Datasets.Should().Contain(category);
    }

    [Fact]
    public async Task The_day_by_day_rows_of_days_with_a_low_and_of_every_other_day_add_up_to_every_day()
    {
        async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> Rows(string days)
        {
            var harness = new RecordDatasetTests.Harness();
            var (runner, context, _) = harness.Arrange(Scope.GlucoseRead);
            var result = await runner.RunAsync(Spec($$"""
                { "version": 1, "range": { "hours": 168 }, "panels": [ { "kind": "table", "dataset": { "name": "daily_summary" {{days}} } } ] }
                """), context, CancellationToken.None);
            return result.Panels[0].Rows;
        }

        var every = await Rows("");
        var low = await Rows(""", "days": { "kind": "low" }""");
        var others = await Rows(""", "days": { "kind": "low", "others": true }""");

        (low.Count + others.Count).Should().Be(every.Count - 1, "today is only partly in the range, so it is in neither group");
        low.Select(r => r["date"]).Should().NotIntersectWith(others.Select(r => r["date"]));
        low.Should().BeEmpty("the harness's glucose is under 70 mg/dL for 10 minutes at a time, and a low needs 15");
        others.Should().HaveCount(every.Count - 1);
    }

    private static DailyProfileResponse ProfileOf(DaySelection selection) => new()
    {
        Primary = new DailyProfileRange
        {
            Slots = [new DailyProfileSlot { MinuteOfDay = 0 }],
            Summary = new DailyProfileSummary(),
            DaySelection = selection,
        },
    };

    [Theory]
    [InlineData("""{ "kind": "exercise" }""", "state_spans")]
    [InlineData("""{ "kind": "exercise" }""", "exercise_marks")]
    [InlineData("""{ "kind": "carbs", "minCarbs": 400 }""", "treatments")]
    [InlineData("""{ "kind": "low" }""", "glucose")]
    [InlineData("""{ "kind": "low" }""", "data_exclusions")]
    public async Task A_typical_day_audits_what_decided_its_days_even_when_it_keeps_none(string days, string category)
    {
        var harness = new RecordDatasetTests.Harness();
        harness.Loop.Setup(l => l.GetDailyProfileForDaysAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<DayCondition>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProfileOf(new DaySelection([], 0, 14, 0)));
        var (runner, context, log) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        await runner.RunAsync(Spec($$"""
            { "version": 1, "range": { "hours": 336 }, "panels": [ { "kind": "chart", "tracks": [ { "layers": [
              { "dataset": { "name": "daily_profile", "days": {{days}} }, "mark": "band" } ] } ] } ] }
            """), context, CancellationToken.None);

        log.Datasets.Should().Contain(category);
    }

    [Fact]
    public void A_typical_day_of_only_some_days_has_no_link_to_the_page_of_every_day()
    {
        var panel = new ReportPanelSpec { Id = "p", Kind = ReportPanelKind.Table, Dataset = new DailyProfileParameters { Days = new ReportDayFilter { Kind = ReportDayKind.Low } } };
        var result = new ReportPanelResult { Id = "p", Kind = ReportPanelKind.Table, Status = ReportPanelStatus.Ok, Summary = "", Window = new ReportWindow(0, 86_400_000) };

        ReportLinks.For("https://x", panel, result, "UTC").Should().BeNull();
        ReportLinks.For("https://x", panel with { Dataset = new DailyProfileParameters() }, result, "UTC").Should().NotBeNull();
    }

    [Fact]
    public void The_summary_line_counts_the_days_only_partly_in_the_range()
    {
        new ReportDayFilter { Kind = ReportDayKind.Low }.Summary(new DaySelection([new DateOnly(2026, 10, 2)], 1, 12, 0, 1))
            .Should().Be("Only days with a low: 1 of 14 days. 1 day is only partly in the range, so it is in neither group.");
    }

    [Fact]
    public async Task The_day_rows_read_illness_days_off_the_illness_spans()
    {
        var ill = RecordDatasetTests.Now.AddDays(-3).AddHours(-9);
        var harness = new RecordDatasetTests.Harness();
        harness.WithGlucose(_ => 120);
        harness.StateSpans.Setup(s => s.GetByCategories(It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<StateSpanCategory, List<StateSpan>>
            {
                [StateSpanCategory.Illness] =
                    [new StateSpan { Category = StateSpanCategory.Illness, StartTimestamp = ill.UtcDateTime, EndTimestamp = ill.AddHours(2).UtcDateTime }],
            });
        var (runner, context, _) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead);

        var result = await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 168 }, "panels": [ { "kind": "table", "dataset": { "name": "daily_summary", "days": { "kind": "illness" } } } ] }
            """), context, CancellationToken.None);

        result.Panels[0].Rows.Should().ContainSingle();
    }
}
