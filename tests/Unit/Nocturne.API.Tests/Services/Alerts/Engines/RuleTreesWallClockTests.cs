using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Engines;

/// <summary><see cref="RuleTrees.ReferencesWallClock"/>: which rules the sweep evaluates on the clock.</summary>
[Trait("Category", "Unit")]
public class RuleTreesWallClockTests
{
    [NativeTheory]
    [InlineData(AlertConditionType.SignalLoss, """{"schema_version": 2, "timeout_minutes": 15}""")]
    [InlineData(AlertConditionType.Staleness, """{"schema_version": 2, "operator": ">", "minutes": 20}""")]
    [InlineData(AlertConditionType.TrackerAge, "not json")]
    public void Wall_clock_root_is_selected_without_parsing(AlertConditionType type, string conditionParams) =>
        RuleTrees.ReferencesWallClock(Rule(type, conditionParams)).Should().BeTrue();

    [NativeFact]
    public void Reading_driven_root_is_not_selected() =>
        RuleTrees.ReferencesWallClock(
                Rule(AlertConditionType.Threshold, """{"schema_version": 2, "operator": "<", "value": 70}"""))
            .Should().BeFalse();

    [NativeTheory]
    [InlineData("""{"type": "signal_loss", "signal_loss": {"timeout_minutes": 15}}""")]
    [InlineData("""{"type": "not", "not": {"child": {"type": "staleness", "staleness": {"operator": ">", "minutes": 5}}}}""")]
    [InlineData("""{"type": "sustained", "sustained": {"minutes": 10, "child": {"type": "loop_stale", "loop_stale": {"operator": ">", "minutes": 30}}}}""")]
    public void Wall_clock_leaf_anywhere_in_the_tree_is_selected(string child)
    {
        var tree = """{"schema_version": 2, "operator": "and", "conditions": [{"type": "threshold", "threshold": {"operator": "<", "value": 70}}, """
                   + child + "]}";

        RuleTrees.ReferencesWallClock(Rule(AlertConditionType.Composite, tree)).Should().BeTrue();
    }

    [NativeFact]
    public void Tree_of_reading_driven_leaves_and_calendar_gates_is_not_selected()
    {
        const string tree = """
            {"schema_version": 2, "operator": "and", "conditions": [
              {"type": "threshold", "threshold": {"operator": "<", "value": 70}},
              {"type": "time_of_day", "time_of_day": {"from": "22:00", "to": "06:00", "timezone": null}},
              {"type": "sustained", "sustained": {"minutes": 15, "child": {"type": "iob", "iob": {"operator": ">", "value": 2}}}}
            ]}
            """;

        RuleTrees.ReferencesWallClock(Rule(AlertConditionType.Composite, tree)).Should().BeFalse();
    }

    [NativeTheory]
    [InlineData("not json")]
    [InlineData("null")]
    public void Unparseable_container_is_not_selected(string conditionParams) =>
        RuleTrees.ReferencesWallClock(Rule(AlertConditionType.Composite, conditionParams))
            .Should().BeFalse();

    [NativeTheory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Wall_clock_leaf_in_the_auto_resolve_tree_counts_while_auto_resolve_is_enabled(
        bool autoResolveEnabled, bool expected)
    {
        var rule = Rule(AlertConditionType.Threshold, """{"schema_version": 2, "operator": "<", "value": 70}""") with
        {
            AutoResolveEnabled = autoResolveEnabled,
            AutoResolveParams = """{"schema_version": 2, "type": "staleness", "staleness": {"operator": ">", "minutes": 20}}""",
        };

        RuleTrees.ReferencesWallClock(rule).Should().Be(expected);
    }

    /// <summary>
    /// A rule that reads an unknown root as known moves when its reading goes stale
    /// (docs/alerts/engine-semantics.md §5.1); under <c>hold</c> it need not be swept.
    /// </summary>
    [NativeTheory]
    [InlineData(AlertRuleOnUnknown.Hold, false)]
    [InlineData(AlertRuleOnUnknown.Met, true)]
    [InlineData(AlertRuleOnUnknown.NotMet, true)]
    public void A_glucose_leaf_is_selected_when_the_rule_reads_unknown_as_known(string onUnknown, bool expected)
    {
        var rule = Rule(AlertConditionType.Threshold, """{"schema_version": 2, "operator": "<", "value": 70}""") with
        {
            OnUnknown = onUnknown,
        };

        RuleTrees.ReferencesWallClock(rule).Should().Be(expected);
        RuleTrees.WaitsForNextChange(rule).Should().Be(expected, "it reads only glucose");
    }

    /// <summary>
    /// The sweep may wait for the next change of a wall-clock rule only when nothing but the clock and an
    /// announced write moves what it reads (docs/alerts/engine-semantics.md §5.3).
    /// </summary>
    [NativeTheory]
    [InlineData("""{"type": "loop_stale", "loop_stale": {"operator": ">", "minutes": 30}}""", true)]
    [InlineData("""{"type": "iob", "iob": {"operator": "<", "value": 0.5}}""", false)]
    [InlineData("""{"type": "reservoir", "reservoir": {"operator": "<", "value": 10}}""", false)]
    [InlineData("""{"type": "predicted", "predicted": {"operator": "<", "value": 55, "within_minutes": 30}}""", false)]
    public void A_wall_clock_rule_over_a_fact_that_moves_by_itself_does_not_wait_for_its_next_change(string other, bool waits)
    {
        RuleTrees.ClearCache();
        var rule = Rule(
            AlertConditionType.Composite,
            """{"schema_version": 2, "operator": "or", "conditions": [{"type": "signal_loss", "signal_loss": {"timeout_minutes": 15}}, """ + other + "]}");

        RuleTrees.ReferencesWallClock(rule).Should().BeTrue();
        RuleTrees.WaitsForNextChange(rule).Should().Be(waits);
    }

    /// <summary>A rule keeps its auto-resolve tree while auto-resolve is off, so the switch alone changes what it reads.</summary>
    [NativeFact]
    public void The_kept_answers_of_a_rule_follow_its_auto_resolve_switch()
    {
        RuleTrees.ClearCache();
        const string iob = """{"schema_version": 2, "type": "iob", "iob": {"operator": "<", "value": 0.5}}""";
        const string stale = """{"schema_version": 2, "type": "staleness", "staleness": {"operator": ">", "minutes": 20}}""";
        var signalLoss = Rule(AlertConditionType.SignalLoss, """{"schema_version": 2, "timeout_minutes": 15}""") with { AutoResolveParams = iob };
        var belowTarget = Rule(
            AlertConditionType.Threshold, """{"schema_version": 2, "operator": "<", "value_from": {"fact": "target_low"}}""")
            with
        { AutoResolveParams = stale, AutoResolveEnabled = true };

        RuleTrees.Reads(signalLoss).Should().NotContain(ContextFactWrites.Insulin);
        RuleTrees.WaitsForNextChange(signalLoss).Should().BeTrue();
        RuleTrees.FollowsTargetRange(belowTarget).Should().BeFalse("the staleness puts it on the wall clock");

        var resolving = signalLoss with { AutoResolveEnabled = true };
        RuleTrees.Reads(resolving).Should().Contain(ContextFactWrites.Insulin);
        RuleTrees.WaitsForNextChange(resolving).Should().BeFalse("insulin on board decays with no write");
        RuleTrees.FollowsTargetRange(belowTarget with { AutoResolveEnabled = false }).Should().BeTrue();
    }

    private static AlertRuleSnapshot Rule(AlertConditionType type, string conditionParams) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "rule", type, conditionParams,
            AlertRuleSeverity.Warning, "{}", 0, false, null);
}
