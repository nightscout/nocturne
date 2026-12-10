using System.Text.Json;
using Nocturne.API.Reports;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// A Loop Analysis run loads its masks (<see cref="LoopAnalysisService.MaskCategories"/> and the marked
/// exercise adjustments) and the APS and pump snapshots whatever its page, so every Loop Analysis dataset
/// records them in the read log.
/// </summary>
public class LoopAnalysisMaskReadTests
{
    private static readonly string[] ServiceReads =
    [
        ReportReadCategory.StateSpans,
        ReportReadCategory.Treatments,
        ReportReadCategory.DataExclusions,
        ReportReadCategory.PumpModes,
        ReportReadCategory.ExerciseMarks,
        ReportReadCategory.DeviceStatus,
    ];

    private const string Meals = """ "cohorts": [ { "anchor": "Meal" } ] """;

    public static TheoryData<string> LoopAnalysisPanels => new()
    {
        """{ "kind": "table", "dataset": { "name": "daily_profile" } }""",
        $$"""{ "kind": "table", "dataset": { "name": "event_response", {{Meals}} } }""",
        $$"""{ "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "event_outcomes", {{Meals}} }, "mark": "points" } ] } ] }""",
        $$"""{ "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "event_outcome_spread", {{Meals}} }, "mark": "bars" } ] } ] }""",
        $$"""{ "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "event_occurrence", {{Meals}} }, "mark": "bars" } ] } ] }""",
        """{ "kind": "table", "dataset": { "name": "settings_evidence" } }""",
    };

    private static RecordDatasetTests.Harness Harness()
    {
        var harness = new RecordDatasetTests.Harness();
        harness.Loop.Setup(l => l.GetDailyProfileAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DailyProfileResponse());
        harness.Loop.Setup(l => l.GetEventResponseAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<EventResponseDefinition>(), It.IsAny<TimeZoneInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EventResponseReport());
        harness.Loop.Setup(l => l.GetSettingsEvidenceAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SettingsEvidenceReport { Primary = new SettingsEvidenceRange() });
        return harness;
    }

    private static ReportSpec Spec(string panel, string range = """{ "hours": 336 }""")
    {
        var validation = RecordDatasetTests.Validator.Validate(JsonDocument.Parse($$"""
            { "version": 1, "range": {{range}}, "panels": [ {{panel}} ] }
            """).RootElement);
        validation.Errors.Should().BeEmpty();
        return validation.Spec!;
    }

    [Theory]
    [MemberData(nameof(LoopAnalysisPanels))]
    public async Task A_Loop_Analysis_run_records_every_mask_and_the_device_status_it_loaded(string panel)
    {
        var (runner, context, log) = Harness().Arrange(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead, Scope.FoodRead);

        await runner.RunAsync(Spec(panel), context, CancellationToken.None);

        log.Datasets.Should().Contain(ServiceReads);
    }

    [Theory]
    [MemberData(nameof(LoopAnalysisPanels))]
    public async Task A_Loop_Analysis_run_that_never_reached_the_service_records_nothing_it_loaded(string panel)
    {
        var harness = Harness();
        harness.Therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);
        var (runner, context, log) = harness.Arrange(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead, Scope.FoodRead);

        await runner.RunAsync(Spec(panel), context, CancellationToken.None);

        log.Datasets.Should().NotContain(ServiceReads);
    }

    [Theory]
    [MemberData(nameof(LoopAnalysisPanels))]
    public async Task A_history_clamped_run_over_a_range_that_ended_before_the_window_records_nothing_it_loaded(string panel)
    {
        var (runner, context, log) = Harness().ArrangeClamped(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead, Scope.FoodRead);
        var range = $$"""{ "from": "{{RecordDatasetTests.Now.AddDays(-10):O}}", "to": "{{RecordDatasetTests.Now.AddDays(-5):O}}" }""";

        await runner.RunAsync(Spec(panel, range), context, CancellationToken.None);

        log.Datasets.Should().NotContain(ServiceReads);
    }

    [Fact]
    public void Every_state_span_category_has_a_read_category()
    {
        foreach (var category in Enum.GetValues<StateSpanCategory>())
            ReportReadCategory.Of(category).Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Every_mask_category_the_service_loads_is_audited_under_the_category_that_names_it()
    {
        LoopAnalysisService.MaskCategories.Select(ReportReadCategory.Of).Should()
            .Contain([ReportReadCategory.StateSpans, ReportReadCategory.DataExclusions, ReportReadCategory.PumpModes, ReportReadCategory.Treatments]);
    }
}
