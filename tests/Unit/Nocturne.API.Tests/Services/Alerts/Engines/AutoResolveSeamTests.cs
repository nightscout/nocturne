using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Tests.Services.BackgroundServices;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Engines;

/// <summary>
/// <see cref="IAlertEvaluationEngine.EvaluateAutoResolveAsync"/>, the sweep's auto-resolve: it
/// closes the open excursion with reason auto only when the tree holds.
/// </summary>
public class AutoResolveSeamTests
{
    private static readonly Guid RuleId = Guid.Parse("00000000-0000-0000-0000-0000000000e1");
    private static readonly DateTime T0 = new(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);

    private static AlertRule Rule(bool autoResolveEnabled = true) => new()
    {
        Id = RuleId,
        Name = "low",
        ConditionType = AlertConditionType.Threshold,
        ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
        AutoResolveEnabled = autoResolveEnabled,
        AutoResolveParams = """{"schema_version":2,"type":"threshold","threshold":{"operator":">","value":80}}""",
    };

    private static AlertRuleSnapshot Snapshot(AlertRule rule) => new(
        rule.Id, EngineTestHarness.TenantId, rule.Name, rule.ConditionType, rule.ConditionParams,
        AlertRuleSeverity.Warning, "{}", 0, rule.AutoResolveEnabled, rule.AutoResolveParams);

    private static SensorContext Glucose(decimal value) => new()
    {
        LatestValue = value,
        LatestTimestamp = T0,
        TrendRate = null,
        LastReadingAt = T0,
    };

    private static (IAlertEvaluationEngine Engine, InMemoryTrackerRepository Repository) Build(AlertRule rule)
    {
        var time = new ManualTimeProvider();
        time.SetUtcNow(T0);
        var repository = new InMemoryTrackerRepository([rule]);
        return (EngineTestHarness.BuildRustEngine(time, repository), repository);
    }

    [NativeFact]
    public async Task Closes_the_open_excursion_when_the_tree_holds()
    {
        var rule = Rule();
        var (engine, repository) = Build(rule);
        var opened = await engine.EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        var resolved = await engine.EvaluateAutoResolveAsync(Snapshot(rule), Glucose(100), CancellationToken.None);

        resolved.Should().Be(new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, opened.Transition.ExcursionId, ExcursionCloseReason.AutoResolve, T0));
        var state = await repository.GetTrackerStateAsync(RuleId);
        state.Should().BeEquivalentTo(new { State = "idle", ActiveExcursionId = (Guid?)null });
    }

    [NativeFact]
    public async Task Leaves_the_excursion_open_when_the_tree_does_not_hold()
    {
        var rule = Rule();
        var (engine, repository) = Build(rule);
        var opened = await engine.EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        var resolved = await engine.EvaluateAutoResolveAsync(Snapshot(rule), Glucose(65), CancellationToken.None);

        resolved.Type.Should().Be(ExcursionTransitionType.None);
        (await repository.GetTrackerStateAsync(RuleId))!.ActiveExcursionId.Should().Be(opened.Transition.ExcursionId);
    }

    [NativeFact]
    public async Task Does_nothing_when_auto_resolve_is_disabled()
    {
        var rule = Rule(autoResolveEnabled: false);
        var (engine, repository) = Build(rule);
        await engine.EvaluateRuleAsync(Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        var resolved = await engine.EvaluateAutoResolveAsync(Snapshot(rule), Glucose(100), CancellationToken.None);

        resolved.Type.Should().Be(ExcursionTransitionType.None);
        (await repository.GetTrackerStateAsync(RuleId))!.State.Should().Be("active");
    }

    [NativeFact]
    public async Task Does_nothing_without_an_open_excursion()
    {
        var rule = Rule();
        var (engine, repository) = Build(rule);

        var resolved = await engine.EvaluateAutoResolveAsync(Snapshot(rule), Glucose(100), CancellationToken.None);

        resolved.Type.Should().Be(ExcursionTransitionType.None);
        (await repository.GetTrackerStateAsync(RuleId)).Should().BeNull();
    }

    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-0000000000e2");

    /// <summary>Resolves while <see cref="Other"/> is not firing, or while glucose is above 80.</summary>
    private static readonly string WhileOtherIsQuiet =
        """{"schema_version":2,"type":"composite","composite":{"operator":"or","conditions":[NODE,{"type":"threshold","threshold":{"operator":">","value":80}}]}}"""
            .Replace("NODE", AlertStateTrees.NotFiring(Other).Replace("\"schema_version\":2,", ""));

    private static AlertRule ReadingOther()
    {
        var rule = Rule();
        rule.AutoResolveParams = WhileOtherIsQuiet;
        return rule;
    }

    [NativeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_tree_that_reads_a_deleted_rule_never_resolves_with_a_reading_or_in_the_sweep(bool deleted)
    {
        var rule = ReadingOther();
        var (engine, _) = Build(rule);
        SensorContext At(decimal glucose) =>
            Glucose(glucose) with { DeletedAlertRules = deleted ? new HashSet<Guid> { Other } : new HashSet<Guid>() };

        var opened = await engine.EvaluateRuleAsync(Snapshot(rule), At(60), AlertEngineOptions.Default, CancellationToken.None);

        opened.Transition.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        opened.AutoResolved.Should().Be(!deleted);
        if (!deleted)
            return;
        (await engine.HoldsAsync(Snapshot(rule), At(60), CancellationToken.None)).Should().BeTrue();
        (await engine.EvaluateAutoResolveAsync(Snapshot(rule), At(100), CancellationToken.None))
            .Type.Should().Be(ExcursionTransitionType.None, "no part of the tree is used");
        (await engine.EvaluateRuleAsync(Snapshot(rule), At(60), AlertEngineOptions.Default, CancellationToken.None))
            .Transition.Type.Should().Be(ExcursionTransitionType.ExcursionContinues);
    }

    [NativeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Snooze_conditions_that_read_a_deleted_rule_do_not_hold(bool deleted)
    {
        var rule = Rule();
        rule.ClientConfiguration = AlertStateTrees.Snoozing(Other);
        var (engine, _) = Build(rule);

        var holds = await engine.EvaluateSnoozeAsync(
            RuleId, SmartSnoozeConditions.StoredConditions(rule.ClientConfiguration)!.Value,
            Glucose(60) with { DeletedAlertRules = deleted ? new HashSet<Guid> { Other } : new HashSet<Guid>() },
            CancellationToken.None);

        holds.Should().Be(!deleted);
    }

    [NativeFact]
    public async Task A_rule_that_waits_for_its_re_arm_opens_nothing_when_the_deleted_rules_cannot_be_read()
    {
        var rule = ReadingOther();
        var (engine, repository) = Build(rule);
        (await engine.EvaluateRuleAsync(Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None))
            .AutoResolved.Should().BeTrue();
        var unread = Glucose(60) with { DeletedAlertRules = new HashSet<Guid> { Other }, DeletedAlertRulesUnread = true };

        var evaluated = await engine.EvaluateRuleAsync(Snapshot(rule), unread, AlertEngineOptions.Default, CancellationToken.None);

        evaluated.Transition.Type.Should().Be(ExcursionTransitionType.None);
        (await repository.GetTrackerStateAsync(RuleId))!.AwaitingRearm.Should().BeTrue();
    }
}
