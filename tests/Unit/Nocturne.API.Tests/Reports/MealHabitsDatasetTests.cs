using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Services;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;
using Xunit;
using static Nocturne.API.Tests.Reports.RecordDatasetTests;

namespace Nocturne.API.Tests.Reports;

/// <summary>The meal habits dataset: the year in review's meal facts as period facts over any range.</summary>
public class MealHabitsDatasetTests
{
    /// <summary>
    /// A meal at noon on each of the 12 days before <see cref="RecordDatasetTests.Now"/>, day k days back. Glucose rises from
    /// 110 mg/dL by 50, or by 100 on days 1 and 2. Days 1 to 8 have a bolus 15 minutes before the carbs, days 9 and 10 one
    /// at the meal. Days 1 to 6 have 1,500 steps 20 minutes after the meal, days 7 to 10 have 200, days 11 and 12 none.
    /// </summary>
    private sealed class Year
    {
        public readonly Harness Harness = new();
        public readonly Mock<IStepCountService> Steps = new();

        private static DateTimeOffset Noon(int k) => Now.AddDays(-k);

        public Year()
        {
            Harness.WithGlucose(at =>
            {
                var noon = new DateTimeOffset(at.UtcDateTime.Date.AddHours(12), TimeSpan.Zero);
                var minutes = (at - noon).TotalMinutes;
                var rise = (Now.UtcDateTime.Date - at.UtcDateTime.Date).Days is 1 or 2 ? 100 : 50;
                return minutes is < 0 or > 120 ? 110 : 110 + rise * (60 - Math.Abs(minutes - 60)) / 60;
            });
            Harness.WithCarbs([.. Enumerable.Range(1, 12).Select(k => (Noon(k), 40.0))]);
            Harness.WithBoluses(
            [
                .. Enumerable.Range(1, 8).Select(k => (Noon(k).AddMinutes(-15), 4.0)),
                .. Enumerable.Range(9, 2).Select(k => (Noon(k), 4.0)),
            ]);
            Steps.Setup(s => s.GetStepCountsByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, 0, It.IsAny<CancellationToken>()))
                .ReturnsAsync([.. Enumerable.Range(1, 10).Select(k => new StepCount { Timestamp = Noon(k).AddMinutes(20).UtcDateTime, Metric = k <= 6 ? 1500 : 200 })]);
        }

        public async Task<(ReportDatasetOutput Output, ReportReadLog Log)> RunAsync(params string[] scopes) => await RunAsync(false, scopes);

        public async Task<(ReportDatasetOutput Output, ReportReadLog Log)> RunAsync(bool useMmol, string[] scopes, TimeZoneInfo? zone = null)
        {
            var time = new FixedTime(Now);
            var statistics = new StatisticsService(time);
            var services = new ServiceCollection()
                .AddSingleton(Harness.Glucose.Object)
                .AddSingleton(Steps.Object)
                .AddSingleton(new InsulinDeliveryReader(Harness.Boluses.Object, Harness.Carbs.Object, Harness.Temps.Object, Harness.Injections.Object,
                    MockStateSpans.Empty().Object, Mock.Of<IPumpSnapshotRepository>(), MockBasalSegments.None().Object, ExtendedBolusSchedules.Of(MockBasalSegments.None().Object), statistics, new CategoryReadContext(), time))
                .BuildServiceProvider();
            var log = new ReportReadLog();
            var request = new ReportDatasetRequest(new MealHabitsParameters(), ReportPanelKind.StatTiles, Now.AddDays(-14), Now, useMmol,
                scopes.ToHashSet(), services, log, Zone: zone ?? TimeZoneInfo.Utc);
            return (await new MealHabitsDataset().RunAsync(request, CancellationToken.None), log);
        }
    }

    [Fact]
    public async Task The_row_holds_the_steady_pre_bolused_and_walked_shares_of_the_meals()
    {
        var (output, log) = await new Year().RunAsync(Scope.TreatmentsRead, Scope.GlucoseRead, Scope.StepCountRead);

        var row = output.Rows.Should().ContainSingle().Subject;
        row["meals"].Should().Be(12.0);
        row[MealHabitsDataset.CoverageField].Should().Be(85.7, "12 days with meals in 14");
        row[MealHabitsDataset.SteadyField].Should().Be(83.3, "10 of 12 meals stayed under 180 mg/dL");
        row[MealHabitsDataset.PreBolusField].Should().Be(80.0, "8 of the 10 meals with a bolus had it 15 minutes ahead");
        row[MealHabitsDataset.LeadField].Should().Be(15.0);
        row[MealHabitsDataset.WalkField].Should().Be(60.0, "6 of the 10 meals on a day with steps were followed by 1,000 or more");
        output.Omitted.Should().BeEmpty();
        output.Facts.Select(f => (f.Label, f.Value)).Should().Equal(
            ("Steady meals", "83.3"), ("Pre-bolused meals", "80"), ("Meals with a walk after", "60"));
        output.Summary.Should().Contain("Pre-bolused meals: 80% of the meals with a bolus, typically 15 minutes before.");
        log.Datasets.Should().BeEquivalentTo(["glucose", "treatments", "step_counts"]);
    }

    [Fact]
    public async Task Days_with_only_a_total_at_midnight_give_no_walk_answer()
    {
        var year = new Year();
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var today = new DateTimeOffset(Now.Date, TimeSpan.FromHours(1));
        year.Harness.WithCarbs([.. Enumerable.Range(0, 3).Select(k => (today.AddDays(-k).AddMinutes(-30), 40.0))]);
        year.Steps.Setup(s => s.GetStepCountsByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. Enumerable.Range(0, 4).Select(k => new StepCount { Timestamp = today.AddDays(-k).UtcDateTime, Metric = 9_000 })]);

        var (output, _) = await year.RunAsync(false, [Scope.TreatmentsRead, Scope.GlucoseRead, Scope.StepCountRead], berlin);

        output.Rows.Single()["meals"].Should().Be(3.0);
        output.Rows.Single()[MealHabitsDataset.WalkField].Should().BeNull();
    }

    [Fact]
    public async Task The_steady_range_in_the_summary_is_written_in_the_tenants_unit()
    {
        var scopes = new[] { Scope.TreatmentsRead, Scope.GlucoseRead, Scope.StepCountRead };

        var (mgdl, _) = await new Year().RunAsync(false, scopes);
        var (mmol, _) = await new Year().RunAsync(true, scopes);

        mgdl.Summary.Should().Contain("stayed from 70 to 180 mg/dL for 3 hours.");
        mmol.Summary.Should().Contain("stayed from 3.9 to 10.0 mmol/L for 3 hours.");
    }

    [Fact]
    public async Task A_share_whose_records_the_reader_may_not_read_is_left_out_and_not_read()
    {
        var year = new Year();

        var (output, log) = await year.RunAsync(Scope.TreatmentsRead);

        var row = output.Rows.Single();
        (row[MealHabitsDataset.SteadyField], row[MealHabitsDataset.WalkField]).Should().Be(((object?)null, (object?)null));
        row[MealHabitsDataset.PreBolusField].Should().Be(80.0);
        output.Omitted.Select(o => (o.Field, o.Scope)).Should().Equal(
            (MealHabitsDataset.SteadyField, Scope.GlucoseRead), (MealHabitsDataset.WalkField, Scope.StepCountRead));
        log.Datasets.Should().Equal("treatments");
        year.Steps.VerifyNoOtherCalls();
    }

    [Fact]
    public void The_shares_are_period_facts_judged_against_the_days_with_meals()
    {
        var facts = FlagFacts.Of(new MealHabitsDataset()).ToDictionary(f => f.Name);

        facts.Keys.Should().BeEquivalentTo(
            [MealHabitsDataset.CoverageField, MealHabitsDataset.SteadyField, MealHabitsDataset.PreBolusField, MealHabitsDataset.WalkField]);
        foreach (var share in new[] { MealHabitsDataset.SteadyField, MealHabitsDataset.PreBolusField, MealHabitsDataset.WalkField })
            facts[share].FlagFact.Should().Be(new ReportFlagFact(ReportFlagFactKind.Period, ReportRangeFamily.None, MealHabitsDataset.CoverageField));
        facts[MealHabitsDataset.CoverageField].FlagFact.Should().Be(ReportFlagFact.Period);
        facts[MealHabitsDataset.SteadyField].Scope.Should().Be(Scope.GlucoseRead);
        facts[MealHabitsDataset.WalkField].Scope.Should().Be(Scope.StepCountRead);
        facts[MealHabitsDataset.PreBolusField].Scope.Should().BeNull("the dataset's own treatments.read covers the boluses and carbs");
    }

    [Fact]
    public async Task A_range_without_meals_has_no_shares()
    {
        var year = new Year();
        year.Harness.WithCarbs();

        var (output, _) = await year.RunAsync(Scope.TreatmentsRead, Scope.GlucoseRead, Scope.StepCountRead);

        var row = output.Rows.Single();
        row["meals"].Should().Be(0.0);
        new[] { MealHabitsDataset.CoverageField, MealHabitsDataset.SteadyField, MealHabitsDataset.PreBolusField, MealHabitsDataset.WalkField }
            .Select(f => row[f]).Should().OnlyContain(v => v == null);
        output.Sentence.Should().Be("No meals in this period.");
    }
}
