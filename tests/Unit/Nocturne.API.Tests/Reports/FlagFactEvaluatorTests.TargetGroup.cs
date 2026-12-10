using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.Identity;
using Npgsql;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// A person's target group is part of the key of every keep, so a judging reads it when it first looks for a keep, once,
/// and not at all when every condition is judged on the overview's own reads.
/// </summary>
public partial class FlagFactEvaluatorTests
{
    private static readonly FlagRule LiveRule = Rule("current_status", "hoursSinceReading", null, FlagRuleComparison.Above, 2);
    private static readonly FlagRule PeriodRule = Rule("glucose_statistics", "timeBelow", 14, FlagRuleComparison.Above, 4);
    private static readonly FlagRule SnapshotRule = Rule("device_status", "sensorAgeHours", null, FlagRuleComparison.Above, 240);

    [Fact]
    public async Task A_judging_whose_conditions_are_all_judged_on_the_overviews_own_reads_reads_no_target_group()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(1), LatestAge: TimeSpan.FromHours(3)));
        harness.CountReadsAsRequest();

        var (reasons, pending) = await RulesPassAsync(harness, [LiveRule], [person]);

        reasons.Single().Should().ContainSingle("the reading is three hours old, so the live condition is judged");
        pending.Should().Be(0);
        harness.TargetGroupReads.Should().Be(0);
    }

    [Fact]
    public async Task A_judging_that_reaches_a_keep_reads_the_target_group_once_whatever_the_number_of_keeps_it_judges()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(15), LatestAge: TimeSpan.FromHours(3)), Devices);
        IReadOnlyList<FlagRule> rules = [LiveRule, PeriodRule, SnapshotRule];
        harness.CountReadsAsRequest();

        await RulesPassAsync(harness, rules, [person]);
        await harness.Reads.WhenIdleAsync();

        harness.TargetGroupReads.Should().Be(1, "one read serves the keeps of both rules, and the background reads the pass started are not counted");
    }

    [Fact]
    public async Task A_judging_that_reaches_a_keep_after_the_keeps_are_hot_still_reads_the_target_group_once()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(15)));
        await RulesJudgedAsync(harness, [PeriodRule], [person]);
        harness.CountReadsAsRequest();
        var before = harness.TargetGroupReads;

        var (reasons, pending) = await RulesPassAsync(harness, [PeriodRule], [person]);

        pending.Should().Be(0, "the keep is hot");
        reasons.Single().Should().NotBeEmpty();
        (harness.TargetGroupReads - before).Should().Be(1, "the keep is found under a key that holds the group");
    }

    [Fact]
    public async Task A_goal_and_a_rule_in_one_judging_read_the_target_group_once_between_them()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);

        await GoalsPassAsync(harness, [PeriodRule], [person], _ => [goal]);
        await harness.Reads.WhenIdleAsync();

        harness.TargetGroupReads.Should().Be(1, "the rule's keep and the goal's pair of keeps share the read");
    }

    [Fact]
    public async Task A_goal_alone_reads_the_target_group_once_for_both_of_its_periods()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(30)));
        var goal = GoalOn("timeBelow", GoalComparison.AtMost, 4);

        await GoalsPassAsync(harness, NoRules, [person], _ => [goal]);
        await harness.Reads.WhenIdleAsync();

        harness.TargetGroupReads.Should().Be(1);
    }

    [Fact]
    public async Task A_person_with_nothing_open_reads_no_target_group()
    {
        var harness = new Harness();
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(15)));

        await GoalsPassAsync(harness, NoRules, [person], _ => []);

        harness.TargetGroupReads.Should().Be(0);
    }

    [Fact]
    public async Task A_target_group_read_that_fails_fails_the_judging_for_the_caller_to_handle_and_a_live_only_judging_is_unaffected()
    {
        var harness = new Harness { TargetGroupFails = true };
        var person = harness.Follow(new Person(Pattern, TimeSpan.FromDays(15), LatestAge: TimeSpan.FromHours(3)));
        harness.CountReadsAsRequest();

        var live = await RulesPassAsync(harness, [LiveRule], [person]);
        var readsOfLive = harness.TargetGroupReads;
        var keep = () => RulesPassAsync(harness, [LiveRule, PeriodRule], [person]);

        live.Reasons.Single().Should().ContainSingle();
        readsOfLive.Should().Be(0);
        await keep.Should().ThrowAsync<NpgsqlException>();
    }
}
