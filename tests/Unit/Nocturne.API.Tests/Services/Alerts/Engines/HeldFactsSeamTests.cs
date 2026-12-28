using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Engines;

[Trait("Category", "Unit")]
public class HeldFactsSeamTests
{
    private static readonly DateTime T0 = new(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>The stored facts decide whether a held rule's notice is given and what it says is missing.</summary>
    [NativeFact]
    public async Task A_hold_that_loses_more_data_keeps_its_start_and_names_what_it_waits_for_now()
    {
        var rule = new AlertRule
        {
            Id = Guid.Parse("00000000-0000-0000-0000-0000000000a8"),
            Name = "low with insulin",
            ConditionType = AlertConditionType.Composite,
            ConditionParams =
                """{"schema_version":2,"operator":"and","conditions":[{"type":"threshold","threshold":{"operator":"<","value":70}},{"type":"iob","iob":{"operator":">","value":1}}]}""",
        };
        var time = new ManualTimeProvider();
        var store = new InMemoryTrackerRepository([rule]);
        async Task<(DateTime?, string?)> HeldAtAsync(DateTime at, bool reading)
        {
            time.SetUtcNow(at);
            await EngineTestHarness.BuildRustEngine(time, store).EvaluateRuleAsync(
                new AlertRuleSnapshot(
                    rule.Id, EngineTestHarness.TenantId, rule.Name, rule.ConditionType, rule.ConditionParams,
                    AlertRuleSeverity.Warning, "{}", 0, false, null),
                new SensorContext
                {
                    LatestValue = reading ? 60 : null,
                    LatestTimestamp = reading ? at : null,
                    TrendRate = null,
                    LastReadingAt = reading ? at : null,
                },
                AlertEngineOptions.Default, CancellationToken.None);
            var state = await store.GetTrackerStateAsync(rule.Id);
            return (state!.HeldSince, state.HeldFacts);
        }

        (await HeldAtAsync(T0, reading: true)).Should().Be(((DateTime?)T0, "insulin:absent"));
        (await HeldAtAsync(T0.AddMinutes(5), reading: false)).Should().Be(((DateTime?)T0, "glucose:absent,insulin:absent"));
    }

    [NativeFact]
    public async Task A_rule_held_by_a_run_that_starts_ahead_of_the_clock_waits_for_no_named_fact()
    {
        var rule = new AlertRule
        {
            Id = Guid.Parse("00000000-0000-0000-0000-0000000000a9"),
            Name = "low for 10 minutes",
            ConditionType = AlertConditionType.Sustained,
            ConditionParams =
                """{"schema_version":2,"minutes":10,"child":{"type":"threshold","threshold":{"operator":"<","value":70}}}""",
        };
        var time = new ManualTimeProvider();
        time.SetUtcNow(T0);
        var store = new InMemoryTrackerRepository([rule]);
        await store.Timers.SetFirstTrueAsync(rule.Id, "sustained", T0.AddMinutes(30), CancellationToken.None);

        await EngineTestHarness.BuildRustEngine(time, store).EvaluateRuleAsync(
            new AlertRuleSnapshot(
                rule.Id, EngineTestHarness.TenantId, rule.Name, rule.ConditionType, rule.ConditionParams,
                AlertRuleSeverity.Warning, "{}", 0, false, null),
            new SensorContext { LatestValue = 60, LatestTimestamp = T0, TrendRate = null, LastReadingAt = T0 },
            AlertEngineOptions.Default, CancellationToken.None);

        var state = (await store.GetTrackerStateAsync(rule.Id))!;
        var hold = AlertHold.Of(new HeldRuleState(rule.Id, state.HeldSince!.Value, state.UpdatedAt, state.HeldFacts, state.State));
        hold.Since.Should().Be(T0);
        hold.Facts.Should().BeEmpty();
    }
}
