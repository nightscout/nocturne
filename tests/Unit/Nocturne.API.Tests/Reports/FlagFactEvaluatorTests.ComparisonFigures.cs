using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Reports;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// Rules on the comparison report's figures that <c>glucose_statistics</c> serves: each is judged on the figure a
/// figures panel that names it shows.
/// </summary>
public partial class FlagFactEvaluatorTests
{
    private static readonly IReadOnlySet<string> Treatments =
        new HashSet<string> { Scope.GlucoseRead, Scope.ReportsRead, Scope.TreatmentsRead };

    /// <summary>The figures a custom report's figures panel naming <paramref name="columns"/> gives for <paramref name="person"/> over the last 14 days.</summary>
    private static async Task<IReadOnlyDictionary<string, object?>> StatisticsAsync(Harness harness, GlucoseReadTenant person, params string[] columns)
    {
        var spec = harness.Validator.Validate(JsonDocument.Parse($$"""
            { "version": 1, "panels": [ { "kind": "stat_tiles", "range": { "hours": 336 }, "dataset": { "name": "glucose_statistics" },
              "bindings": { "columns": {{JsonSerializer.Serialize(columns)}} } } ] }
            """).RootElement).Spec!;
        await using var scope = TenantOverviewService.OpenTenantScope(harness.Request, person.Tenant, historyClamped: false, "test");
        var report = await new ReportSpecRunner(ReportSpecValidatorTests.Registry, harness.Time).RunAsync(
            spec, new ReportRunContext(false, person.AllowedScopes, scope.ServiceProvider, new ReportReadLog()), CancellationToken.None);
        return report.Panels.Single().Rows.Single();
    }

    [Fact]
    public async Task A_rule_on_a_comparison_glucose_figure_is_judged_on_the_panels_figure_with_its_window_and_coverage()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(15)));
        var median = harness.Condition("glucose_statistics", "median", 14, FlagComparison.Above, 100, "mg/dL");
        var lowMinutes = harness.Condition("glucose_statistics", "lowMinutesPerDay", 14, FlagComparison.Above, 0, "min");
        var gri = harness.Condition("glucose_statistics", "gri", 14, FlagComparison.Below, 0, null);

        var judged = await harness.JudgeAsync(person, median, lowMinutes, gri);
        harness.GlucoseReads.Should().Be(1, "the three figures come from one read of one range");
        var row = await StatisticsAsync(harness, person, "median", "lowMinutesPerDay", "gri");

        (judged[0].Outcome, judged[0].Value).Should().Be((FlagOutcome.Matched, (double?)row["median"]));
        judged[0].Value.Should().BeGreaterThan(100);
        judged[0].Window.Should().Be(new ReportWindow(Start.AddDays(-14).ToUnixTimeMilliseconds(), Start.ToUnixTimeMilliseconds()));
        judged[0].Coverage.Should().BeGreaterThan(DataSufficiencyAssessment.MinimumCompleteness);
        (judged[1].Outcome, judged[1].Value).Should().Be((FlagOutcome.Matched, (double?)row["lowMinutesPerDay"]));
        (judged[2].Outcome, judged[2].Value).Should().Be((FlagOutcome.NotMatched, (double?)row["gri"]));
        judged[2].Value.Should().NotBeNull();
    }

    [Fact]
    public async Task A_comparison_glucose_figure_states_too_little_data_and_days_with_data_is_judged_without_a_coverage()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(2)));

        var judged = await harness.JudgeAsync(person,
            harness.Condition("glucose_statistics", "median", 14, FlagComparison.Above, 100, "mg/dL"),
            harness.Condition("glucose_statistics", "daysWithData", 14, FlagComparison.Below, 7, null));

        (judged[0].Outcome, judged[0].Matches).Should().Be((FlagOutcome.TooLittleData, true));
        judged[0].Coverage.Should().BeLessThan(DataSufficiencyAssessment.MinimumCompleteness);
        (judged[1].Outcome, judged[1].Matches, judged[1].Coverage).Should().Be((FlagOutcome.Matched, true, (double?)null));
        judged[1].Value.Should().BeInRange(2, 3);
    }

    [Fact]
    public async Task A_rule_on_a_comparison_insulin_figure_is_judged_with_treatments_read_and_cannot_be_checked_without_it()
    {
        var harness = new Harness();
        var data = new Person(Pattern, TimeSpan.FromDays(15));
        var with = harness.Follow(data, Treatments);
        var without = harness.Follow(data);
        var boluses = harness.Condition("glucose_statistics", "bolusesPerDay", 14, FlagComparison.Below, 3, null);

        var judged = (await harness.JudgeAsync(with, boluses)).Single();
        var denied = await harness.JudgeAsync(without, boluses, TimeBelow(harness));
        var row = await StatisticsAsync(harness, with, "bolusesPerDay");

        (judged.Outcome, judged.Value, judged.Coverage).Should().Be((FlagOutcome.Matched, (double?)row["bolusesPerDay"], (double?)null));
        judged.Value.Should().NotBeNull("one manual bolus is in the range");
        (denied[0].Outcome, denied[0].Uncheckable, denied[0].MissingScope)
            .Should().Be((FlagOutcome.CannotBeChecked, FlagUncheckable.MissingScope, Scope.TreatmentsRead));
        denied[1].Outcome.Should().Be(FlagOutcome.Matched);
    }
}
