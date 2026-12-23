using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Tests.Services.BackgroundServices;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Engines;

/// <summary>
/// An evaluation that loaded a rule before an edit writes nothing decided on the old rule: the
/// edit lands after the evaluation read the rule and the tracker state, and before it takes the
/// rule's transition lock, as an edit on another replica can
/// (docs/alerts/engine-semantics.md §6.3).
/// </summary>
public class StaleRuleDecisionSeamTests
{
    private static readonly Guid RuleId = Guid.Parse("00000000-0000-0000-0000-0000000000f1");
    private static readonly DateTime T0 = new(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Both trees hold at 60 mg/dL, so an auto-resolve closes an active excursion and holds.</summary>
    private static AlertRule Rule() => new()
    {
        Id = RuleId,
        Name = "low",
        ConditionType = AlertConditionType.Threshold,
        ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
        AutoResolveEnabled = true,
        AutoResolveParams = """{"schema_version":2,"type":"threshold","threshold":{"operator":"<","value":90}}""",
    };

    private static AlertRuleSnapshot Snapshot(AlertRule rule) => new(
        rule.Id, EngineTestHarness.TenantId, rule.Name, rule.ConditionType, rule.ConditionParams,
        AlertRuleSeverity.Warning, "{}", 0, rule.AutoResolveEnabled, rule.AutoResolveParams,
        EnabledAt: rule.EnabledAt);

    private static SensorContext Glucose(decimal value) => new()
    {
        LatestValue = value,
        LatestTimestamp = T0,
        TrendRate = null,
        LastReadingAt = T0,
    };

    private static void EditAutoResolve(AlertRule rule) =>
        rule.AutoResolveParams = """{"schema_version":2,"type":"threshold","threshold":{"operator":"<","value":50}}""";

    private sealed record Fixture(
        IAlertEvaluationEngine Engine, InMemoryTrackerRepository Store, Guid ExcursionId, ManualTimeProvider Time);

    /// <summary>An engine over a rule with an active excursion, whose edit lands at the first transition lock.</summary>
    private static async Task<Fixture> BuildAsync(AlertRule rule, Action<AlertRule> edit, ExcursionAnswer? answer = null)
    {
        var time = new ManualTimeProvider();
        time.SetUtcNow(T0);
        var store = new InMemoryTrackerRepository([rule]);
        var excursion = await store.CreateExcursionAsync(RuleId, T0.AddMinutes(-5), null, null);
        await store.UpsertTrackerStateAsync(new AlertTrackerState
        {
            AlertRuleId = RuleId,
            State = "active",
            ActiveExcursionId = excursion.Id,
            UpdatedAt = T0.AddMinutes(-5),
            Answer = answer,
        });

        var repository = new EditAtLockRepository(store, async () =>
        {
            edit(rule);
            if (await store.GetTrackerStateAsync(RuleId) is { AwaitingRearm: true } held)
                held.AwaitingRearm = false;
        });
        return new Fixture(EngineTestHarness.BuildRustEngine(time, repository), store, excursion.Id, time);
    }

    [NativeFact]
    public async Task A_pre_edit_evaluation_sets_no_hold()
    {
        var rule = Rule();
        var preEdit = Snapshot(rule);
        var fixture = await BuildAsync(rule, EditAutoResolve);

        var evaluation = await fixture.Engine.EvaluateRuleAsync(
            preEdit, Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.AutoResolved.Should().BeFalse();
        await ShouldStayActiveAsync(fixture);
    }

    /// <summary>
    /// What an unknown root means and how old a reading may be are part of what a decision is made
    /// against, so a decision taken before either changed is dropped.
    /// </summary>
    [NativeTheory]
    [InlineData("on_unknown")]
    [InlineData("glucose freshness")]
    public async Task A_pre_edit_evaluation_of_a_changed_reading_of_unknown_sets_no_hold(string field)
    {
        var rule = Rule();
        var preEdit = Snapshot(rule);
        var fixture = await BuildAsync(rule, r =>
        {
            if (field == "on_unknown")
                r.OnUnknown = AlertRuleOnUnknown.NotMet;
            else
                r.GlucoseFreshnessMinutes = 30;
        });

        var evaluation = await fixture.Engine.EvaluateRuleAsync(
            preEdit, Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.AutoResolved.Should().BeFalse();
        await ShouldStayActiveAsync(fixture);
    }

    [NativeFact]
    public async Task A_pre_edit_sweep_auto_resolve_sets_no_hold()
    {
        var rule = Rule();
        var preEdit = Snapshot(rule);
        var fixture = await BuildAsync(rule, EditAutoResolve);

        var resolved = await fixture.Engine.EvaluateAutoResolveAsync(preEdit, Glucose(60), CancellationToken.None);

        resolved.Type.Should().Be(ExcursionTransitionType.None);
        await ShouldStayActiveAsync(fixture);
    }

    [NativeFact]
    public async Task A_close_before_a_disable_is_dropped()
    {
        var rule = Rule();
        var preEdit = Snapshot(rule);
        var fixture = await BuildAsync(rule, r => r.IsEnabled = false);

        var resolved = await fixture.Engine.EvaluateAutoResolveAsync(preEdit, Glucose(60), CancellationToken.None);

        resolved.Type.Should().Be(ExcursionTransitionType.None);
        await ShouldStayActiveAsync(fixture);
    }

    /// <summary>A rule turned off and on again is a new enablement, which a decision made before it does not hold.</summary>
    [NativeFact]
    public async Task A_close_before_a_re_enable_is_dropped()
    {
        var rule = Rule();
        rule.EnabledAt = T0.AddHours(-1);
        var preEdit = Snapshot(rule);
        var fixture = await BuildAsync(rule, r => r.EnabledAt = T0);

        var resolved = await fixture.Engine.EvaluateAutoResolveAsync(preEdit, Glucose(60), CancellationToken.None);

        resolved.Type.Should().Be(ExcursionTransitionType.None);
        await ShouldStayActiveAsync(fixture);
    }

    [NativeFact]
    public async Task An_evaluation_of_the_current_rule_sets_the_hold()
    {
        var rule = Rule();
        var fixture = await BuildAsync(rule, _ => { });

        var evaluation = await fixture.Engine.EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.AutoResolveTransition.Should().Be(new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, fixture.ExcursionId, ExcursionCloseReason.AutoResolve, T0));
        var state = await fixture.Store.GetTrackerStateAsync(RuleId);
        state.Should().BeEquivalentTo(new { State = "idle", ActiveExcursionId = (Guid?)null, AwaitingRearm = true });
        (await fixture.Store.GetExcursionAsync(fixture.ExcursionId))!.EndedAt.Should().Be(T0);
    }

    [NativeFact]
    public async Task The_sweep_resolves_an_acknowledged_alert_once_its_sustained_auto_resolve_has_held_long_enough()
    {
        var rule = Rule();
        rule.AutoResolveParams =
            """{"schema_version":2,"type":"sustained","sustained":{"minutes":5,"child":{"type":"threshold","threshold":{"operator":"<","value":90}}}}""";
        var fixture = await BuildAsync(
            rule, _ => { }, new ExcursionAnswer(T0.AddMinutes(-4), ForEveryone: true, WatchedUntil: null, SnoozedUntil: null, SilencedSince: null));

        var early = await fixture.Engine.EvaluateAutoResolveAsync(Snapshot(rule), Glucose(60), CancellationToken.None);
        fixture.Time.SetUtcNow(T0.AddMinutes(5));
        var due = await fixture.Engine.EvaluateAutoResolveAsync(Snapshot(rule), Glucose(60), CancellationToken.None);

        early.Type.Should().Be(ExcursionTransitionType.None);
        due.Should().Be(new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, fixture.ExcursionId, ExcursionCloseReason.AutoResolve, T0.AddMinutes(5)));
    }

    /// <summary>
    /// The edit lands after the snapshot was loaded and before the engine reads the rule
    /// row under the lease. The engine decides on the edited row, so its decision stands.
    /// </summary>
    [NativeFact]
    public async Task A_decision_on_a_row_edited_after_the_snapshot_is_written()
    {
        var rule = Rule();
        rule.AutoResolveParams = """{"schema_version":2,"type":"threshold","threshold":{"operator":"<","value":50}}""";
        var preEdit = Snapshot(rule);
        var fixture = await BuildAsync(rule, _ => { });
        rule.AutoResolveParams = Rule().AutoResolveParams;

        var evaluation = await fixture.Engine.EvaluateRuleAsync(
            preEdit, Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.AutoResolveTransition.Should().Be(new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, fixture.ExcursionId, ExcursionCloseReason.AutoResolve, T0));
        var state = await fixture.Store.GetTrackerStateAsync(RuleId);
        state.Should().BeEquivalentTo(new { State = "idle", ActiveExcursionId = (Guid?)null, AwaitingRearm = true });
    }

    /// <summary>A disable that lands before the row read leaves nothing for the decision to land on.</summary>
    [NativeFact]
    public async Task A_decision_on_a_row_disabled_after_the_snapshot_is_dropped()
    {
        var rule = Rule();
        var preEdit = Snapshot(rule);
        var fixture = await BuildAsync(rule, _ => { });
        rule.IsEnabled = false;

        var evaluation = await fixture.Engine.EvaluateRuleAsync(
            preEdit, Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.AutoResolveTransition.Should().BeNull();
        await ShouldStayActiveAsync(fixture);
    }

    private static AlertRule SignalLoss() => new()
    {
        Id = RuleId,
        Name = "loss",
        ConditionType = AlertConditionType.SignalLoss,
        ConditionParams = """{"schema_version":2,"timeout_minutes":15}""",
    };

    /// <summary>A reading five minutes before the evaluation, so signal loss is ten minutes off.</summary>
    private static SensorContext RecentReading() => Glucose(120) with
    {
        LatestTimestamp = T0.AddMinutes(-5),
        LastReadingAt = T0.AddMinutes(-5),
    };

    [NativeFact]
    public async Task A_pre_edit_evaluation_records_no_next_change()
    {
        var rule = SignalLoss();
        var preEdit = Snapshot(rule);
        var fixture = await BuildAsync(rule, r => r.ConditionParams = """{"schema_version":2,"timeout_minutes":30}""");

        await fixture.Engine.EvaluateRuleAsync(preEdit, RecentReading(), AlertEngineOptions.Default, CancellationToken.None);

        var state = await fixture.Store.GetTrackerStateAsync(RuleId);
        state.Should().BeEquivalentTo(new { State = "active", NextChangeKnown = false, NextChangeAt = (DateTime?)null });
    }

    /// <summary>The open excursion enters a window of no minutes, which closes at the next tick.</summary>
    [NativeFact]
    public async Task An_evaluation_of_the_current_rule_records_its_next_change()
    {
        var rule = SignalLoss();
        var fixture = await BuildAsync(rule, _ => { });

        var evaluation = await fixture.Engine.EvaluateRuleAsync(
            Snapshot(rule), RecentReading(), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.NextChangeAt.Should().Be(T0.AddTicks(1));
        var state = await fixture.Store.GetTrackerStateAsync(RuleId);
        state.Should().BeEquivalentTo(new { State = "hysteresis", NextChangeKnown = true, NextChangeAt = (DateTime?)T0.AddTicks(1) });
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void A_row_holds_its_own_conditions_only_while_enabled(bool enabled, bool held)
    {
        var rule = Rule();
        rule.IsEnabled = enabled;

        AlertRuleConditions.Of(rule).HeldBy(rule).Should().Be(held);
    }

    /// <summary>
    /// A stored tree that repeats a key binds its last occurrence, and still equals itself, so its
    /// decisions are written.
    /// </summary>
    [NativeFact]
    public async Task A_tree_with_a_repeated_key_opens()
    {
        var rule = Rule();
        rule.ConditionParams = """{"schema_version":2,"operator":"<","value":50,"value":70}""";
        rule.AutoResolveEnabled = false;
        var time = new ManualTimeProvider();
        time.SetUtcNow(T0);
        var store = new InMemoryTrackerRepository([rule]);
        var engine = EngineTestHarness.BuildRustEngine(time, store);

        var evaluation = await engine.EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.Transition.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        var state = await store.GetTrackerStateAsync(RuleId);
        state.Should().BeEquivalentTo(new { State = "active", ActiveExcursionId = evaluation.Transition.ExcursionId });
    }

    private static async Task ShouldStayActiveAsync(Fixture fixture)
    {
        var state = await fixture.Store.GetTrackerStateAsync(RuleId);
        state.Should().BeEquivalentTo(new { State = "active", ActiveExcursionId = (Guid?)fixture.ExcursionId, AwaitingRearm = false });
        (await fixture.Store.GetExcursionAsync(fixture.ExcursionId))!.EndedAt.Should().BeNull();
    }

    /// <summary>
    /// Runs <paramref name="edit"/> once, as the first transition lock is taken and before the
    /// writer reads anything under it.
    /// </summary>
    private sealed class EditAtLockRepository(InMemoryTrackerRepository inner, Func<Task> edit) : IAlertTrackerRepository
    {
        private Func<Task>? _edit = edit;

        public IConditionTimerStore Timers => inner.Timers;

        public async Task LockRuleAsync(Guid alertRuleId, CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref _edit, null) is { } pending)
                await pending();
            await ((IAlertTrackerRepository)inner).LockRuleAsync(alertRuleId, ct);
        }

        public Task<AlertTrackerState?> GetTrackerStateAsync(Guid alertRuleId, CancellationToken ct = default) =>
            inner.GetTrackerStateAsync(alertRuleId, ct);

        public Task UpsertTrackerStateAsync(AlertTrackerState state, CancellationToken ct = default) =>
            inner.UpsertTrackerStateAsync(state, ct);

        public Task<AlertRule?> GetRuleAsync(Guid alertRuleId, CancellationToken ct = default) =>
            inner.GetRuleAsync(alertRuleId, ct);

        public Task<AlertExcursion> CreateExcursionAsync(
            Guid alertRuleId, DateTime startedAt, DateTime? silencedAt, DateTime? renotifyFrom,
        CancellationToken ct = default) =>
            inner.CreateExcursionAsync(alertRuleId, startedAt, silencedAt, renotifyFrom, ct);

        public Task<AlertExcursion?> GetExcursionAsync(Guid excursionId, CancellationToken ct = default) =>
            inner.GetExcursionAsync(excursionId, ct);

        public Task CloseExcursionAsync(Guid excursionId, DateTime endedAt, CancellationToken ct = default) =>
            inner.CloseExcursionAsync(excursionId, endedAt, ct);

        public Task SetHysteresisStartedAsync(Guid excursionId, DateTime hysteresisStartedAt, CancellationToken ct = default) =>
            inner.SetHysteresisStartedAsync(excursionId, hysteresisStartedAt, ct);

        public Task WatchExcursionAsync(
            Guid excursionId, ExcursionAnswer read, DateTime? watchedUntil, CancellationToken ct = default) =>
            inner.WatchExcursionAsync(excursionId, read, watchedUntil, ct);

        public Task<Guid?> EndAcknowledgementAsync(
            Guid excursionId, ExcursionAnswer read, DateTime endedAt, DateTime mutedBy, bool renotify, DateTime? renotifyFrom,
            CancellationToken ct = default) =>
            inner.EndAcknowledgementAsync(excursionId, read, endedAt, mutedBy, renotify, renotifyFrom, ct);

        public Task ClearHysteresisAsync(Guid excursionId, DateTime? renotifyFrom, CancellationToken ct = default) =>
            inner.ClearHysteresisAsync(excursionId, renotifyFrom, ct);
    }
}
