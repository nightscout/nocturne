using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary><see cref="AlertRuleLimits"/>: the largest rule a request may save or replay.</summary>
[Trait("Category", "Unit")]
public class AlertRuleLimitsTests
{
    private static string AnyOf(IEnumerable<string> conditions) =>
        $$"""{"schema_version":2,"operator":"or","conditions":[{{string.Join(',', conditions)}}]}""";

    private static string Thresholds(int count) => AnyOf(Enumerable.Range(0, count)
        .Select(i => $$$"""{"type":"threshold","threshold":{"operator":"<","value":{{{40 + i}}}}}"""));

    private static string States(int count) => AnyOf(Enumerable.Range(0, count)
        .Select(i => $$$"""{"type":"state_span_active","state_span_active":{"category":"Illness","state":"s{{{i}}}","is_active":true}}"""));

    private static string? Refusal(string body, string? autoResolve = null) =>
        AlertRuleLimits.Refusal(AlertConditionType.Composite, body, autoResolve);

    [Fact]
    public void A_rule_holds_its_most_conditions_and_no_more()
    {
        Refusal(Thresholds(AlertRuleLimits.MaxConditions)).Should().BeNull();
        Refusal(Thresholds(AlertRuleLimits.MaxConditions + 1)).Should().Contain("conditions");
    }

    [Fact]
    public void The_auto_resolve_tree_counts_with_the_body()
    {
        var autoResolve = """{"schema_version":2,"type":"threshold","threshold":{"operator":">","value":90}}""";

        Refusal(Thresholds(AlertRuleLimits.MaxConditions - 1), autoResolve).Should().BeNull();
        Refusal(Thresholds(AlertRuleLimits.MaxConditions), autoResolve).Should().Contain("conditions");
    }

    [Fact]
    public void A_rule_names_its_most_states_and_no_more()
    {
        Refusal(States(AlertRuleLimits.MaxStates)).Should().BeNull();
        Refusal(States(AlertRuleLimits.MaxStates + 1)).Should().Contain("states");
    }

    [Fact]
    public void A_tree_longer_than_the_limit_is_refused_and_not_kept()
    {
        Refusal("{}".PadRight(AlertRuleLimits.MaxTreeLength)).Should().BeNull();
        Refusal("{}".PadRight(AlertRuleLimits.MaxTreeLength + 1)).Should().Contain("characters");
        Refusal("{}", "{}".PadRight(AlertRuleLimits.MaxTreeLength + 1)).Should().Contain("characters");
    }

    [Fact]
    public async Task A_dry_run_or_firing_search_of_a_larger_rule_is_a_bad_request()
    {
        var service = new Mock<IAlertReplayService>();
        var controller = new AlertReplayController(service.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        var rule = new ReplayRuleDefinition(
            null, "Low", AlertConditionType.Composite, States(AlertRuleLimits.MaxStates + 1), AlertRuleSeverity.Warning,
            AllowThroughDnd: false, AutoResolveEnabled: false, AutoResolveParams: null);

        var dryRun = await controller.ReplayDryRun(new AlertReplayDryRunRequest(null, null, rule), CancellationToken.None);
        var firings = await controller.FindFirings(new AlertFiringSearchRequest(rule), CancellationToken.None);

        dryRun.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        firings.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public void A_stored_rule_past_the_limits_is_still_read()
    {
        var stored = Thresholds(3_000);
        stored.Length.Should().BeGreaterThan(RuleTextCache<string, int>.MaxLength);

        RuleTrees.Leaves(AlertConditionType.Composite, stored).Should().HaveCount(3_000);
    }

    [Fact]
    public void Kept_rules_stay_inside_the_total_length()
    {
        var cache = new RuleTextCache<string, int>(text => text.Length);
        var fits = RuleTextCache<string, int>.MaxTotalLength / RuleTextCache<string, int>.MaxLength;
        string Text(int i) => i.ToString().PadRight(RuleTextCache<string, int>.MaxLength);

        for (var i = 0; i < fits; i++)
            cache.Keep(Text(i), i);
        cache.Count.Should().Be(fits);

        cache.Keep(Text(fits), fits);
        cache.Count.Should().Be(1);
        cache.TryGetValue(Text(fits), out _).Should().BeTrue();

        cache.Keep(Text(0) + "x", 0);
        cache.Count.Should().Be(1);
    }

    [Fact]
    public void Kept_rules_stay_inside_the_number_of_entries()
    {
        var cache = new RuleTextCache<string, int>(text => text.Length);
        for (var i = 0; i <= RuleTextCache<string, int>.MaxEntries; i++)
            cache.Keep(i.ToString(), i);

        cache.Count.Should().Be(1);
    }

    private static string Snooze(string conditions) =>
        $$$"""{"snooze":{"smartSnooze":true,"conditions":[{{{conditions}}}]}}""";

    private static string SnoozeStates(int count) => Snooze(string.Join(',', Enumerable.Range(0, count)
        .Select(i => $$$"""{"schema_version":2,"type":"state_span_active","state_span_active":{"category":"Illness","state":"s{{{i}}}","is_active":true}}""")));

    [Fact]
    public void The_snooze_conditions_have_the_limits_of_a_tree()
    {
        AlertRuleLimits.SnoozeRefusal(null).Should().BeNull();
        AlertRuleLimits.SnoozeRefusal("{}").Should().BeNull();
        AlertRuleLimits.SnoozeRefusal(Snooze("""{"type":"iob","type":"cob"}""")).Should().Contain("twice");
        AlertRuleLimits.SnoozeRefusal(SnoozeStates(AlertRuleLimits.MaxStates)).Should().BeNull();
        AlertRuleLimits.SnoozeRefusal(SnoozeStates(AlertRuleLimits.MaxStates + 1)).Should().Contain("states");
        AlertRuleLimits.SnoozeRefusal(Snooze("{}".PadRight(AlertRuleLimits.MaxTreeLength))).Should().Contain("characters");
    }
}
