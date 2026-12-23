using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Goals;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.Identity;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// A person's goals on the People overview, judged by the overview's own judging on the evaluator's harness: they are
/// stated as the person's goals read states them, share the kept reads of the flag rules, count met over the goals that
/// were judged, read nothing for a reader the 24-hour limit or a missing scope keeps from the fact, and never decide
/// the person's flag rules or fact filters.
/// </summary>
public partial class FlagFactEvaluatorTests
{
    /// <summary>
    /// One overview pass of the viewer's <paramref name="rules"/>, the fact filters <paramref name="facts"/> and each
    /// person's goals (<paramref name="goalsOf"/>), each person in their own scope. Nothing waits for the background
    /// reads it starts.
    /// </summary>
    private static async Task<(IReadOnlyList<ViewerJudgement> People, int Pending)> ViewerGoalsPassAsync(
        Harness harness,
        IReadOnlyList<FlagRule> rules,
        IReadOnlyList<PeopleFilter> facts,
        IReadOnlyList<GlucoseReadTenant> people,
        Func<GlucoseReadTenant, IReadOnlyList<Goal>?> goalsOf,
        bool credentialLimitTo24Hours = false)
    {
        harness.CountReadsAsRequest();
        var run = await Rules(harness, harness.Evaluator, rules, [])
            .BeginAsync(Viewer, OverviewRuleSet.All, facts, people, credentialLimitTo24Hours, CancellationToken.None, goals: true);
        run.Should().NotBeNull("a read that asks for goals has a judging even with no rule");
        var judged = new List<ViewerJudgement>();
        foreach (var person in people)
        {
            var clamped = MemberScopeResolver.IsHistoryClamped(
                credentialLimitTo24Hours, person.MembershipLimitTo24Hours, person.EffectivePermissions);
            await using var scope = TenantOverviewService.OpenTenantScope(harness.Request, person.Tenant, clamped, "test");
            judged.Add(await run!.JudgeAsync(
                person, scope.ServiceProvider, null, [], null, null, CancellationToken.None, goalsOf(person),
                GoalJudge.TodayIn(null, harness.Time.GetUtcNow())));
        }
        run!.Finish();
        return (judged, run.PeopleWithRulesPending);
    }

    /// <summary>The goals one pass of <see cref="ViewerGoalsPassAsync"/> with no fact filter states.</summary>
    private static async Task<(IReadOnlyList<TenantOverviewGoals?> Goals, int Pending)> GoalsPassAsync(
        Harness harness,
        IReadOnlyList<FlagRule> rules,
        IReadOnlyList<GlucoseReadTenant> people,
        Func<GlucoseReadTenant, IReadOnlyList<Goal>?> goalsOf,
        bool credentialLimitTo24Hours = false)
    {
        var (judged, pending) = await ViewerGoalsPassAsync(harness, rules, [], people, goalsOf, credentialLimitTo24Hours);
        return ([.. judged.Select(j => j.Goals)], pending);
    }

    /// <summary>The goals once the background reads of a first pass are kept.</summary>
    private static async Task<IReadOnlyList<TenantOverviewGoals?>> GoalsJudgedAsync(
        Harness harness,
        IReadOnlyList<FlagRule> rules,
        IReadOnlyList<GlucoseReadTenant> people,
        Func<GlucoseReadTenant, IReadOnlyList<Goal>?> goalsOf,
        bool credentialLimitTo24Hours = false)
    {
        await GoalsPassAsync(harness, rules, people, goalsOf, credentialLimitTo24Hours);
        await harness.Reads.WhenIdleAsync();
        return (await GoalsPassAsync(harness, rules, people, goalsOf, credentialLimitTo24Hours)).Goals;
    }

    [Fact]
    public async Task The_overview_states_a_goal_as_the_persons_own_goals_read_states_it()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(i => i < 14 * 288 ? 100 : 60, TimeSpan.FromDays(30)));
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);
        var direct = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), goal)).Single();
        var page = GoalViews.Of(goal, direct, new Dictionary<Guid, Goal> { [goal.Id] = goal });

        var stated = (await GoalsJudgedAsync(harness, NoRules, [person], _ => [goal])).Single()!;

        stated.State.Should().Be(TenantOverviewGoalsState.Judged);
        var view = stated.Goals.Single();
        view.Should().BeEquivalentTo(page);
        view.Progress!.Outcome.Should().Be(GoalOutcome.Met);
        view.Progress.Distance.Should().Be(-4);
        view.Progress.Change.Should().Be(view.Progress.Value - view.Progress.PreviousValue);
        view.Progress.PreviousPeriod.To.Should().Be(Start.AddDays(-14));
        (stated.Met, stated.Judged, stated.NotJudged).Should().Be((1, 1, 0));
    }

    [Fact]
    public async Task The_met_count_is_over_the_goals_that_were_judged_and_the_rest_are_counted_apart()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var met = GoalOn("timeInRangePercent", GoalComparison.AtLeast, 70);
        var missed = GoalOn("timeBelow", GoalComparison.AtMost, 4);
        var noScope = GoalOn("timeBelowOwnRange", GoalComparison.AtMost, 4);
        var proposed = GoalOn("cv", GoalComparison.AtMost, 36, state: GoalState.Proposed);
        var retired = GoalOn("timeAbove", GoalComparison.AtMost, 25, state: GoalState.Retired);

        var stated = (await GoalsJudgedAsync(harness, NoRules, [person], _ => [met, missed, noScope, proposed, retired])).Single()!;

        stated.Goals.Select(g => g.Id).Should().Equal([met.Id, missed.Id, noScope.Id], "only a goal in force is listed");
        stated.Goals.Select(g => g.Progress?.Outcome).Should().Equal(GoalOutcome.Met, GoalOutcome.NotMet, null);
        stated.Goals[2].Uncheckable.Should().Be(GoalUncheckableReason.MissingScope);
        stated.Goals[2].MissingScope.Should().Be(Scope.TherapyRead);
        (stated.Met, stated.Judged, stated.NotJudged).Should().Be((1, 2, 1));
    }

    [Fact]
    public async Task Too_little_data_is_not_counted_as_met_or_as_not_met()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(3)));

        var stated = (await GoalsJudgedAsync(
            harness, NoRules, [person], _ => [GoalOn("timeBelow", GoalComparison.AtLeast, 1)])).Single()!;

        stated.Goals.Single().Progress!.Outcome.Should().Be(GoalOutcome.TooLittleData);
        (stated.Met, stated.Judged, stated.NotJudged).Should().Be((0, 0, 1));
    }

    [Fact]
    public async Task A_person_with_no_goals_has_an_empty_list_and_nothing_is_read()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));

        var (stated, pending) = await GoalsPassAsync(harness, NoRules, [person], _ => []);
        await harness.Reads.WhenIdleAsync();

        stated.Single().Should().BeEquivalentTo(new TenantOverviewGoals(TenantOverviewGoalsState.Judged, [], 0, 0, 0));
        pending.Should().Be(0);
        harness.GlucoseReads.Should().Be(0);
    }

    [Fact]
    public async Task A_person_whose_goals_were_not_read_carries_none()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));

        var (stated, _) = await GoalsPassAsync(harness, NoRules, [person], _ => null);

        stated.Single().Should().BeNull();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_reader_limited_to_24_hours_gets_each_goal_with_the_reason_and_no_progress_and_nothing_is_read(
        bool byMembership, bool byCredential)
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)), limitTo24Hours: byMembership);
        var reached = new GoalEvent(GoalEventKind.Reached, null, null, Start.UtcDateTime.AddDays(-2));
        var goal = GoalOn("timeInRangePercent", GoalComparison.AtLeast, 70, events: [reached]);

        var (stated, pending) = await GoalsPassAsync(harness, NoRules, [person], _ => [goal], byCredential);
        await harness.Reads.WhenIdleAsync();

        var goals = stated.Single()!;
        goals.State.Should().Be(TenantOverviewGoalsState.Judged);
        var view = goals.Goals.Single();
        view.Progress.Should().BeNull();
        view.Uncheckable.Should().Be(GoalUncheckableReason.HistoryLimited);
        view.ReachedAt.Should().BeNull();
        view.Record.Should().BeEmpty();
        (goals.Met, goals.Judged, goals.NotJudged).Should().Be((0, 0, 1));
        pending.Should().Be(0);
        harness.GlucoseReads.Should().Be(0);
    }

    [Fact]
    public async Task A_reader_without_a_facts_scope_gets_no_progress_for_that_goal_and_no_schedule_is_read()
    {
        var harness = new Harness();
        var data = new Person(Pattern, TimeSpan.FromDays(30), AllDay(80, 160));
        var without = harness.Follow(data, Reports);
        var with = harness.Follow(data, Therapy);
        var goal = GoalOn("timeBelowOwnRange", GoalComparison.AtMost, 4);

        var kept = (await GoalsJudgedAsync(harness, NoRules, [without], _ => [goal])).Single()!;
        harness.ScheduleReads.Should().Be(0);
        var seen = (await GoalsJudgedAsync(harness, NoRules, [with], _ => [goal])).Single()!;

        kept.Goals.Single().Should().Match<GoalView>(g =>
            g.Progress == null && g.Uncheckable == GoalUncheckableReason.MissingScope && g.MissingScope == Scope.TherapyRead && g.Range == null);
        seen.Goals.Single().Progress.Should().NotBeNull();
        seen.Goals.Single().Range.Should().Be(new GoalRange(null, 80, false));
    }

    [Fact]
    public async Task Goals_still_being_read_are_pending_with_no_progress_and_the_person_is_not_counted_as_waiting_on_rules()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);

        var (cold, pending) = await GoalsPassAsync(harness, NoRules, [person], _ => [goal]);

        var goals = cold.Single()!;
        goals.State.Should().Be(TenantOverviewGoalsState.Pending);
        goals.Goals.Single().Should().Match<GoalView>(g => g.Progress == null && g.Uncheckable == null);
        (goals.Met, goals.Judged, goals.NotJudged).Should().Be((0, 0, 1));
        pending.Should().Be(0, "the count is of people the rules and filters wait for");
    }

    [Theory]
    [InlineData("cv", 30)]
    [InlineData("timeInRangePercent", 14)]
    public async Task A_rules_reason_and_a_filter_match_hold_while_a_goals_read_is_cold(string goalField, int goalDays)
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(60)));
        var rule = Rule("glucose_statistics", "timeBelow", 14, FlagRuleComparison.Above, 4);
        var filter = FactFilter("timeBelow", FlagRuleComparison.Above, 4);
        await ViewerGoalsPassAsync(harness, [rule], [filter], [person], _ => null);
        await harness.Reads.WhenIdleAsync();
        var before = (await ViewerGoalsPassAsync(harness, [rule], [filter], [person], _ => null)).People.Single();
        var goal = GoalOn(goalField, GoalComparison.AtMost, 36, goalDays);

        var (cold, pending) = await ViewerGoalsPassAsync(harness, [rule], [filter], [person], _ => [goal]);
        await harness.Reads.WhenIdleAsync();
        var (warm, _) = await ViewerGoalsPassAsync(harness, [rule], [filter], [person], _ => [goal]);

        before.Reasons.Should().ContainSingle();
        before.MatchesFilters.Should().BeTrue();
        cold.Single().Goals!.State.Should().Be(TenantOverviewGoalsState.Pending, "the period before is not kept yet");
        cold.Single().Reasons.Should().BeEquivalentTo(before.Reasons, "a goal still being read does not hide a rule's reason");
        cold.Single().MatchesFilters.Should().BeTrue("a goal still being read does not fail a filter");
        cold.Single().RulesPending.Should().BeFalse();
        pending.Should().Be(0);
        warm.Single().Goals!.State.Should().Be(TenantOverviewGoalsState.Judged);
        warm.Single().Reasons.Should().BeEquivalentTo(before.Reasons);
        warm.Single().MatchesFilters.Should().BeTrue();
    }

    [Fact]
    public async Task A_rules_reason_and_a_filter_match_hold_after_a_goals_read_failed()
    {
        var harness = new Harness();
        var data = new Person(Pattern, TimeSpan.FromDays(60));
        var person = harness.Follow(data);
        var rule = Rule("glucose_statistics", "timeBelow", 14, FlagRuleComparison.Above, 4);
        var filter = FactFilter("timeBelow", FlagRuleComparison.Above, 4);
        await ViewerGoalsPassAsync(harness, [rule], [filter], [person], _ => null);
        await harness.Reads.WhenIdleAsync();
        var goal = GoalOn("cv", GoalComparison.AtMost, 36, days: 30);
        harness.Data[person.Tenant.Id] = data with { Defect = new InvalidOperationException("defect") };

        await ViewerGoalsPassAsync(harness, [rule], [filter], [person], _ => [goal]);
        await harness.Reads.WhenIdleAsync();
        var (judged, pending) = await ViewerGoalsPassAsync(harness, [rule], [filter], [person], _ => [goal]);

        var found = judged.Single();
        found.Goals!.State.Should().Be(TenantOverviewGoalsState.Failed);
        found.Goals.Goals.Single().Progress.Should().BeNull();
        found.Reasons.Should().ContainSingle("a goal whose read failed does not hide a rule's reason");
        found.MatchesFilters.Should().BeTrue("a goal whose read failed does not fail a filter");
        pending.Should().Be(0);
    }

    [Fact]
    public async Task A_rule_still_being_read_leaves_the_goals_that_are_kept_judged()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(60)));
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);
        await GoalsJudgedAsync(harness, NoRules, [person], _ => [goal]);
        var rule = Rule("glucose_statistics", "cv", 30, FlagRuleComparison.Above, 10);

        var (cold, pending) = await ViewerGoalsPassAsync(harness, [rule], [], [person], _ => [goal]);

        cold.Single().Reasons.Should().BeEmpty("the rule's own read is not kept yet");
        cold.Single().Goals!.State.Should().Be(TenantOverviewGoalsState.Judged);
        cold.Single().Goals!.Goals.Single().Progress.Should().NotBeNull();
        cold.Single().RulesPending.Should().BeTrue();
        pending.Should().Be(1);
    }

    [Fact]
    public async Task The_two_periods_of_a_goal_meet_at_the_instant_the_rules_keep_was_read_as_the_goals_read_reads_them()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(i => i < 14 * 288 ? 100 : 60, TimeSpan.FromDays(40)));
        var rule = Rule("glucose_statistics", "timeBelow", 14, FlagRuleComparison.Above, 4);
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);
        var direct = (await JudgeGoalsAsync(harness, person, new GoalReader(Reports, false), goal)).Single();
        var page = GoalViews.Of(goal, direct, new Dictionary<Guid, Goal> { [goal.Id] = goal });
        await RulesPassAsync(harness, [rule], [person]);
        await harness.Reads.WhenIdleAsync();
        harness.Time.Advance(TimeSpan.FromMinutes(5));

        var stated = (await GoalsJudgedAsync(harness, [rule], [person], _ => [goal])).Single()!;

        var progress = stated.Goals.Single().Progress!;
        progress.Period.To.Should().Be(Start, "the goal is judged on the keep the rule's read made");
        progress.PreviousPeriod.To.Should().Be(progress.Period.From, "the period before ends where the period starts");
        progress.PreviousPeriod.From.Should().Be(Start.AddDays(-28));
        stated.Goals.Single().Should().BeEquivalentTo(page, "one instant gives the figures the person's goals read gives");
    }

    [Fact]
    public async Task A_goal_on_another_read_variant_than_the_rule_takes_a_read_of_its_own_and_leaves_the_rules_keep()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(60), AllDay(80, 160)), Therapy);
        var rule = Rule("glucose_statistics", "timeBelow", 14, FlagRuleComparison.Above, 4);
        await RulesPassAsync(harness, [rule], [person]);
        await harness.Reads.WhenIdleAsync();
        var readsOfRule = harness.GlucoseReads;
        var goal = GoalOn("timeBelowOwnRange", GoalComparison.AtMost, 4);

        var (cold, pending) = await ViewerGoalsPassAsync(harness, [rule], [], [person], _ => [goal]);
        await harness.Reads.WhenIdleAsync();

        cold.Single().Reasons.Should().ContainSingle("the rule's keep is the one it had");
        pending.Should().Be(0);
        readsOfRule.Should().Be(1);
        harness.GlucoseReads.Should().BeGreaterThan(readsOfRule, "an own-range goal reads under a key of its own");
    }

    [Fact]
    public async Task A_goal_past_its_due_date_is_overdue_on_the_overview_as_the_api_states_it()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(60)));
        var late = GoalOn("timeBelow", GoalComparison.AtMost, 4) with { DueOn = DateOnly.FromDateTime(Start.UtcDateTime.AddDays(-1)) };
        var open = GoalOn("cv", GoalComparison.AtMost, 36);

        var stated = (await GoalsJudgedAsync(harness, NoRules, [person], _ => [late, open])).Single()!;

        stated.Goals.Select(g => g.Overdue).Should().Equal(true, false);
    }

    [Fact]
    public async Task Goals_whose_read_failed_are_failed_with_no_progress()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30), Defect: new InvalidOperationException("defect")));

        var stated = (await GoalsJudgedAsync(
            harness, NoRules, [person], _ => [GoalOn("timeBelow", GoalComparison.AtMost, 4)])).Single()!;

        stated.State.Should().Be(TenantOverviewGoalsState.Failed);
        stated.Goals.Single().Progress.Should().BeNull();
    }

    [Fact]
    public async Task Who_set_a_goal_does_not_change_what_the_overview_states()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var byOwner = GoalOn("timeBelow", GoalComparison.AtMost, 4);
        var byClinician = byOwner with { ProposedBy = Guid.NewGuid(), AgreedBy = Guid.NewGuid() };

        var first = (await GoalsJudgedAsync(harness, NoRules, [person], _ => [byOwner])).Single()!;
        var second = (await GoalsJudgedAsync(harness, NoRules, [person], _ => [byClinician])).Single()!;

        second.Goals.Single().Progress.Should().BeEquivalentTo(first.Goals.Single().Progress);
        (second.Met, second.Judged).Should().Be((first.Met, first.Judged));
    }

    /// <summary>
    /// The engine reads of one page of the People overview, with a flag rule on a 14-day glucose fact: the page as it
    /// was, then with every person's two goals over the same 14 days.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(25)]
    public async Task A_page_of_people_with_goals_adds_one_engine_read_a_person_to_the_rules_one(int people)
    {
        var rule = Rule("glucose_statistics", "timeBelow", 14, FlagRuleComparison.Above, 4);
        Goal[] Goals() => [GoalOn("timeInRangePercent", GoalComparison.AtLeast, 70), GoalOn("timeBelow", GoalComparison.AtMost, 4)];

        var before = new Harness();
        var followedBefore = Enumerable.Range(0, people).Select(_ => before.Follow(new Person(Pattern, TimeSpan.FromDays(30)))).ToList();
        await RulesPassAsync(before, [rule], followedBefore);
        await before.Reads.WhenIdleAsync();
        await RulesPassAsync(before, [rule], followedBefore);
        await before.Reads.WhenIdleAsync();

        var after = new Harness();
        var followedAfter = Enumerable.Range(0, people).Select(_ => after.Follow(new Person(Pattern, TimeSpan.FromDays(30)))).ToList();
        var goals = followedAfter.ToDictionary(p => p.Tenant.Id, _ => (IReadOnlyList<Goal>)Goals());
        var (cold, _) = await GoalsPassAsync(after, [rule], followedAfter, p => goals[p.Tenant.Id]);
        await after.Reads.WhenIdleAsync();
        after.RequestGlucoseReads.Should().Be(0, "a request never reads a figure itself");
        var (warm, pending) = await GoalsPassAsync(after, [rule], followedAfter, p => goals[p.Tenant.Id]);
        await after.Reads.WhenIdleAsync();

        cold.Should().OnlyContain(g => g!.State == TenantOverviewGoalsState.Pending);
        warm.Should().OnlyContain(g => g!.State == TenantOverviewGoalsState.Judged && g.Judged == 2);
        pending.Should().Be(0);
        before.GlucoseReads.Should().Be(people, "the rule's read, once a person");
        after.GlucoseReads.Should().Be(2 * people,
            "the goals over the rule's days share its read, and the period before is one read more a person");
        output.WriteLine($"People: {people}. Engine reads before: {before.GlucoseReads}. After, with two goals a person: {after.GlucoseReads}.");
    }

    [Fact]
    public async Task Goals_with_no_rule_on_their_days_cost_two_engine_reads_a_person_as_the_goals_page_does()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        Goal[] goals = [GoalOn("timeInRangePercent", GoalComparison.AtLeast, 70), GoalOn("cv", GoalComparison.AtMost, 36)];

        await GoalsJudgedAsync(harness, NoRules, [person], _ => goals);
        await harness.Reads.WhenIdleAsync();

        harness.GlucoseReads.Should().Be(2);
    }

    [Fact]
    public async Task A_goal_and_a_rule_on_one_read_are_audited_in_one_row_a_person()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var rule = Rule("glucose_statistics", "timeBelow", 14, FlagRuleComparison.Above, 4);

        await GoalsJudgedAsync(harness, [rule], [person], _ => [GoalOn("timeInRangePercent", GoalComparison.AtLeast, 70)]);

        var rows = await harness.AuditRowsAsync();
        rows.Should().ContainSingle().Which.QueryParametersJson.Should()
            .Contain("glucose_statistics.timeBelow over 14 days").And.Contain("glucose_statistics.timeInRangePercent over 14 days");
    }

    [Fact]
    public async Task A_goal_judged_on_a_keep_the_caller_was_audited_on_for_a_rule_is_audited_with_its_own_fact()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var rule = Rule("glucose_statistics", "timeBelow", 14, FlagRuleComparison.Above, 4);
        await RulesPassAsync(harness, [rule], [person]);
        await harness.Reads.WhenIdleAsync();
        await RulesPassAsync(harness, [rule], [person]);

        await GoalsJudgedAsync(harness, [rule], [person], _ => [GoalOn("timeInRangePercent", GoalComparison.AtLeast, 70)]);
        await GoalsPassAsync(harness, [rule], [person], _ => [GoalOn("timeInRangePercent", GoalComparison.AtLeast, 70)]);

        var rows = await harness.AuditRowsAsync();
        rows.Should().HaveCount(2, "the rule's read is audited once, then the goal's reads once, and neither again while kept");
        rows[0].QueryParametersJson.Should().Contain("glucose_statistics.timeBelow over 14 days").And.NotContain("timeInRangePercent");
        rows[1].QueryParametersJson.Should().Contain("glucose_statistics.timeInRangePercent over 14 days");
    }

    [Fact]
    public async Task Goals_stay_judged_on_the_pair_they_were_read_as_while_a_keep_is_read_again()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(60)));
        var rule = Rule("glucose_statistics", "timeBelow", 14, FlagRuleComparison.Above, 4);
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);
        await GoalsJudgedAsync(harness, [rule], [person], _ => [goal]);
        // Past the refresh of every keep's life, and inside the shortest life.
        harness.Time.Advance(FlagFactEvaluator.PeriodKeep * FlagFactEvaluator.RefreshAfter);
        // The rule's own read keeps the days to now again. Nothing has read the days before back from it yet.
        await RulesPassAsync(harness, [rule], [person]);
        await harness.Reads.WhenIdleAsync();

        var (during, _) = await GoalsPassAsync(harness, [rule], [person], _ => [goal]);
        await harness.Reads.WhenIdleAsync();
        var (after, _) = await GoalsPassAsync(harness, [rule], [person], _ => [goal]);

        during.Single()!.State.Should().Be(TenantOverviewGoalsState.Judged, "a keep's refresh does not turn the goals back to pending");
        var held = during.Single()!.Goals.Single().Progress!;
        held.Period.To.Should().Be(Start, "the pair read at one instant serves until both are read again");
        held.PreviousPeriod.To.Should().Be(held.Period.From);
        after.Single()!.State.Should().Be(TenantOverviewGoalsState.Judged);
        var read = after.Single()!.Goals.Single().Progress!;
        read.Period.To.Should().BeAfter(Start, "the days before were read back from the new instant");
        read.PreviousPeriod.To.Should().Be(read.Period.From);
    }

    [Fact]
    public async Task Goals_stay_judged_on_every_poll_across_the_refresh_of_their_own_keeps()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(60)));
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);
        await GoalsJudgedAsync(harness, NoRules, [person], _ => [goal]);
        var states = new List<TenantOverviewGoalsState>();

        for (var minute = 0; minute < 30; minute++)
        {
            harness.Time.Advance(TimeSpan.FromMinutes(1));
            states.Add((await GoalsPassAsync(harness, NoRules, [person], _ => [goal])).Goals.Single()!.State);
            await harness.Reads.WhenIdleAsync();
        }

        states.Should().OnlyContain(s => s == TenantOverviewGoalsState.Judged);
    }
}
