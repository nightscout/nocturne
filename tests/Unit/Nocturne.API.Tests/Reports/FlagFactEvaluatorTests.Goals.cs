using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Goals;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// Goals judged by <see cref="GoalJudge"/> on the evaluator's harness: they agree with the flag fact evaluator for one
/// fact, days and value, state too little data as its own outcome, give the change from the period before, read nothing
/// for a reader who cannot check the fact, and the daily job records a goal reached once.
/// </summary>
public partial class FlagFactEvaluatorTests
{
    private static Goal GoalOn(
        string field, GoalComparison comparison, double value, int days = 14, GoalState state = GoalState.Active,
        IReadOnlyList<GoalEvent>? events = null) =>
        new(Guid.NewGuid(), "glucose_statistics", field, days, comparison, value, null, state, null, Guid.NewGuid(), null,
            null, null, Start.UtcDateTime.AddDays(-30), events ?? []);

    private static GoalJudge JudgeOf(Harness harness) =>
        new(new GoalCatalogue(ReportSpecValidatorTests.Registry, harness.Validator));

    private static async Task<IReadOnlyList<GoalJudging>> JudgeGoalsAsync(
        Harness harness, GlucoseReadTenant person, GoalReader reader, params Goal[] goals)
    {
        await using var scope = TenantOverviewService.OpenTenantScope(harness.Request, person.Tenant, historyClamped: false, "test");
        return await JudgeOf(harness).JudgeAsync(goals, reader, scope.ServiceProvider, harness.Time.GetUtcNow(), CancellationToken.None);
    }

    [Theory]
    [InlineData("timeBelow", GoalComparison.AtMost, 4.0)]
    [InlineData("timeBelow", GoalComparison.AtLeast, 4.0)]
    [InlineData("cv", GoalComparison.AtMost, 36.0)]
    [InlineData("timeInRangePercent", GoalComparison.AtLeast, 70.0)]
    public async Task A_goal_is_judged_as_the_flag_fact_evaluator_judges_its_fact_days_and_value(
        string field, GoalComparison comparison, double value)
    {
        var engine = comparison == GoalComparison.AtLeast ? FlagComparison.AtLeast : FlagComparison.AtMost;
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var flag = (await harness.JudgeAsync(person, harness.Condition("glucose_statistics", field, 14, engine, value, "%"))).Single();

        var goal = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), GoalOn(field, comparison, value))).Single();

        goal.Uncheckable.Should().BeNull();
        goal.Judgement!.Outcome.Should().Be(flag.Outcome);
        goal.Judgement.Matches.Should().Be(flag.Matches);
        goal.Judgement.Value.Should().Be(flag.Value);
        goal.Judgement.Coverage.Should().Be(flag.Coverage);
        goal.Judgement.Window.Should().Be(flag.Window);
    }

    [Fact]
    public async Task Too_little_data_is_its_own_outcome_and_still_says_whether_the_data_there_is_meets_the_goal()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(3)));
        var goal = GoalOn("timeBelow", GoalComparison.AtLeast, 1);

        var judging = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), goal)).Single();
        var progress = GoalViews.ProgressOf(goal, judging)!;

        progress.Outcome.Should().Be(GoalOutcome.TooLittleData);
        progress.Met.Should().BeTrue();
        progress.Coverage.Should().BeLessThan(70);
    }

    [Fact]
    public async Task Progress_gives_the_distance_to_the_goal_and_the_change_from_the_same_days_before()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(i => i < 14 * 288 ? 100 : 60, TimeSpan.FromDays(30)));
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);

        var judging = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), goal)).Single();
        var progress = GoalViews.ProgressOf(goal, judging)!;

        progress.Outcome.Should().Be(GoalOutcome.Met);
        progress.Value.Should().Be(0);
        progress.Distance.Should().Be(-4);
        progress.PreviousValue.Should().BeGreaterThan(90);
        progress.Change.Should().Be(progress.Value - progress.PreviousValue);
        progress.Period.To.Should().Be(Start);
        progress.Period.From.Should().Be(Start.AddDays(-14));
        progress.PreviousPeriod.To.Should().Be(Start.AddDays(-14));
        progress.PreviousPeriod.From.Should().Be(Start.AddDays(-28));
    }

    [Fact]
    public async Task Goals_on_one_fact_read_share_its_two_reads()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));

        await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false),
            GoalOn("timeBelow", GoalComparison.AtMost, 4), GoalOn("timeAbove", GoalComparison.AtMost, 25), GoalOn("cv", GoalComparison.AtMost, 36));

        harness.GlucoseReads.Should().Be(2, "the period and the period before, once each for every goal over the same days");
    }

    [Fact]
    public async Task A_reader_limited_to_24_hours_gets_no_progress_and_the_reason_and_nothing_is_read()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var reached = new GoalEvent(GoalEventKind.Reached, null, null, Start.UtcDateTime.AddDays(-2));
        var set = new GoalEvent(GoalEventKind.Set, Guid.NewGuid(), "Owner", Start.UtcDateTime.AddDays(-20));
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4, events: [set, reached]);

        var judging = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, true), goal)).Single();
        var view = GoalViews.Of(goal, judging, new Dictionary<Guid, Goal> { [goal.Id] = goal });

        harness.GlucoseReads.Should().Be(0);
        view.Progress.Should().BeNull();
        view.Uncheckable.Should().Be(GoalUncheckableReason.HistoryLimited);
        view.ReachedAt.Should().BeNull();
        view.Record.Should().ContainSingle().Which.Kind.Should().Be(GoalEventKind.Set);
        view.Steps.Should().ContainSingle().Which.ReachedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_reader_without_the_facts_scope_gets_no_progress_and_the_scope_they_lack()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));

        var judging = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false),
            GoalOn("timeBelowOwnRange", GoalComparison.AtMost, 4))).Single();

        judging.Uncheckable.Should().Be(GoalUncheckableReason.MissingScope);
        judging.MissingScope.Should().Be(Scope.TherapyRead);
        harness.GlucoseReads.Should().Be(0);
    }

    [Fact]
    public async Task A_reader_who_can_check_the_fact_sees_when_it_was_reached_newest_record_first()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var owner = Guid.NewGuid();
        var reachedAt = Start.UtcDateTime.AddDays(-2);
        var previous = GoalOn("timeBelow", GoalComparison.AtMost, 6, state: GoalState.Reached,
            events: [new GoalEvent(GoalEventKind.Reached, null, null, reachedAt.AddDays(-10))]);
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4,
            events: [new GoalEvent(GoalEventKind.Set, owner, "Owner", Start.UtcDateTime.AddDays(-20)), new GoalEvent(GoalEventKind.Reached, null, null, reachedAt)])
            with { PreviousGoalId = previous.Id, ProposedBy = owner, AgreedBy = owner };

        var judging = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), goal)).Single();
        var view = GoalViews.Of(goal, judging, new Dictionary<Guid, Goal> { [goal.Id] = goal, [previous.Id] = previous });

        view.ReachedAt.Should().Be(reachedAt);
        view.Record.Select(r => r.Kind).Should().Equal(GoalEventKind.Reached, GoalEventKind.Set);
        view.ProposedBy.Should().Be(new GoalPerson(owner, "Owner"));
        view.Steps.Select(s => s.GoalId).Should().Equal(previous.Id, goal.Id);
        view.Steps[0].ReachedAt.Should().Be(reachedAt.AddDays(-10));
        view.Unit.Should().Be("%");
    }

    [Fact]
    public async Task An_ended_goal_is_not_read()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));

        var judging = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false),
            GoalOn("timeBelow", GoalComparison.AtMost, 4, state: GoalState.Retired))).Single();

        judging.Should().Match<GoalJudging>(j => j.Judgement == null && j.Uncheckable == null && j.Condition != null);
        harness.GlucoseReads.Should().Be(0);
    }

    [Fact]
    public async Task A_goal_whose_fact_is_gone_is_uncheckable_without_a_read()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));

        var judging = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false),
            GoalOn("noSuchFact", GoalComparison.AtMost, 4))).Single();

        judging.Uncheckable.Should().Be(GoalUncheckableReason.UnknownFact);
        GoalViews.Of(GoalOn("noSuchFact", GoalComparison.AtMost, 4), judging, new Dictionary<Guid, Goal>()).Unit.Should().BeNull();
    }

    // ---- the daily job ----

    private static async Task<JobOutcome> RunJobAsync(Harness harness, GlucoseReadTenant person, IGoalRepository goals)
    {
        await using var scope = TenantOverviewService.OpenTenantScope(harness.Request, person.Tenant, historyClamped: false, "test");
        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(IGoalRepository))).Returns(goals);
        services.Setup(s => s.GetService(It.Is<Type>(t => t != typeof(IGoalRepository))))
            .Returns((Type type) => scope.ServiceProvider.GetService(type));
        var job = new GoalJudgingJob(JudgeOf(harness));
        return await job.RunAsync(new JobRun(null, null, 0, services.Object, harness.Time.GetUtcNow()), CancellationToken.None);
    }

    [Fact]
    public async Task The_daily_job_records_a_met_goal_reached_and_comes_due_a_day_later()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var met = GoalOn("timeBelow", GoalComparison.AtMost, 50);
        var missed = GoalOn("cv", GoalComparison.AtMost, 1);
        var proposed = GoalOn("timeAbove", GoalComparison.AtMost, 100, state: GoalState.Proposed);
        var goals = new Mock<IGoalRepository>();
        goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([met, missed, proposed]);

        var outcome = await RunJobAsync(harness, person, goals.Object);

        goals.Verify(g => g.RecordReachedAsync(met.Id, Start.UtcDateTime, It.IsAny<CancellationToken>()), Times.Once);
        goals.Verify(g => g.RecordReachedAsync(It.Is<Guid>(id => id != met.Id), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
        outcome.Should().Be(JobOutcome.Resume(null, Start + GoalJudgingJob.Interval));
    }

    [Fact]
    public async Task The_daily_job_does_not_read_a_goal_already_reached_and_never_counts_too_little_data()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(2)));
        var reached = GoalOn("timeBelow", GoalComparison.AtMost, 50,
            events: [new GoalEvent(GoalEventKind.Reached, null, null, Start.UtcDateTime.AddDays(-1))]);
        var thin = GoalOn("timeAbove", GoalComparison.AtMost, 100);
        var goals = new Mock<IGoalRepository>();
        goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([reached, thin]);

        await RunJobAsync(harness, person, goals.Object);

        goals.Verify(g => g.RecordReachedAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task The_daily_job_reads_nothing_for_a_site_with_no_open_goal()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var goals = new Mock<IGoalRepository>();
        goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        await RunJobAsync(harness, person, goals.Object);

        harness.GlucoseReads.Should().Be(0);
        new GoalJudgingJob(JudgeOf(harness)).Should().Match<GoalJudgingJob>(j =>
            j.Name == GoalJudgingJob.JobName && j.Enrolment == JobEnrolment.PerTenant && j.SkipsInactiveTenants && j.Spread == GoalJudgingJob.Interval);
    }
}
