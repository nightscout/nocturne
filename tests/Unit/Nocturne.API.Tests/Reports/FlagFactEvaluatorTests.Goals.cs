using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Reports.Goals;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.Identity;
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

    /// <summary>The control for <see cref="Harness.RequestGlucoseReads"/>: a read on the marked call path is counted.</summary>
    [Fact]
    public async Task A_read_on_the_requests_own_call_path_counts_as_the_requests()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));

        await JudgeAsRequestAsync();

        harness.RequestGlucoseReads.Should().Be(2).And.Be(harness.GlucoseReads);

        async Task JudgeAsRequestAsync()
        {
            harness.CountReadsAsRequest();
            await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), GoalOn("timeBelow", GoalComparison.AtMost, 4));
        }
    }

    [Theory]
    [InlineData(GoalState.Active, 1, true)]
    [InlineData(GoalState.Active, 0, false)]
    [InlineData(GoalState.Active, -1, false)]
    [InlineData(GoalState.Proposed, 30, false)]
    [InlineData(GoalState.Reached, 30, false)]
    [InlineData(GoalState.Retired, 30, false)]
    [InlineData(GoalState.Declined, 30, false)]
    public void A_goal_is_overdue_from_the_day_after_its_due_date_and_only_while_it_is_in_force(GoalState state, int daysPast, bool overdue)
    {
        var today = new DateOnly(2026, 11, 30);
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4, state: state) with { DueOn = today.AddDays(-daysPast) };
        var judging = new GoalJudging(null, null, null, null, null);

        GoalViews.Of(goal, judging, new Dictionary<Guid, Goal> { [goal.Id] = goal }, today).Overdue.Should().Be(overdue);
    }

    [Fact]
    public void A_goal_with_no_due_date_is_never_overdue_and_no_goal_is_without_the_persons_date()
    {
        var today = new DateOnly(2026, 11, 30);
        var open = GoalOn("timeBelow", GoalComparison.AtMost, 4);
        var past = open with { DueOn = today.AddDays(-30) };
        var judging = new GoalJudging(null, null, null, null, null);
        var all = new Dictionary<Guid, Goal> { [open.Id] = open, [past.Id] = past };

        GoalViews.Of(open, judging, all, today).Overdue.Should().BeFalse();
        GoalViews.Of(past, judging, all).Overdue.Should().BeFalse();
    }

    [Theory]
    [InlineData("Pacific/Auckland", "2026-11-30T11:30:00Z", "2026-12-01")]
    [InlineData("America/Los_Angeles", "2026-11-30T07:30:00Z", "2026-11-29")]
    [InlineData(null, "2026-11-30T23:30:00Z", "2026-11-30")]
    public async Task The_persons_date_is_today_in_the_sites_time_zone_and_in_UTC_for_a_site_with_none(string? zone, string now, string today)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var tz = zone is null ? null : TimeZoneInfo.FindSystemTimeZoneById(zone);

        var date = await GoalJudge.TodayAsync(services, DateTimeOffset.Parse(now, CultureInfo.InvariantCulture), CancellationToken.None, tz);

        date.Should().Be(DateOnly.Parse(today, CultureInfo.InvariantCulture));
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

    [Theory]
    [InlineData("mean", FlagFactGlucose.Level)]
    [InlineData("timeInRangePercent", FlagFactGlucose.None)]
    public async Task A_goal_says_whether_its_fact_is_a_glucose_level(string field, FlagFactGlucose expected)
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var goal = GoalOn(field, GoalComparison.AtMost, 150);

        var judging = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), goal)).Single();
        var view = GoalViews.Of(goal, judging, new Dictionary<Guid, Goal> { [goal.Id] = goal });

        view.Glucose.Should().Be(expected);
        GoalViews.FigureOf(goal, judging).Glucose.Should().Be(expected);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_daily_job_clears_the_goals_the_people_overview_keeps_only_when_it_records_a_goal_reached(bool recorded)
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var goals = new Mock<IGoalRepository>();
        goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([GoalOn("timeBelow", GoalComparison.AtMost, 50)]);
        goals.Setup(g => g.RecordReachedAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(recorded);
        const string key = TenantCacheFamily.Goals + ":overview";
        await using (var before = TenantOverviewService.OpenTenantScope(harness.Request, person.Tenant, historyClamped: false, "test"))
            await before.ServiceProvider.GetRequiredService<ITenantCache>().GetOrSetAsync(key, () => Task.FromResult("kept"), TimeSpan.FromMinutes(5));

        await RunJobAsync(harness, person, goals.Object);

        await using var after = TenantOverviewService.OpenTenantScope(harness.Request, person.Tenant, historyClamped: false, "test");
        var held = await after.ServiceProvider.GetRequiredService<ITenantCache>().GetOrSetAsync(key, () => Task.FromResult("read again"), TimeSpan.FromMinutes(5));
        held.Should().Be(recorded ? "read again" : "kept");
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

    // ---- what a reader who cannot check the fact learns of a replaced goal ----

    /// <summary>
    /// A goal replaced by a next step, as the store leaves it: reached (with its reached event) or retired, and the one
    /// replaced event either way; and the next step that replaced it.
    /// </summary>
    private static (Goal Previous, Goal Next) Replaced(bool reached)
    {
        var owner = Guid.Parse("0197a1d0-0000-7000-8000-000000000001");
        var setAt = Start.UtcDateTime.AddDays(-40);
        var replacedAt = Start.UtcDateTime.AddDays(-10);
        List<GoalEvent> events = [new(GoalEventKind.Set, owner, "Owner", setAt)];
        if (reached)
            events.Add(new GoalEvent(GoalEventKind.Reached, null, null, Start.UtcDateTime.AddDays(-12)));
        events.Add(new GoalEvent(GoalEventKind.Replaced, owner, "Owner", replacedAt));
        var previous = new Goal(Guid.Parse("0197a1d0-0000-7000-8000-000000000002"), "glucose_statistics", "timeBelow", 14,
            GoalComparison.AtMost, 6, null, reached ? GoalState.Reached : GoalState.Retired, null, owner, owner, setAt, replacedAt,
            setAt, events);
        var next = new Goal(Guid.Parse("0197a1d0-0000-7000-8000-000000000003"), "glucose_statistics", "timeBelow", 14,
            GoalComparison.AtMost, 4, null, GoalState.Active, previous.Id, owner, owner, replacedAt, null, replacedAt,
            [new GoalEvent(GoalEventKind.Set, owner, "Owner", replacedAt)]);
        return (previous, next);
    }

    public static TheoryData<bool> HistoryLimitedOrMissingScope => new(true, false);

    [Theory]
    [MemberData(nameof(HistoryLimitedOrMissingScope))]
    public async Task A_reader_who_cannot_check_the_fact_cannot_tell_a_reached_replaced_goal_from_an_unreached_one(bool historyLimited)
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var reader = historyLimited ? new GoalReader(Reports, true) : new GoalReader(new HashSet<string> { Scope.ReportsRead }, false);

        async Task<IReadOnlyList<GoalView>> ViewsOf(bool reached)
        {
            var (previous, next) = Replaced(reached);
            var all = new Dictionary<Guid, Goal> { [previous.Id] = previous, [next.Id] = next };
            var judgings = await JudgeGoalsAsync(harness, person, reader, previous, next);
            return [GoalViews.Of(previous, judgings[0], all), GoalViews.Of(next, judgings[1], all)];
        }

        var reached = await ViewsOf(reached: true);
        var unreached = await ViewsOf(reached: false);

        reached[0].Uncheckable.Should().Be(historyLimited ? GoalUncheckableReason.HistoryLimited : GoalUncheckableReason.MissingScope);
        reached.Should().BeEquivalentTo(unreached, o => o.WithStrictOrdering());
        reached[0].State.Should().Be(GoalState.Replaced);
        reached[0].Record.Select(r => r.Kind).Should().Equal(GoalEventKind.Replaced, GoalEventKind.Set);
        reached[1].Steps.Select(s => s.State).Should().Equal(GoalState.Replaced, GoalState.Active);
    }

    [Fact]
    public async Task A_reader_who_can_check_the_fact_sees_whether_a_replaced_goal_was_reached()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var reader = new GoalReader(Reports, false);

        foreach (var (wasReached, state) in new[] { (true, GoalState.Reached), (false, GoalState.Retired) })
        {
            var (previous, next) = Replaced(wasReached);
            var all = new Dictionary<Guid, Goal> { [previous.Id] = previous, [next.Id] = next };
            var judgings = await JudgeGoalsAsync(harness, person, reader, previous, next);

            GoalViews.Of(previous, judgings[0], all).State.Should().Be(state);
            GoalViews.Of(next, judgings[1], all).Steps[0].State.Should().Be(state);
        }
    }

    [Fact]
    public async Task A_goal_on_a_fact_the_engine_no_longer_has_keeps_its_stored_state_and_record()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var (previous, next) = Replaced(reached: true);
        previous = previous with { Field = "noSuchFact" };
        next = next with { Field = "noSuchFact" };
        var all = new Dictionary<Guid, Goal> { [previous.Id] = previous, [next.Id] = next };

        var judgings = await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), previous, next);
        var view = GoalViews.Of(previous, judgings[0], all);

        view.Uncheckable.Should().Be(GoalUncheckableReason.UnknownFact);
        view.Progress.Should().BeNull();
        view.State.Should().Be(GoalState.Reached);
        view.ReachedAt.Should().Be(previous.ReachedAt);
        view.Record.Select(r => r.Kind).Should().Equal(GoalEventKind.Replaced, GoalEventKind.Reached, GoalEventKind.Set);
        GoalViews.Of(next, judgings[1], all).Steps[0].State.Should().Be(GoalState.Reached);
    }

    [Fact]
    public async Task A_24_hour_reader_of_a_goal_on_a_fact_the_engine_no_longer_has_sees_no_reached_record()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var (previous, next) = Replaced(reached: true);
        previous = previous with { Field = "noSuchFact" };
        next = next with { Field = "noSuchFact" };
        var all = new Dictionary<Guid, Goal> { [previous.Id] = previous, [next.Id] = next };

        var limited = await JudgeGoalsAsync(harness, person, new GoalReader(Reports, true), previous, next);
        var owner = await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), previous, next);
        var view = GoalViews.Of(previous, limited[0], all);

        view.Uncheckable.Should().Be(GoalUncheckableReason.HistoryLimited);
        view.State.Should().Be(GoalState.Replaced);
        view.ReachedAt.Should().BeNull();
        view.Record.Select(r => r.Kind).Should().Equal(GoalEventKind.Replaced, GoalEventKind.Set);
        GoalViews.Of(next, limited[1], all).Steps[0].State.Should().Be(GoalState.Replaced);
        GoalViews.Of(previous, owner[0], all).State.Should().Be(GoalState.Reached);
    }

    // ---- what a goal's pin draws ----

    [Fact]
    public async Task A_goal_names_its_facts_label_colour_scale_and_the_consensus_bounds_it_counts()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        Goal[] goals =
        [
            GoalOn("timeInRangePercent", GoalComparison.AtLeast, 70),
            GoalOn("timeBelow", GoalComparison.AtMost, 4),
            GoalOn("timeVeryLow", GoalComparison.AtMost, 1),
            GoalOn("timeAbove", GoalComparison.AtMost, 25),
            GoalOn("cv", GoalComparison.AtMost, 36),
            GoalOn("mean", GoalComparison.AtMost, 154),
            GoalOn("noSuchFact", GoalComparison.AtMost, 4),
        ];

        var judgings = await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), goals);
        var views = goals.Select((g, i) => GoalViews.Of(g, judgings[i], goals.ToDictionary(x => x.Id))).ToList();

        views.Select(v => (v.Label, v.Color, v.ScaleMax, v.Range)).Should().Equal(
            ("Time in consensus range", ChartColor.GlucoseInRange, 100, new GoalRange(70, 180, false)),
            ("Time below consensus range", ChartColor.GlucoseLow, 10, new GoalRange(null, 70, false)),
            ("Time very low", ChartColor.GlucoseVeryLow, 5, new GoalRange(null, 54, false)),
            ("Time above consensus range", ChartColor.GlucoseHigh, 100, new GoalRange(180, null, false)),
            ("CV", (ChartColor?)null, 60, (GoalRange?)null),
            ("Mean glucose", null, 250, null),
            ("noSuchFact", null, (double?)null, null));
    }

    [Fact]
    public async Task A_consensus_goal_counts_the_range_of_the_persons_target_group_and_none_when_not_judged()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30), Group: DiabetesPopulation.PregnancyType1));
        var below = GoalOn("timeBelow", GoalComparison.AtMost, 4);
        var inRange = GoalOn("timeInRangePercent", GoalComparison.AtLeast, 70);
        var above = GoalOn("timeAbove", GoalComparison.AtMost, 25);
        var veryLow = GoalOn("timeVeryLow", GoalComparison.AtMost, 1);
        var all = new[] { below, inRange, above, veryLow }.ToDictionary(g => g.Id);

        var judged = await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), below, inRange, above, veryLow);
        var limited = await JudgeGoalsAsync(harness, person, new GoalReader(Reports, true), below);

        GoalViews.Of(below, judged[0], all).Range.Should().Be(new GoalRange(null, 63, false));
        GoalViews.Of(inRange, judged[1], all).Range.Should().Be(new GoalRange(63, 140, false));
        GoalViews.Of(above, judged[2], all).Range.Should().Be(new GoalRange(140, null, false));
        GoalViews.Of(veryLow, judged[3], all).Range.Should().Be(new GoalRange(null, 54, false), "the very low limit is no group's");
        GoalViews.Of(below, limited[0], all).Range.Should().BeNull("a goal not judged read no range");
    }

    [Fact]
    public async Task A_consensus_goal_with_no_readings_still_has_the_band_edges_of_the_persons_target_group()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.Zero, Group: DiabetesPopulation.PregnancyType1));
        var inRange = GoalOn("timeInRangePercent", GoalComparison.AtLeast, 70);
        var all = new Dictionary<Guid, Goal> { [inRange.Id] = inRange };

        var judged = await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), inRange);

        judged.Single().Judgement!.Outcome.Should().Be(FlagOutcome.NoData);
        GoalViews.Of(inRange, judged[0], all).Range.Should().Be(new GoalRange(63, 140, false));
    }

    [Fact]
    public async Task An_own_range_goal_counts_the_persons_range_as_judged_and_none_when_not_judged()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(_ => 90, TimeSpan.FromDays(15), AllDay(80, 160)), Therapy);
        var below = GoalOn("timeBelowOwnRange", GoalComparison.AtMost, 4);
        var inRange = GoalOn("timeInOwnRange", GoalComparison.AtLeast, 70);
        var all = new Dictionary<Guid, Goal> { [below.Id] = below, [inRange.Id] = inRange };

        var judged = await JudgeGoalsAsync(harness, person, new GoalReader(Therapy, false), below, inRange);
        var limited = await JudgeGoalsAsync(harness, person, new GoalReader(Therapy, true), below);

        GoalViews.Of(below, judged[0], all).Range.Should().Be(new GoalRange(null, 80, false));
        GoalViews.Of(inRange, judged[1], all).Range.Should().Be(new GoalRange(80, 160, false));
        GoalViews.Of(below, limited[0], all).Range.Should().BeNull("the person's own range is not read for a 24-hour reader");
    }

    [Fact]
    public async Task A_goal_an_owner_retired_stays_retired_for_a_reader_who_cannot_check_it()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var retired = GoalOn("timeBelow", GoalComparison.AtMost, 4, state: GoalState.Retired,
            events: [new GoalEvent(GoalEventKind.Retired, Guid.NewGuid(), "Owner", Start.UtcDateTime.AddDays(-1))]);

        var judging = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, true), retired)).Single();

        GoalViews.Of(retired, judging, new Dictionary<Guid, Goal> { [retired.Id] = retired }).State.Should().Be(GoalState.Retired);
    }

    // ---- the change from a thin previous period, and rounding ----

    [Fact]
    public async Task Against_a_previous_period_with_too_little_data_there_is_no_change_and_the_outcome_says_why()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(16)));
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);

        var judging = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), goal)).Single();
        var progress = GoalViews.ProgressOf(goal, judging)!;

        progress.Outcome.Should().NotBe(GoalOutcome.TooLittleData);
        progress.PreviousOutcome.Should().Be(GoalOutcome.TooLittleData);
        progress.PreviousCoverage.Should().BeLessThan(70);
        progress.PreviousValue.Should().NotBeNull();
        progress.Change.Should().BeNull();
    }

    [Theory]
    [InlineData(70.1, 70.0, 0.1)]
    [InlineData(4.3, 4.1, 0.2)]
    [InlineData(154.0, 180.0, -26.0)]
    [InlineData(36.25, 36.0, 0.25)]
    public void A_difference_is_given_to_the_places_of_its_figures(double a, double b, double difference) =>
        GoalViews.Difference(a, b).Should().Be(difference);

    // ---- proposals an owner can no longer accept ----

    [Fact]
    public async Task A_proposal_an_owner_can_no_longer_accept_says_so_and_is_not_read()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var retired = GoalOn("timeBelow", GoalComparison.AtMost, 6, state: GoalState.Retired);
        var stranded = GoalOn("timeBelow", GoalComparison.AtMost, 4, state: GoalState.Proposed) with { PreviousGoalId = retired.Id };
        var active = GoalOn("cv", GoalComparison.AtMost, 36);
        var blocked = GoalOn("cv", GoalComparison.AtMost, 33, state: GoalState.Proposed);
        IReadOnlyList<Goal> all = [retired, stranded, active, blocked];
        var byId = all.ToDictionary(g => g.Id);

        await using var scope = TenantOverviewService.OpenTenantScope(harness.Request, person.Tenant, historyClamped: false, "test");
        var views = await JudgeOf(harness).ViewAsync(
            [stranded, blocked], all, Reports, false, scope.ServiceProvider, harness.Time.GetUtcNow(), 200, CancellationToken.None);

        harness.GlucoseReads.Should().Be(0, "neither proposal can be put in force, so neither is judged");
        views.Should().AllSatisfy(v => v.CanAccept.Should().BeFalse());
        views.Should().AllSatisfy(v => v.Progress.Should().BeNull());
        GoalViews.CanAccept(GoalOn("timeAbove", GoalComparison.AtMost, 25, state: GoalState.Proposed), byId).Should().BeTrue();
        GoalViews.CanAccept(GoalOn("timeBelow", GoalComparison.AtMost, 3, state: GoalState.Proposed) with { PreviousGoalId = active.Id }, byId)
            .Should().BeTrue();
        GoalViews.CanAccept(active, byId).Should().BeFalse("only a proposal is accepted");
        views.Select(v => v.CannotAccept).Should().Equal(GoalAcceptRefusal.PredecessorReplaced, GoalAcceptRefusal.FactHasActiveGoal);
    }

    [Fact]
    public void A_goal_says_why_no_owner_can_accept_it_and_a_reader_who_is_not_one_why_they_cannot()
    {
        var judging = new GoalJudging(null, null, null, null, null);
        var active = GoalOn("cv", GoalComparison.AtMost, 36);
        var retired = GoalOn("timeBelow", GoalComparison.AtMost, 6, state: GoalState.Retired);
        var blocked = GoalOn("cv", GoalComparison.AtMost, 33, state: GoalState.Proposed);
        var stranded = GoalOn("timeBelow", GoalComparison.AtMost, 4, state: GoalState.Proposed) with { PreviousGoalId = retired.Id };
        var orphan = GoalOn("timeBelow", GoalComparison.AtMost, 4, state: GoalState.Proposed) with { PreviousGoalId = Guid.NewGuid() };
        var nextStep = GoalOn("cv", GoalComparison.AtMost, 33, state: GoalState.Proposed) with { PreviousGoalId = active.Id };
        var open = GoalOn("timeAbove", GoalComparison.AtMost, 25, state: GoalState.Proposed);
        IReadOnlyList<Goal> goals = [active, retired, blocked, stranded, orphan, nextStep, open];
        var all = goals.ToDictionary(g => g.Id);

        IReadOnlyList<GoalView> views = [.. goals.Select(g => GoalViews.Of(g, judging, all))];

        views.Select(v => v.CannotAccept).Should().Equal(
            GoalAcceptRefusal.NotProposed,
            GoalAcceptRefusal.NotProposed,
            GoalAcceptRefusal.FactHasActiveGoal,
            GoalAcceptRefusal.PredecessorReplaced,
            GoalAcceptRefusal.PredecessorReplaced,
            null,
            null);
        views.Should().AllSatisfy(v => v.CanAccept.Should().Be(v.CannotAccept is null));
        GoalViews.ForReader(views, actsAsOwner: true).Should().BeSameAs(views);
        var forMember = GoalViews.ForReader(views, actsAsOwner: false);
        forMember.Should().AllSatisfy(v => v.CanAccept.Should().BeFalse("the two say the same of the reader"));
        forMember.Select(v => v.CannotAccept).Should().Equal(
            GoalAcceptRefusal.NotProposed,
            GoalAcceptRefusal.NotProposed,
            GoalAcceptRefusal.FactHasActiveGoal,
            GoalAcceptRefusal.PredecessorReplaced,
            GoalAcceptRefusal.PredecessorReplaced,
            GoalAcceptRefusal.NotOwner,
            GoalAcceptRefusal.NotOwner);
    }

    [Theory]
    [InlineData(true, true, true, null)]
    [InlineData(false, true, true, GoalSetRefusal.NoWriteAccess)]
    [InlineData(true, false, true, GoalSetRefusal.NotOwner)]
    [InlineData(true, false, false, GoalSetRefusal.NotOwner)]
    [InlineData(true, true, false, GoalSetRefusal.OwnerNeedsOwnSession)]
    public void A_reader_cannot_set_a_goal_without_the_scope_an_owner_membership_and_a_credential_that_acts_as_owner(
        bool goalsWrite, bool ownerMembership, bool credentialActsAsOwner, GoalSetRefusal? refusal) =>
        GoalViews.SetRefusalOf(goalsWrite, ownerMembership, credentialActsAsOwner).Should().Be(refusal);

    [Fact]
    public void A_fact_names_its_goal_in_force_and_no_goal_that_is_proposed_ended_or_on_another_fact()
    {
        var fact = new CustomReportFlagFact(
            "glucose_statistics",
            new CustomReportField("cv", "CV", "percent", "%", "CV", null, true, null, null, false),
            "period", null, [Scope.GlucoseRead, Scope.ReportsRead], 90, FlagFactGlucose.None);
        var active = GoalOn("cv", GoalComparison.AtMost, 36);
        IReadOnlyList<Goal> others =
        [
            GoalOn("cv", GoalComparison.AtMost, 40, state: GoalState.Retired),
            GoalOn("cv", GoalComparison.AtMost, 33, state: GoalState.Proposed),
            GoalOn("timeBelow", GoalComparison.AtMost, 4),
            GoalOn("cv", GoalComparison.AtMost, 36) with { Dataset = "other" },
        ];

        GoalFact.Of(fact, others).GoalInForceId.Should().BeNull();
        var inForce = GoalFact.Of(fact, [.. others, active]);

        inForce.GoalInForceId.Should().Be(active.Id);
        inForce.Fact.Should().BeSameAs(fact);
    }

    // ---- the read audit ----

    [Fact]
    public async Task Goals_judged_for_a_reader_write_a_read_audit_row_naming_the_facts()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);

        await using (var scope = TenantOverviewService.OpenTenantScope(harness.Request, person.Tenant, historyClamped: false, "test"))
        {
            await JudgeOf(harness).ViewAsync(
                [goal], [goal], Reports, false, scope.ServiceProvider, harness.Time.GetUtcNow(), 201, CancellationToken.None);
        }

        var row = (await harness.AuditRowsAsync()).Should().ContainSingle().Which;
        row.Endpoint.Should().Be(GoalJudge.AuditEndpoint);
        row.TenantId.Should().Be(person.Tenant.Id);
        row.ActorSubjectId.Should().Be(Viewer);
        row.EntityType.Should().NotBeNullOrEmpty();
        row.QueryParametersJson.Should().Contain("glucose_statistics.timeBelow over 14 days");
        row.StatusCode.Should().Be(201, "the row carries the status the views went out with");
    }

    [Fact]
    public async Task Goals_a_reader_cannot_check_write_no_read_audit_row()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);

        await using (var scope = TenantOverviewService.OpenTenantScope(harness.Request, person.Tenant, historyClamped: false, "test"))
        {
            await JudgeOf(harness).ViewAsync(
                [goal], [goal], Reports, true, scope.ServiceProvider, harness.Time.GetUtcNow(), 200, CancellationToken.None);
        }

        (await harness.AuditRowsAsync()).Should().BeEmpty();
    }

    // ---- the terms alone ----

    [Fact]
    public async Task Goal_terms_read_nothing_and_write_no_read_audit_row()
    {
        var harness = new Harness();
        harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var mean = GoalOn("mean", GoalComparison.AtMost, 154);
        var proposed = GoalOn("cv", GoalComparison.AtMost, 36, state: GoalState.Proposed);

        var views = JudgeOf(harness).ViewTerms([mean, proposed], [mean, proposed], Reports, false, TermsDay);

        harness.GlucoseReads.Should().Be(0);
        (await harness.AuditRowsAsync()).Should().BeEmpty();
        views.Should().AllSatisfy(v => v.Progress.Should().BeNull());
        views.Should().AllSatisfy(v => v.Uncheckable.Should().BeNull());
        views[0].Unit.Should().Be("mg/dL", "a glucose goal is stated in mg/dL");
        views[0].State.Should().Be(GoalState.Active);
        views[1].CanAccept.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, GoalUncheckableReason.HistoryLimited, null)]
    [InlineData(false, GoalUncheckableReason.MissingScope, Scope.GlucoseRead)]
    public void Goal_terms_say_why_a_reader_cannot_check_the_fact(bool historyLimited, GoalUncheckableReason reason, string? missing)
    {
        var harness = new Harness();
        var goal = GoalOn("timeInRangePercent", GoalComparison.AtLeast, 70);
        var granted = historyLimited ? Reports : new HashSet<string> { Scope.ReportsRead };

        var view = JudgeOf(harness).ViewTerms([goal], [goal], granted, historyLimited, TermsDay).Single();

        view.Uncheckable.Should().Be(reason);
        view.MissingScope.Should().Be(missing);
        harness.GlucoseReads.Should().Be(0);
    }

    // ---- the figure a goal would be compared with ----

    private static async Task<GoalFigure> FigureAsync(
        Harness harness, GlucoseReadTenant person, string field, int days, bool historyLimited = false)
    {
        await using var scope = TenantOverviewService.OpenTenantScope(harness.Request, person.Tenant, historyClamped: false, "test");
        return await JudgeOf(harness).FigureAsync(
            "glucose_statistics", field, days, Reports, historyLimited, scope.ServiceProvider, harness.Time.GetUtcNow(), CancellationToken.None);
    }

    [Fact]
    public async Task A_figure_is_the_value_a_goal_on_the_fact_is_judged_on_with_how_its_pin_draws()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(i => i < 14 * 288 ? 100 : 60, TimeSpan.FromDays(30)));
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);
        var judged = GoalViews.ProgressOf(goal, (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), goal)).Single())!;
        var readsOfAGoal = harness.GlucoseReads;

        var figure = await FigureAsync(harness, person, "timeBelow", 14);

        figure.Value.Should().Be(judged.Value);
        figure.Period.Should().Be(judged.Period);
        figure.Coverage.Should().Be(judged.Coverage);
        figure.Data.Should().Be(GoalFigureData.Enough);
        figure.Should().BeEquivalentTo(new
        {
            Dataset = "glucose_statistics",
            Field = "timeBelow",
            Days = 14,
            Unit = "%",
            ScaleMax = 10.0,
            Range = new GoalRange(null, 70, false),
            Uncheckable = (GoalUncheckableReason?)null,
            MissingScope = (string?)null,
        });
        figure.Label.Should().NotBe("timeBelow", "the label is the fact's, not its field name");
        figure.Color.Should().NotBeNull();
        (harness.GlucoseReads - readsOfAGoal).Should().Be(1, "the days before are not read for a figure");
    }

    [Fact]
    public async Task A_figure_on_too_little_data_says_so_and_one_with_no_data_has_no_value()
    {
        var thin = new Harness();
        var few = await FigureAsync(thin, thin.Follow(new Person(Pattern, TimeSpan.FromDays(3))), "timeBelow", 14);
        var empty = new Harness();
        var none = await FigureAsync(empty, empty.Follow(new Person(Pattern, TimeSpan.Zero)), "timeBelow", 14);

        few.Data.Should().Be(GoalFigureData.TooLittleData);
        few.Value.Should().NotBeNull();
        few.Coverage.Should().BeLessThan(70);
        none.Data.Should().Be(GoalFigureData.NoData);
        none.Value.Should().BeNull();
    }

    [Fact]
    public async Task A_figure_writes_the_read_audit_row_a_goals_read_writes()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));

        await FigureAsync(harness, person, "cv", 30);

        var row = (await harness.AuditRowsAsync()).Should().ContainSingle().Which;
        row.Endpoint.Should().Be(GoalJudge.AuditEndpoint);
        row.TenantId.Should().Be(person.Tenant.Id);
        row.ActorSubjectId.Should().Be(Viewer);
        row.QueryParametersJson.Should().Contain("glucose_statistics.cv over 30 days");
        row.StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task A_reader_limited_to_24_hours_gets_no_figure_and_nothing_is_read_or_audited()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));

        var figure = await FigureAsync(harness, person, "timeBelow", 14, historyLimited: true);

        figure.Uncheckable.Should().Be(GoalUncheckableReason.HistoryLimited);
        figure.Value.Should().BeNull();
        figure.Data.Should().BeNull();
        figure.Period.Should().BeNull();
        figure.Label.Should().NotBeNullOrEmpty();
        harness.GlucoseReads.Should().Be(0);
        (await harness.AuditRowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_reader_without_the_facts_scope_gets_no_figure_and_the_scope_they_lack()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));

        var figure = await FigureAsync(harness, person, "timeBelowOwnRange", 14);

        figure.Uncheckable.Should().Be(GoalUncheckableReason.MissingScope);
        figure.MissingScope.Should().Be(Scope.TherapyRead);
        figure.Value.Should().BeNull();
        figure.Range.Should().BeNull("an own range is the judgement's to read");
        harness.GlucoseReads.Should().Be(0);
    }

    [Fact]
    public void Goal_terms_of_a_fact_the_engine_no_longer_has_say_so()
    {
        var harness = new Harness();
        var goal = GoalOn("removed", GoalComparison.AtLeast, 70);

        JudgeOf(harness).ViewTerms([goal], [goal], Reports, false, TermsDay).Single().Uncheckable.Should().Be(GoalUncheckableReason.UnknownFact);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void Goal_terms_say_a_goal_is_overdue_as_its_judged_view_does(int daysPast, bool overdue)
    {
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4) with { DueOn = TermsDay.AddDays(-daysPast) };

        JudgeOf(new Harness()).ViewTerms([goal], [goal], Reports, false, TermsDay).Single().Overdue.Should().Be(overdue);
    }

    private static readonly DateOnly TermsDay = new(2026, 11, 30);

    // ---- the report figure strips ----

    /// <summary>
    /// The facts the executive summary and AGP figure strips state a goal for (<c>STRIP_FACTS</c> in the web app), with
    /// the range analytics figure each strip shows for it.
    /// </summary>
    public static TheoryData<string, string> StripFacts => new()
    {
        { "timeInRangePercent", "target" },
        { "timeBelow", "belowRange" },
        { "timeAbove", "aboveRange" },
        { "cv", "cv" },
        { "mean", "mean" },
    };

    [Theory]
    [MemberData(nameof(StripFacts))]
    public void A_strip_fact_is_a_period_fact_of_glucose_statistics(string field, string _)
    {
        var dataset = ReportSpecValidatorTests.Registry.Find(GlucoseStatisticsParameters.Name)!;

        dataset.Fields.Should().ContainSingle(f => f.Name == field)
            .Which.FlagFact!.Kind.Should().Be(ReportFlagFactKind.Period);
    }

    [Theory]
    [MemberData(nameof(StripFacts))]
    public async Task A_strip_fact_is_the_figure_range_analytics_gives_the_strip(string field, string figure)
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(i => (i % 4) switch { 0 => 60, 1 => 110, 2 => 200, _ => 280 }, TimeSpan.FromDays(30)));
        var row = await harness.ReportAsync(person, GlucoseStatisticsParameters.Name, 14 * 24);
        var analysis = (await harness.RangeAnalyticsAsync(person, Start.AddDays(-14), Start)).Analysis;

        Assert.NotNull(analysis.GlycemicVariability);
        var shown = figure switch
        {
            "target" => analysis.TimeInRange.Percentages.Target,
            "belowRange" => analysis.TimeInRange.Percentages.BelowRange,
            "aboveRange" => analysis.TimeInRange.Percentages.AboveRange,
            "cv" => analysis.GlycemicVariability.CoefficientOfVariation,
            _ => analysis.BasicStats.Mean,
        };

        // The dataset gives a percent to one place and mg/dL whole, as the strip rounds them for display.
        var tolerance = figure == "mean" ? 0.5 : 0.05;
        ((double)row[field]!).Should().BeApproximately(shown, tolerance, $"{field} is the strip's {figure}").And.BeGreaterThan(0);
    }

    [Fact]
    public void A_figure_takes_any_fact_and_days_a_goal_takes_and_names_what_is_wrong_with_the_rest()
    {
        var catalogue = new GoalCatalogue(ReportSpecValidatorTests.Registry, new Harness().Validator);

        catalogue.CheckFigure("glucose_statistics", "mean", 90).Should().BeEmpty();
        catalogue.CheckFigure("glucose_statistics", "mean", 91).Keys.Should().Equal("days");
        catalogue.CheckFigure("glucose_statistics", "noSuchFact", 14).Keys.Should().Equal("field");
    }
}
