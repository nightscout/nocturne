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
    public async Task An_evaluation_of_a_rule_deleted_since_the_pass_read_it_changes_nothing()
    {
        var time = new ManualTimeProvider();
        time.SetUtcNow(T0);
        var engine = EngineTestHarness.BuildRustEngine(time, new InMemoryTrackerRepository([]));

        var evaluation = await engine.EvaluateRuleAsync(
            Snapshot(Rule()), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.Transition.Should().Be(new ExcursionTransition(ExcursionTransitionType.None));
        evaluation.AutoResolved.Should().BeFalse();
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

    /// <summary>The sweep leaves the rule alone until the recorded change, so a later one would delay the alert.</summary>
    [NativeFact]
    public async Task A_signal_loss_due_before_the_target_range_ends_is_the_next_change()
    {
        var rule = SignalLoss();
        var time = StartedAt(T0);
        var store = new InMemoryTrackerRepository([rule]);

        await EngineTestHarness.BuildRustEngine(time, store).EvaluateRuleAsync(
            Snapshot(rule), RecentReading() with { TargetRangeHoldsUntil = T0.AddHours(8) },
            AlertEngineOptions.Default, CancellationToken.None);

        var state = await store.GetTrackerStateAsync(RuleId);
        state.Should().BeEquivalentTo(new { NextChangeKnown = true, NextChangeAt = (DateTime?)T0.AddMinutes(10) });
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

    private const string RunPath = "sustained";

    private static AlertRule LowFor10Minutes() => new()
    {
        Id = RuleId,
        Name = "low for 10 minutes",
        ConditionType = AlertConditionType.Sustained,
        ConditionParams = """{"schema_version":2,"minutes":10,"child":{"type":"threshold","threshold":{"operator":"<","value":70}}}""",
    };

    /// <summary>
    /// An idle rule with a run of ten minutes stored, whose timers <paramref name="other"/>, an evaluation
    /// in another process, moves as this one takes its first <paramref name="times"/> transition locks.
    /// </summary>
    private static async Task<(IAlertEvaluationEngine Engine, InMemoryTrackerRepository Store, EditAtLockRepository Locks)> RunningAsync(
        AlertRule rule, string path, Func<IConditionTimerStore, Task> other, int times = 1)
    {
        var time = new ManualTimeProvider();
        time.SetUtcNow(T0);
        var store = new InMemoryTrackerRepository([rule]);
        await store.Timers.SetFirstTrueAsync(RuleId, path, T0.AddMinutes(-10), CancellationToken.None);
        var locks = new EditAtLockRepository(store, () => other(store.Timers), times);
        return (EngineTestHarness.BuildRustEngine(time, locks, new NotTrueRecordingFloor(StartedAt(T0.AddHours(-1)))), store, locks);
    }

    private static ManualTimeProvider StartedAt(DateTime at)
    {
        var time = new ManualTimeProvider();
        time.SetUtcNow(at);
        return time;
    }

    /// <summary>
    /// The other process found the child false after this one read the run, so the run this one would
    /// open on is over: it opens nothing, and evaluates again from the not-true instant.
    /// </summary>
    [NativeFact]
    public async Task An_opening_decided_from_a_run_another_process_ended_is_not_written()
    {
        var rule = LowFor10Minutes();
        var (engine, store, _) = await RunningAsync(
            rule, RunPath, timers => timers.SetNotTrueAsync(RuleId, RunPath, T0.AddMinutes(-1), CancellationToken.None));

        var evaluation = await engine.EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.Transition.Type.Should().Be(ExcursionTransitionType.None);
        evaluation.ConditionMet.Should().BeFalse();
        (await store.GetTrackerStateAsync(RuleId))?.ActiveExcursionId.Should().BeNull();
        (await store.Timers.GetAllForRuleAsync(RuleId, CancellationToken.None)).FirstTrue[RunPath]
            .Should().BeOnOrAfter(T0.AddMinutes(-1), "the new run starts after the child was last found false");
    }

    /// <summary>
    /// The other process read a newer reading and found the signal present, so the loss this one would
    /// open on did not last from then.
    /// </summary>
    [NativeFact]
    public async Task An_opening_whose_run_would_start_before_another_process_found_the_child_false_is_not_written()
    {
        var rule = LowFor10Minutes();
        rule.ConditionParams =
            """{"schema_version":2,"minutes":10,"child":{"type":"signal_loss","signal_loss":{"timeout_minutes":15}}}""";
        var (engine, store, _) = await RunningAsync(
            rule, RunPath, timers => timers.SetNotTrueAsync(RuleId, RunPath, T0.AddMinutes(-1), CancellationToken.None));
        await store.Timers.SetNotTrueAsync(RuleId, RunPath, T0.AddMinutes(-30), CancellationToken.None);
        var reading = Glucose(120) with { LatestTimestamp = T0.AddMinutes(-40), LastReadingAt = T0.AddMinutes(-40) };

        var evaluation = await engine.EvaluateRuleAsync(
            Snapshot(rule), reading, AlertEngineOptions.Default, CancellationToken.None);

        evaluation.Transition.Type.Should().Be(ExcursionTransitionType.None);
        (await store.Timers.GetAllForRuleAsync(RuleId, CancellationToken.None)).FirstTrue[RunPath]
            .Should().BeOnOrAfter(T0.AddMinutes(-1));
    }

    /// <summary>
    /// Another process that only recorded a timer has not decided the rule, so the opening this one
    /// made is not lost with its stale read.
    /// </summary>
    [NativeFact]
    public async Task An_opening_whose_timers_moved_without_ending_the_run_is_still_made()
    {
        var rule = LowFor10Minutes();
        var (engine, store, locks) = await RunningAsync(
            rule, RunPath, timers => timers.SetFirstTrueAsync(RuleId, RunPath, T0.AddMinutes(-11), CancellationToken.None));

        var evaluation = await engine.EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.Transition.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        (await store.GetTrackerStateAsync(RuleId))!.ActiveExcursionId.Should().Be(evaluation.Transition.ExcursionId);
        locks.Taken.Should().Be(2, "the first decision was dropped and the second written");
    }

    [NativeFact]
    public async Task A_timer_another_process_added_makes_the_decision_stale()
    {
        var rule = LowFor10Minutes();
        var (engine, _, locks) = await RunningAsync(
            rule, RunPath, timers => timers.SetFirstTrueAsync(RuleId, "auto_resolve", T0, CancellationToken.None));

        await engine.EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        locks.Taken.Should().Be(2);
    }

    /// <summary>No tracker decision reads the smart snooze's timers, so they do not make one stale.</summary>
    [NativeTheory]
    [InlineData("snooze")]
    [InlineData("snooze[0].sustained")]
    public async Task A_snooze_timer_another_process_moved_leaves_the_decision_standing(string path)
    {
        var rule = LowFor10Minutes();
        var (engine, _, locks) = await RunningAsync(
            rule, RunPath, timers => timers.SetFirstTrueAsync(RuleId, path, T0, CancellationToken.None));

        var evaluation = await engine.EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.Transition.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        locks.Taken.Should().Be(1);
    }

    [NativeFact]
    public async Task An_alert_opens_while_its_smart_snooze_has_a_run_stored()
    {
        var rule = LowFor10Minutes();
        var (engine, store, _) = await RunningAsync(rule, RunPath, _ => Task.CompletedTask);
        await store.Timers.SetFirstTrueAsync(RuleId, "snooze[0].sustained", T0.AddMinutes(-3), CancellationToken.None);

        var evaluation = await engine.EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.Transition.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
    }

    /// <summary>A rule whose timers never stand still is undecided, which the orchestrator reports as failed.</summary>
    [NativeFact]
    public async Task An_evaluation_whose_timers_move_every_time_fails_and_writes_nothing()
    {
        var rule = LowFor10Minutes();
        var at = T0.AddMinutes(-11);
        var (engine, store, locks) = await RunningAsync(
            rule, RunPath, timers => timers.SetFirstTrueAsync(RuleId, RunPath, at = at.AddMinutes(-1), CancellationToken.None),
            times: int.MaxValue);

        var evaluate = () => engine.EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        await evaluate.Should().ThrowAsync<InvalidOperationException>();
        locks.Taken.Should().Be(ExcursionTransitionWriter.MaxEvaluations);
        (await store.GetTrackerStateAsync(RuleId)).Should().BeNull();
    }

    private static AlertRule ResolvedAfter10Minutes()
    {
        var rule = Rule();
        rule.AutoResolveParams = """{"schema_version":2,"type":"sustained","sustained":{"minutes":10,"child":{"type":"threshold","threshold":{"operator":"<","value":90}}}}""";
        return rule;
    }

    private static async Task<Guid> OpenAlertAsync(InMemoryTrackerRepository store, DateTime? nextChange = null)
    {
        var excursion = await store.CreateExcursionAsync(RuleId, T0.AddMinutes(-5), null, null);
        await store.UpsertTrackerStateAsync(new AlertTrackerState
        {
            AlertRuleId = RuleId,
            State = "active",
            ActiveExcursionId = excursion.Id,
            UpdatedAt = T0.AddMinutes(-5),
            NextChangeKnown = nextChange is not null,
            NextChangeAt = nextChange,
        });
        return excursion.Id;
    }

    [NativeFact]
    public async Task A_sweep_auto_resolve_decided_from_a_run_another_process_ended_closes_nothing()
    {
        var rule = ResolvedAfter10Minutes();
        var (engine, store, _) = await RunningAsync(
            rule, "auto_resolve", timers => timers.SetNotTrueAsync(RuleId, "auto_resolve", T0.AddMinutes(-1), CancellationToken.None));
        var excursion = await OpenAlertAsync(store);

        var resolved = await engine.EvaluateAutoResolveAsync(Snapshot(rule), Glucose(60), CancellationToken.None);

        resolved.Type.Should().Be(ExcursionTransitionType.None);
        (await store.GetExcursionAsync(excursion))!.EndedAt.Should().BeNull();
    }

    [NativeFact]
    public async Task A_sweep_auto_resolve_whose_timers_moved_without_ending_the_run_still_closes()
    {
        var rule = ResolvedAfter10Minutes();
        var (engine, store, _) = await RunningAsync(
            rule, "auto_resolve", timers => timers.SetFirstTrueAsync(RuleId, "auto_resolve", T0.AddMinutes(-11), CancellationToken.None));
        var excursion = await OpenAlertAsync(store);

        var resolved = await engine.EvaluateAutoResolveAsync(Snapshot(rule), Glucose(60), CancellationToken.None);

        resolved.Should().Be(new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, excursion, ExcursionCloseReason.AutoResolve, T0));
    }

    /// <summary>The recorded change was read from timers this pass moved, so the sweep evaluates the rule again.</summary>
    [NativeFact]
    public async Task A_sweep_auto_resolve_that_ends_a_run_leaves_the_next_change_unknown()
    {
        var rule = ResolvedAfter10Minutes();
        var (engine, store, _) = await RunningAsync(rule, "auto_resolve", _ => Task.CompletedTask);
        var excursion = await OpenAlertAsync(store, nextChange: T0.AddMinutes(30));

        await engine.EvaluateAutoResolveAsync(Snapshot(rule), Glucose(120), CancellationToken.None);

        (await store.GetTrackerStateAsync(RuleId)).Should().BeEquivalentTo(new
        {
            State = "active",
            ActiveExcursionId = (Guid?)excursion,
            NextChangeKnown = false,
            NextChangeAt = (DateTime?)null,
        });
    }

    [NativeFact]
    public async Task A_snooze_evaluation_reads_the_timers_as_the_lock_finds_them()
    {
        const string snoozePath = "snooze[0].sustained";
        const string conditions = """[{"schema_version":2,"type":"sustained","sustained":{"minutes":10,"child":{"type":"threshold","threshold":{"operator":"<","value":70}}}}]""";
        var rule = LowFor10Minutes();
        rule.ClientConfiguration = "{\"snooze\":{\"conditions\":" + conditions + "}}";
        var stored = SmartSnoozeConditions.StoredConditions(rule.ClientConfiguration)!.Value;
        var (engine, store, _) = await RunningAsync(
            rule, snoozePath, timers => timers.SetNotTrueAsync(RuleId, snoozePath, T0.AddMinutes(-1), CancellationToken.None));

        (await engine.EvaluateSnoozeAsync(RuleId, stored, Glucose(60), CancellationToken.None))
            .Should().BeFalse("the run it would have extended on had ended");

        (await store.Timers.GetAllForRuleAsync(RuleId, CancellationToken.None)).FirstTrue[snoozePath]
            .Should().BeOnOrAfter(T0.AddMinutes(-1));
    }

    private static AlertRule Low() => new()
    {
        Id = RuleId,
        Name = "low",
        ConditionType = AlertConditionType.Threshold,
        ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
    };

    /// <summary>
    /// A rule whose stored tracker state is <paramref name="stored"/>, none when null, and which another
    /// process writes as <paramref name="other"/> as this one takes its first transition lock.
    /// </summary>
    private static async Task<(EditAtLockRepository Locks, InMemoryTrackerRepository Store, ManualTimeProvider Time)> WrittenElsewhereAsync(
        AlertRule rule, AlertTrackerState? stored, AlertTrackerState other)
    {
        var time = new ManualTimeProvider();
        time.SetUtcNow(T0);
        var store = new InMemoryTrackerRepository([rule]);
        if (stored is not null)
            await store.UpsertTrackerStateAsync(stored);
        return (new EditAtLockRepository(store, () => store.UpsertTrackerStateAsync(other)), store, time);
    }

    private static AlertTrackerState Tracked(
        string state = "idle", Guid? excursion = null, bool nextChange = false, bool held = false,
        bool awaitingRearm = false, DateTime? hysteresisStartedAt = null) => new()
        {
            AlertRuleId = RuleId,
            State = state,
            ActiveExcursionId = excursion,
            UpdatedAt = T0.AddMinutes(-5),
            NextChangeKnown = nextChange,
            NextChangeAt = nextChange ? T0.AddMinutes(10) : null,
            NextChangeGlucose = nextChange ? "older reading" : null,
            HeldSince = held ? T0.AddMinutes(-1) : null,
            HeldFacts = held ? "glucose:absent" : null,
            AwaitingRearm = awaitingRearm,
            HysteresisStartedAt = hysteresisStartedAt,
        };

    /// <summary>
    /// The other process read an older reading that is not low and recorded only what an evaluation
    /// records without deciding anything, so the opening this one made is not lost.
    /// </summary>
    [NativeTheory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task An_opening_is_still_made_when_another_process_moved_only_the_next_change_or_the_hold(
        bool evaluatedBefore, bool nextChange, bool held)
    {
        var rule = Low();
        var (locks, store, time) = await WrittenElsewhereAsync(
            rule, evaluatedBefore ? Tracked() : null, Tracked(nextChange: nextChange, held: held));

        var evaluation = await EngineTestHarness.BuildRustEngine(time, locks).EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.Transition.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        var state = await store.GetTrackerStateAsync(RuleId);
        state.Should().BeEquivalentTo(new { State = "active", ActiveExcursionId = evaluation.Transition.ExcursionId });
        locks.Taken.Should().Be(2, "the first decision was dropped and the second written");
    }

    /// <summary>
    /// A run that starts ahead of the clock holds the rule with no fact to name, so only the start of the
    /// hold says that the other process recorded it first.
    /// </summary>
    [NativeFact]
    public async Task A_hold_another_process_recorded_first_keeps_its_start()
    {
        var rule = LowFor10Minutes();
        var heldElsewhere = Tracked(held: true);
        heldElsewhere.HeldFacts = null;
        var (locks, store, time) = await WrittenElsewhereAsync(rule, Tracked(), heldElsewhere);
        await store.Timers.SetFirstTrueAsync(RuleId, RunPath, T0.AddMinutes(30), CancellationToken.None);

        var evaluation = await EngineTestHarness.BuildRustEngine(time, locks).EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.ConditionUnknown.Should().BeTrue();
        (await store.GetTrackerStateAsync(RuleId))!.HeldSince.Should().Be(T0.AddMinutes(-1));
    }

    [NativeTheory]
    [InlineData("opened")]
    [InlineData("awaiting re-arm")]
    public async Task A_transition_another_process_made_drops_the_decision(string made)
    {
        var rule = Low();
        var elsewhere = Guid.NewGuid();
        var other = made == "opened"
            ? Tracked("active", elsewhere, nextChange: true)
            : Tracked(awaitingRearm: true, nextChange: true);
        var (locks, store, time) = await WrittenElsewhereAsync(rule, Tracked(), other);

        var evaluation = await EngineTestHarness.BuildRustEngine(time, locks).EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.Transition.Should().Be(new ExcursionTransition(ExcursionTransitionType.None));
        (await store.GetTrackerStateAsync(RuleId)).Should().BeEquivalentTo(other);
        locks.Taken.Should().Be(1);
    }

    /// <summary>The rule went into hysteresis elsewhere, or came out and in again, while its excursion stayed the same.</summary>
    [NativeTheory]
    [InlineData("active")]
    [InlineData("hysteresis")]
    public async Task A_hysteresis_another_process_started_drops_the_decision(string before)
    {
        var rule = Rule();
        var excursion = Guid.NewGuid();
        var (locks, store, time) = await WrittenElsewhereAsync(
            rule,
            Tracked(before, excursion, hysteresisStartedAt: before == "active" ? null : T0.AddMinutes(-3)),
            Tracked("hysteresis", excursion, hysteresisStartedAt: T0.AddMinutes(-1)));

        var evaluation = await EngineTestHarness.BuildRustEngine(time, locks).EvaluateRuleAsync(
            Snapshot(rule), Glucose(60), AlertEngineOptions.Default, CancellationToken.None);

        evaluation.AutoResolveTransition.Should().BeNull();
        (await store.GetTrackerStateAsync(RuleId))!.State.Should().Be("hysteresis");
        locks.Taken.Should().Be(1);
    }

    /// <summary>
    /// A rule with an open excursion, off unless <paramref name="enabled"/>, whose next change or hold
    /// another process records as each of the first <paramref name="times"/> transition locks is taken.
    /// </summary>
    private static async Task<(ExcursionTracker Tracker, EditAtLockRepository Locks, InMemoryTrackerRepository Store, Guid Excursion)>
        OpenAsync(string state, bool held, bool enabled = true, int times = 1)
    {
        var time = new ManualTimeProvider();
        time.SetUtcNow(T0);
        var rule = Low();
        rule.IsEnabled = enabled;
        var store = new InMemoryTrackerRepository([rule]);
        var excursion = (await store.CreateExcursionAsync(RuleId, T0.AddMinutes(-10), null, null)).Id;
        DateTime? started = state == "hysteresis" ? T0.AddMinutes(-3) : null;
        await store.UpsertTrackerStateAsync(Tracked(state, excursion, hysteresisStartedAt: started));
        var written = 0;
        var locks = new EditAtLockRepository(store, () =>
        {
            var other = Tracked(state, excursion, nextChange: !held, held: held, hysteresisStartedAt: started);
            other.UpdatedAt = T0.AddMinutes(-4).AddSeconds(written++);
            return store.UpsertTrackerStateAsync(other);
        }, times);
        return (EngineTestHarness.BuildRustTracker(time, locks), locks, store, excursion);
    }

    private static Task<ExcursionTransition> CloseAsync(ExcursionTracker tracker, string close) => close switch
    {
        "deleted" => tracker.ForceCloseAsync(RuleId, ExcursionCloseReason.RuleDisabled, CancellationToken.None),
        "turned off" => tracker.CloseDisabledAsync(RuleId, CancellationToken.None),
        "hysteresis" => tracker.CloseElapsedHysteresisAsync(RuleId, CancellationToken.None),
        "evaluated" => tracker.ProcessEvaluationAsync(RuleId, conditionMet: false, null, CancellationToken.None),
        _ => throw new ArgumentOutOfRangeException(nameof(close), close, null),
    };

    /// <summary>
    /// The other process recorded only a next change or a hold, which closes nothing, so the close this
    /// one made is not lost.
    /// </summary>
    [NativeTheory]
    [InlineData("deleted", "active", false, ExcursionCloseReason.RuleDisabled)]
    [InlineData("deleted", "active", true, ExcursionCloseReason.RuleDisabled)]
    [InlineData("turned off", "active", false, ExcursionCloseReason.RuleDisabled)]
    [InlineData("hysteresis", "hysteresis", false, ExcursionCloseReason.Hysteresis)]
    [InlineData("evaluated", "hysteresis", false, ExcursionCloseReason.Hysteresis)]
    public async Task A_close_is_still_made_when_another_process_moved_only_the_next_change_or_the_hold(
        string close, string state, bool held, ExcursionCloseReason reason)
    {
        var (tracker, locks, store, excursion) = await OpenAsync(state, held, enabled: close != "turned off");

        var transition = await CloseAsync(tracker, close);

        transition.Should().Be(new ExcursionTransition(ExcursionTransitionType.ExcursionClosed, excursion, reason, T0));
        (await store.GetTrackerStateAsync(RuleId)).Should().BeEquivalentTo(
            new { State = "idle", ActiveExcursionId = (Guid?)null });
        (await store.GetExcursionAsync(excursion))!.EndedAt.Should().Be(T0);
        locks.Taken.Should().Be(2, "the first decision was dropped and the second written");
    }

    /// <summary>
    /// A rule whose excursion is open, which another process moves to <paramref name="after"/> as the
    /// first transition lock is taken.
    /// </summary>
    private static async Task<(ExcursionTracker Tracker, EditAtLockRepository Locks, InMemoryTrackerRepository Store, Guid Excursion)>
        OpenThenMovedAsync(string before, Func<Guid, AlertTrackerState> after, bool enabled = true)
    {
        var time = new ManualTimeProvider();
        time.SetUtcNow(T0);
        var rule = Low();
        rule.IsEnabled = enabled;
        var store = new InMemoryTrackerRepository([rule]);
        var excursion = (await store.CreateExcursionAsync(RuleId, T0.AddMinutes(-10), null, null)).Id;
        await store.UpsertTrackerStateAsync(Tracked(before, excursion, hysteresisStartedAt: StartOf(before)));
        var locks = new EditAtLockRepository(store, () => store.UpsertTrackerStateAsync(after(excursion)));
        return (EngineTestHarness.BuildRustTracker(time, locks), locks, store, excursion);
    }

    private static DateTime? StartOf(string state) => state == "hysteresis" ? T0.AddMinutes(-3) : null;

    [NativeTheory]
    [InlineData("deleted", "active", "hysteresis")]
    [InlineData("deleted", "hysteresis", "active")]
    [InlineData("turned off", "active", "hysteresis")]
    public async Task A_close_is_still_made_when_another_process_moved_the_rule_into_or_out_of_hysteresis(
        string close, string before, string after)
    {
        var (tracker, locks, store, excursion) = await OpenThenMovedAsync(
            before, id => Tracked(after, id, hysteresisStartedAt: StartOf(after)), enabled: close != "turned off");

        var transition = await CloseAsync(tracker, close);

        transition.Should().Be(new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, excursion, ExcursionCloseReason.RuleDisabled, T0));
        (await store.GetTrackerStateAsync(RuleId)).Should().BeEquivalentTo(
            new { State = "idle", ActiveExcursionId = (Guid?)null });
        (await store.GetExcursionAsync(excursion))!.EndedAt.Should().Be(T0);
        locks.Taken.Should().Be(2, "the first decision was dropped and the second written");
    }

    [NativeFact]
    public async Task A_close_of_an_excursion_another_process_closed_reports_nothing()
    {
        var (tracker, locks, store, excursion) = await OpenThenMovedAsync("active", _ => Tracked());

        var transition = await CloseAsync(tracker, "deleted");

        transition.Should().Be(new ExcursionTransition(ExcursionTransitionType.None));
        (await store.GetExcursionAsync(excursion))!.EndedAt.Should().BeNull("the other process reports its own close");
        locks.Taken.Should().Be(1);
    }

    [NativeFact]
    public async Task An_elapsed_hysteresis_that_another_process_ended_leaves_the_alert_open()
    {
        var (tracker, _, store, excursion) = await OpenThenMovedAsync("hysteresis", id => Tracked("active", id));

        await CloseAsync(tracker, "hysteresis");

        (await store.GetTrackerStateAsync(RuleId)).Should().BeEquivalentTo(
            new { State = "active", ActiveExcursionId = (Guid?)excursion });
        (await store.GetExcursionAsync(excursion))!.EndedAt.Should().BeNull();
    }

    [NativeFact]
    public async Task A_close_whose_rule_moves_every_time_fails_rather_than_reads_as_nothing_to_close()
    {
        var (tracker, locks, store, excursion) = await OpenAsync("active", held: false, times: int.MaxValue);

        await tracker.Invoking(t => CloseAsync(t, "deleted")).Should().ThrowAsync<InvalidOperationException>();

        locks.Taken.Should().Be(ExcursionTransitionWriter.MaxEvaluations);
        (await store.GetExcursionAsync(excursion))!.EndedAt.Should().BeNull();
    }

    private static async Task ShouldStayActiveAsync(Fixture fixture)
    {
        var state = await fixture.Store.GetTrackerStateAsync(RuleId);
        state.Should().BeEquivalentTo(new { State = "active", ActiveExcursionId = (Guid?)fixture.ExcursionId, AwaitingRearm = false });
        (await fixture.Store.GetExcursionAsync(fixture.ExcursionId))!.EndedAt.Should().BeNull();
    }

    /// <summary>
    /// Runs <paramref name="edit"/> as each of the first <paramref name="times"/> transition locks is
    /// taken, before the writer reads anything under it.
    /// </summary>
    private sealed class EditAtLockRepository(InMemoryTrackerRepository inner, Func<Task> edit, int times = 1)
        : IAlertTrackerRepository
    {
        public int Taken { get; private set; }

        public IConditionTimerStore Timers => inner.Timers;

        public async Task LockRuleAsync(Guid alertRuleId, CancellationToken ct = default)
        {
            if (++Taken <= times)
                await edit();
            await ((IAlertTrackerRepository)inner).LockRuleAsync(alertRuleId, ct);
        }

        public Task<AlertTrackerState?> GetTrackerStateAsync(Guid alertRuleId, CancellationToken ct = default) =>
            inner.GetTrackerStateAsync(alertRuleId, ct);

        public Task UpsertTrackerStateAsync(AlertTrackerState state, CancellationToken ct = default) =>
            inner.UpsertTrackerStateAsync(state, ct);

        public Task<AlertRule?> GetRuleAsync(Guid alertRuleId, CancellationToken ct = default) =>
            inner.GetRuleAsync(alertRuleId, ct);

        public Task<AlertExcursion> CreateExcursionAsync(
            Guid alertRuleId, DateTime startedAt, ExcursionSilence? silence, DateTime? renotifyFrom,
        CancellationToken ct = default) =>
            inner.CreateExcursionAsync(alertRuleId, startedAt, silence, renotifyFrom, ct);

        public Task<AlertExcursion?> GetExcursionAsync(Guid excursionId, CancellationToken ct = default) =>
            inner.GetExcursionAsync(excursionId, ct);

        public Task CloseExcursionAsync(Guid excursionId, DateTime endedAt, CancellationToken ct = default) =>
            inner.CloseExcursionAsync(excursionId, endedAt, ct);

        public Task RecordHoldBacksAsync(
            Guid alertRuleId, IReadOnlyCollection<Guid> heldBackBy, DateTime at, CancellationToken ct = default) =>
            inner.RecordHoldBacksAsync(alertRuleId, heldBackBy, at, ct);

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
