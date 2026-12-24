using Nocturne.Alerts.Corpus;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Tests.Services.Alerts;

public partial class SensorContextEnricherTests
{
    private static AlertRuleSnapshot SpanRule(
        StateSpanCategory category, bool isActive, int? forMinutes = null, string? state = null)
    {
        var stateJson = state is null ? "" : $",\"state\":\"{state}\"";
        var forJson = forMinutes is { } minutes ? $",\"for_minutes\":{minutes}" : "";
        return MakeRule(AlertConditionType.StateSpanActive,
            $"{{\"schema_version\":2,\"category\":\"{category}\"{stateJson},\"is_active\":{(isActive ? "true" : "false")}{forJson}}}");
    }

    private static StateSpan SpanOf(StateSpanCategory category, DateTime start, DateTime? end = null, string state = "Running") =>
        new() { Category = category, State = state, StartTimestamp = start, EndTimestamp = end };

    private async Task<bool?> AnswerAtAsync(AlertRuleSnapshot rule, DateTime? replayAt = null)
    {
        var enriched = replayAt is { } at
            ? await BuildEnricher().EnrichAsOfAsync(BaseContext(), [rule], at, sensorReports: null, CancellationToken.None)
            : await EnrichedAsync(rule);
        var evaluation = await EvaluatedAsync(rule, enriched);
        if (evaluation.ConditionUnknown)
            evaluation.Transition.Type.Should().Be(ExcursionTransitionType.None);
        return evaluation.ConditionUnknown ? null : evaluation.ConditionMet;
    }

    [NativeTheory]
    [InlineData(StateSpanCategory.Exercise, -1, true)]
    [InlineData(StateSpanCategory.Exercise, 0, true)]
    [InlineData(StateSpanCategory.Exercise, 1, null)]
    [InlineData(StateSpanCategory.PumpConnectivity, 0, true)]
    [InlineData(StateSpanCategory.PumpConnectivity, 1, null)]
    public async Task An_open_span_past_its_longest_run_is_unknown_for_both_rule_forms(
        StateSpanCategory category, int minutesPast, bool? active)
    {
        SpansStored(SpanOf(category, Now - StateSpanLongestRun.Duration - TimeSpan.FromMinutes(minutesPast)));

        (await AnswerAtAsync(SpanRule(category, isActive: true))).Should().Be(active);
        (await AnswerAtAsync(SpanRule(category, isActive: false))).Should().Be(!active);
    }

    [NativeFact]
    public async Task An_open_span_past_its_longest_run_leaves_the_rules_on_other_states_and_the_pass_decided()
    {
        SpansStored(SpanOf(StateSpanCategory.Exercise, Now.AddHours(-30)));
        var any = SpanRule(StateSpanCategory.Exercise, isActive: false);
        var other = SpanRule(StateSpanCategory.Exercise, isActive: false, state: "Walking");

        var enriched = await BuildEnricher().EnrichAsync(BaseContext(), [any, other], CancellationToken.None);

        (await EvaluatedAsync(any, enriched)).ConditionUnknown.Should().BeTrue();
        (await EvaluatedAsync(other, enriched)).ConditionMet.Should().BeTrue();
        enriched.HasUnreadFacts.Should().BeFalse();
    }

    [NativeFact]
    public async Task A_span_with_an_end_is_active_to_it_however_long()
    {
        SpansStored(SpanOf(StateSpanCategory.Exercise, Now.AddHours(-29), Now.AddHours(1)));

        (await AnswerAtAsync(SpanRule(StateSpanCategory.Exercise, isActive: true))).Should().BeTrue();
    }

    [NativeFact]
    public async Task A_newer_span_that_has_ended_makes_it_known_that_the_open_one_is_over()
    {
        SpansStored(
            SpanOf(StateSpanCategory.Exercise, Now.AddHours(-30)),
            SpanOf(StateSpanCategory.Exercise, Now.AddHours(-3), Now.AddHours(-2), state: "Walking"));

        (await AnswerAtAsync(SpanRule(StateSpanCategory.Exercise, isActive: true))).Should().BeFalse();
        (await AnswerAtAsync(SpanRule(StateSpanCategory.Exercise, isActive: false))).Should().BeTrue();
        (await AnswerAtAsync(SpanRule(StateSpanCategory.Exercise, isActive: true, state: "Running"))).Should().BeFalse();
    }

    [NativeFact]
    public async Task An_open_span_within_its_longest_run_is_active_beside_a_newer_one_that_has_ended()
    {
        SpansStored(
            SpanOf(StateSpanCategory.Exercise, Now.AddHours(-5)),
            SpanOf(StateSpanCategory.Exercise, Now.AddHours(-3), Now.AddHours(-2)));

        (await AnswerAtAsync(SpanRule(StateSpanCategory.Exercise, isActive: true))).Should().BeTrue();
    }

    [NativeTheory]
    [InlineData(23, 60, true)]
    [InlineData(23, 24 * 60, false)]
    [InlineData(23, 25 * 60, false)]
    [InlineData(24.01, 24 * 60, null)]
    [InlineData(26, 60, null)]
    [InlineData(26, 25 * 60, null)]
    public async Task A_rule_with_for_minutes_is_never_met_by_an_open_span_past_its_longest_run(
        double hoursAgo, int forMinutes, bool? met)
    {
        SpansStored(SpanOf(StateSpanCategory.Exercise, Now.AddHours(-hoursAgo)));

        (await AnswerAtAsync(SpanRule(StateSpanCategory.Exercise, isActive: true, forMinutes))).Should().Be(met);
    }

    [NativeTheory]
    [InlineData(StateSpanCategory.Illness)]
    [InlineData(StateSpanCategory.Travel)]
    [InlineData(StateSpanCategory.Override)]
    public async Task A_state_a_person_ends_answers_both_rule_forms_after_three_weeks(StateSpanCategory category)
    {
        SpansStored(SpanOf(category, Now.AddDays(-21)));

        (await AnswerAtAsync(SpanRule(category, isActive: true))).Should().BeTrue();
        (await AnswerAtAsync(SpanRule(category, isActive: false))).Should().BeFalse();
    }

    [NativeFact]
    public async Task Replay_judges_the_longest_run_at_its_own_instant()
    {
        var start = Now.AddDays(-10);
        SpansStored(SpanOf(StateSpanCategory.Exercise, start));
        var rule = SpanRule(StateSpanCategory.Exercise, isActive: true);

        (await AnswerAtAsync(rule, start.AddHours(-1))).Should().BeFalse();
        (await AnswerAtAsync(rule, start.AddHours(23))).Should().BeTrue();
        (await AnswerAtAsync(rule, start.AddHours(25))).Should().BeNull();
    }

    [NativeFact]
    public async Task An_open_alert_is_held_when_its_span_passes_the_longest_run()
    {
        var rule = SpanRule(StateSpanCategory.PumpConnectivity, isActive: true);
        var engine = EngineAtNow(rule);
        SpansStored(SpanOf(StateSpanCategory.PumpConnectivity, Now.AddHours(-23)));
        var opened = await engine.EvaluateRuleAsync(
            rule, await EnrichedAsync(rule), new AlertEngineOptions(), CancellationToken.None);
        SpansStored(SpanOf(StateSpanCategory.PumpConnectivity, Now.AddHours(-25)));

        var held = await engine.EvaluateRuleAsync(
            rule, await EnrichedAsync(rule), new AlertEngineOptions(), CancellationToken.None);

        opened.Transition.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        held.ConditionUnknown.Should().BeTrue();
        held.Transition.Type.Should().Be(ExcursionTransitionType.None);
    }
}
