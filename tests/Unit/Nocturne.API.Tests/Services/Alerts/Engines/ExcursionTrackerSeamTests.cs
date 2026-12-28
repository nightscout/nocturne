using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Engines;

/// <summary>
/// The <see cref="IExcursionTracker"/> seam over the Rust decider: the excursion rows and tracker
/// state each transition leaves.
/// </summary>
public class ExcursionTrackerSeamTests
{
    private static readonly Guid RuleId = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    private static readonly DateTime T0 = new(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Fixture
    {
        public Fixture()
        {
            Time.SetUtcNow(T0);
            Repository = new RecordingTrackerRepository(new AlertRule
            {
                Id = RuleId,
                Name = "low",
            });
            Tracker = EngineTestHarness.BuildRustTracker(Time, Repository);
        }

        public ManualTimeProvider Time { get; } = new();

        public RecordingTrackerRepository Repository { get; }

        public ExcursionTracker Tracker { get; }

        public AlertTrackerState? State => Repository.States.GetValueOrDefault(RuleId);

        public Task<ExcursionTransition> Process(bool met, bool autoResolveMet = false) =>
            Tracker.ProcessEvaluationAsync(RuleId, met, _ => Task.FromResult(autoResolveMet), CancellationToken.None);

        public void At(TimeSpan offset) => Time.SetUtcNow(T0 + offset);
    }

    [NativeFact]
    public async Task Opens_an_excursion()
    {
        var f = new Fixture();

        var opened = await f.Process(true);

        opened.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        var excursion = f.Repository.Excursions.Values.Should().ContainSingle().Subject;
        opened.ExcursionId.Should().Be(excursion.Id);
        excursion.StartedAt.Should().Be(T0);
        f.State.Should().BeEquivalentTo(new { State = "active", ActiveExcursionId = excursion.Id, UpdatedAt = T0 });
    }

    [NativeFact]
    public async Task The_first_engine_evaluation_rewrites_a_stored_confirming_row_as_idle()
    {
        var rule = new AlertRule
        {
            Id = RuleId,
            Name = "low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
        };
        var repository = new RecordingTrackerRepository(rule);
        repository.States[RuleId] = new AlertTrackerState
        {
            AlertRuleId = RuleId,
            State = "confirming",
            UpdatedAt = T0.AddMinutes(-1),
        };
        var time = new ManualTimeProvider();
        time.SetUtcNow(T0);
        var engine = EngineTestHarness.BuildRustEngine(time, repository);
        var snapshot = new AlertRuleSnapshot(
            rule.Id, EngineTestHarness.TenantId, rule.Name, rule.ConditionType, rule.ConditionParams,
            AlertRuleSeverity.Warning, "{}", 0, false, null);
        var context = new SensorContext { LatestValue = 100, LatestTimestamp = T0, TrendRate = null, LastReadingAt = T0 };

        await engine.EvaluateRuleAsync(snapshot, context, AlertEngineOptions.Default, CancellationToken.None);

        repository.States[RuleId].State.Should().Be("idle");
    }

    [NativeFact]
    public async Task A_stored_confirming_state_reads_as_idle()
    {
        var f = new Fixture();
        f.Repository.States[RuleId] = new AlertTrackerState
        {
            AlertRuleId = RuleId,
            State = "confirming",
            UpdatedAt = T0,
        };

        (await f.Tracker.GetActiveExcursionIdAsync(RuleId, CancellationToken.None)).Should().BeNull();
        (await f.Process(true)).Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        f.State!.State.Should().Be("active");
        f.Repository.Excursions.Should().ContainSingle();
    }

    [NativeFact]
    public async Task Continues_the_open_excursion()
    {
        var f = new Fixture();
        var opened = await f.Process(true);
        f.At(TimeSpan.FromMinutes(5));

        var continued = await f.Process(true);

        continued.Should().Be(new ExcursionTransition(ExcursionTransitionType.ExcursionContinues, opened.ExcursionId));
        f.Repository.Excursions.Should().ContainSingle();
        f.State!.UpdatedAt.Should().Be(T0, "a continuing excursion changes no stored row");
    }

    [NativeFact]
    public async Task Starts_and_resumes_hysteresis()
    {
        var f = new Fixture();
        var opened = await f.Process(true);
        var excursion = f.Repository.Excursions[opened.ExcursionId!.Value];
        f.At(TimeSpan.FromMinutes(1));

        var started = await f.Process(false);

        started.Should().Be(new ExcursionTransition(ExcursionTransitionType.HysteresisStarted, opened.ExcursionId));
        excursion.HysteresisStartedAt.Should().Be(T0.AddMinutes(1));
        f.State!.State.Should().Be("hysteresis");
        f.State.HysteresisStartedAt.Should().Be(T0.AddMinutes(1));

        f.At(TimeSpan.FromMinutes(2));
        var resumed = await f.Process(true);

        resumed.Should().Be(new ExcursionTransition(ExcursionTransitionType.HysteresisResumed, opened.ExcursionId));
        excursion.HysteresisStartedAt.Should().BeNull();
        f.State!.State.Should().Be("active");
        f.State.HysteresisStartedAt.Should().BeNull();
        f.State.ActiveExcursionId.Should().Be(opened.ExcursionId);
    }

    [NativeFact]
    public async Task Closes_elapsed_hysteresis_only_once_its_start_is_within_the_clock_tolerance()
    {
        var f = new Fixture();
        var opened = await f.Process(true);
        f.At(TimeSpan.FromMinutes(10));
        await f.Process(false);
        var writes = f.Repository.Writes.Count;

        f.At(TimeSpan.FromMinutes(4));
        (await f.Tracker.CloseElapsedHysteresisAsync(RuleId, CancellationToken.None))
            .Type.Should().Be(ExcursionTransitionType.None);
        f.Repository.Writes.Should().HaveCount(writes, "an unchanged state is not rewritten");

        f.At(TimeSpan.FromMinutes(5));
        var closed = await f.Tracker.CloseElapsedHysteresisAsync(RuleId, CancellationToken.None);

        closed.Should().Be(new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, opened.ExcursionId, ExcursionCloseReason.Hysteresis, T0.AddMinutes(5)));
        f.Repository.Excursions[opened.ExcursionId!.Value].EndedAt.Should().Be(T0.AddMinutes(5));
        f.State.Should().BeEquivalentTo(new
        {
            State = "idle",
            ActiveExcursionId = (Guid?)null,
            HysteresisStartedAt = (DateTime?)null,
            UpdatedAt = T0.AddMinutes(5),
        });
    }

    [NativeFact]
    public async Task Close_elapsed_hysteresis_persists_an_adopted_start()
    {
        var f = new Fixture();
        var opened = await f.Process(true);
        var legacy = f.State!;
        f.Repository.States[RuleId] = new AlertTrackerState
        {
            AlertRuleId = RuleId,
            State = "hysteresis",
            ActiveExcursionId = legacy.ActiveExcursionId,
            UpdatedAt = T0.AddMinutes(10),
        };
        f.At(TimeSpan.FromMinutes(3));

        (await f.Tracker.CloseElapsedHysteresisAsync(RuleId, CancellationToken.None))
            .Type.Should().Be(ExcursionTransitionType.None);

        f.State.Should().BeEquivalentTo(new
        {
            State = "hysteresis",
            HysteresisStartedAt = (DateTime?)T0.AddMinutes(10),
            UpdatedAt = T0.AddMinutes(10),
            ActiveExcursionId = opened.ExcursionId,
        });
    }

    [NativeFact]
    public async Task An_unknown_stored_state_reads_as_idle_or_active()
    {
        var f = new Fixture();
        var opened = await f.Process(true);
        AlertTrackerState Unknown(Guid? excursion) => new()
        {
            AlertRuleId = RuleId,
            State = "paused",
            ActiveExcursionId = excursion,
            UpdatedAt = T0,
            HysteresisStartedAt = T0,
            AwaitingRearm = true,
        };

        f.Repository.States[RuleId] = Unknown(opened.ExcursionId);
        (await f.Tracker.GetActiveExcursionIdAsync(RuleId, CancellationToken.None)).Should().Be(opened.ExcursionId);
        f.At(TimeSpan.FromMinutes(1));
        (await f.Process(false)).Should().Be(
            new ExcursionTransition(ExcursionTransitionType.HysteresisStarted, opened.ExcursionId));
        f.State.Should().BeEquivalentTo(new
        {
            State = "hysteresis",
            ActiveExcursionId = opened.ExcursionId,
            HysteresisStartedAt = (DateTime?)T0.AddMinutes(1),
            AwaitingRearm = false,
        });

        f.Repository.States[RuleId] = Unknown(null);
        f.At(TimeSpan.FromMinutes(2));
        (await f.Process(true)).Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        f.State.Should().BeEquivalentTo(new { State = "active", AwaitingRearm = false });
    }

    [NativeFact]
    public async Task An_auto_resolved_rule_holds_while_both_trees_hold()
    {
        var f = new Fixture();
        await f.Process(true);
        await f.Tracker.ForceCloseAsync(RuleId, ExcursionCloseReason.AutoResolve, CancellationToken.None);

        f.At(TimeSpan.FromMinutes(1));
        (await f.Process(true, autoResolveMet: true)).Type.Should().Be(ExcursionTransitionType.None);
        f.State!.AwaitingRearm.Should().BeTrue();

        f.At(TimeSpan.FromMinutes(2));
        (await f.Process(true, autoResolveMet: false)).Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        f.State.Should().BeEquivalentTo(new { State = "active", AwaitingRearm = false });
    }

    [NativeTheory]
    [InlineData(ExcursionCloseReason.Manual)]
    [InlineData(ExcursionCloseReason.AutoResolve)]
    [InlineData(ExcursionCloseReason.RuleDisabled)]
    public async Task Force_close_closes_from_any_open_state(ExcursionCloseReason reason)
    {
        var f = new Fixture();
        var first = await f.Process(true);
        f.At(TimeSpan.FromMinutes(1));

        var fromActive = await f.Tracker.ForceCloseAsync(RuleId, reason, CancellationToken.None);

        fromActive.Should().Be(new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, first.ExcursionId, reason, T0.AddMinutes(1)));
        f.Repository.Excursions[first.ExcursionId!.Value].EndedAt.Should().Be(T0.AddMinutes(1));
        f.State.Should().BeEquivalentTo(new
        {
            State = "idle",
            ActiveExcursionId = (Guid?)null,
            UpdatedAt = T0.AddMinutes(1),
            AwaitingRearm = reason == ExcursionCloseReason.AutoResolve,
        });

        await f.Process(false);
        var second = await f.Process(true);
        await f.Process(false);
        var fromHysteresis = await f.Tracker.ForceCloseAsync(RuleId, reason, CancellationToken.None);

        fromHysteresis.Should().Be(new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, second.ExcursionId, reason, T0.AddMinutes(1)));
        f.State!.HysteresisStartedAt.Should().BeNull();
    }

    [Fact]
    public void Rule_disabled_crosses_the_rust_close_reason_wire()
    {
        RustEnvelopeMapper.CloseReasonToRust(ExcursionCloseReason.RuleDisabled)
            .Should().Be(RustCloseReason.RuleDisabled);
        RustEnvelopeMapper.CloseReasonFromWire(RustCloseReason.RuleDisabled)
            .Should().Be(ExcursionCloseReason.RuleDisabled);
    }

    [NativeFact]
    public async Task Force_close_without_an_excursion_writes_nothing()
    {
        var f = new Fixture();
        (await f.Tracker.ForceCloseAsync(RuleId, ExcursionCloseReason.Manual, CancellationToken.None))
            .Type.Should().Be(ExcursionTransitionType.None);
        await f.Process(false);
        var writes = f.Repository.Writes.Count;

        (await f.Tracker.ForceCloseAsync(RuleId, ExcursionCloseReason.Manual, CancellationToken.None))
            .Type.Should().Be(ExcursionTransitionType.None);

        f.Repository.Writes.Should().HaveCount(writes);
        f.State!.State.Should().Be("idle");
    }

    [NativeFact]
    public async Task A_state_changed_only_in_its_timestamp_is_not_written()
    {
        var f = new Fixture();
        await f.Process(false);
        f.Repository.Writes.Should().Equal("upsert");

        f.At(TimeSpan.FromMinutes(1));
        await f.Process(false);
        f.Repository.Writes.Should().Equal("upsert");
        f.Repository.Transactions.Should().Be(1);

        f.At(TimeSpan.FromMinutes(2));
        await f.Process(true);
        var (writes, transactions) = (f.Repository.Writes.Count, f.Repository.Transactions);

        f.At(TimeSpan.FromMinutes(3));
        (await f.Process(true)).Type.Should().Be(ExcursionTransitionType.ExcursionContinues);
        (await f.Tracker.CloseElapsedHysteresisAsync(RuleId, CancellationToken.None))
            .Type.Should().Be(ExcursionTransitionType.None);

        f.Repository.Writes.Should().HaveCount(writes);
        f.Repository.Transactions.Should().Be(transactions);
        f.State!.UpdatedAt.Should().Be(T0 + TimeSpan.FromMinutes(2));
    }

    [NativeFact]
    public async Task Each_transition_writes_in_one_transaction()
    {
        var f = new Fixture();

        await f.Process(true);
        await f.Process(false);
        await f.Tracker.CloseElapsedHysteresisAsync(RuleId, CancellationToken.None);

        f.Repository.WritesOutsideTransaction.Should().Be(0);
        f.Repository.Transactions.Should().Be(3);
        f.Repository.Writes.Should().Equal(
            "create", "upsert",
            "set_hysteresis", "upsert",
            "close", "upsert");
    }
}

/// <summary>
/// In-memory <see cref="IAlertTrackerRepository"/> that records each write and whether it ran
/// inside a transaction.
/// </summary>
internal sealed class RecordingTrackerRepository(params AlertRule[] rules) : IAlertTrackerRepository
{
    private readonly Dictionary<Guid, AlertRule> _rules = rules.ToDictionary(r => r.Id);
    private bool _inTransaction;

    public Dictionary<Guid, AlertTrackerState> States { get; } = new();

    public Dictionary<Guid, AlertExcursion> Excursions { get; } = new();

    public List<string> Writes { get; } = [];

    public int Transactions { get; private set; }

    public int WritesOutsideTransaction { get; private set; }

    public IConditionTimerStore Timers { get; } = new RecordingTimerStore();

    public Task<AlertTrackerState?> GetTrackerStateAsync(Guid alertRuleId, CancellationToken ct = default) =>
        Task.FromResult(States.GetValueOrDefault(alertRuleId));

    public Task UpsertTrackerStateAsync(AlertTrackerState state, CancellationToken ct = default)
    {
        Write("upsert");
        States[state.AlertRuleId] = state;
        return Task.CompletedTask;
    }

    public Task<AlertRule?> GetRuleAsync(Guid alertRuleId, CancellationToken ct = default) =>
        Task.FromResult(_rules.GetValueOrDefault(alertRuleId));

    public Task<AlertExcursion> CreateExcursionAsync(
        Guid alertRuleId, DateTime startedAt, ExcursionSilence? silence, DateTime? renotifyFrom,
        CancellationToken ct = default)
    {
        Write("create");
        var excursion = new AlertExcursion { Id = Guid.CreateVersion7(), AlertRuleId = alertRuleId, StartedAt = startedAt };
        Excursions[excursion.Id] = excursion;
        return Task.FromResult(excursion);
    }

    public Task<AlertExcursion?> GetExcursionAsync(Guid excursionId, CancellationToken ct = default) =>
        Task.FromResult(Excursions.GetValueOrDefault(excursionId));

    public Task CloseExcursionAsync(Guid excursionId, DateTime endedAt, CancellationToken ct = default)
    {
        Write("close");
        Excursions[excursionId].EndedAt = endedAt;
        return Task.CompletedTask;
    }

    public Task RecordHoldBacksAsync(
        Guid alertRuleId, IReadOnlyCollection<Guid> heldBackBy, DateTime at, CancellationToken ct = default)
    {
        Write("record_hold_backs");
        return Task.CompletedTask;
    }

    public Task SetHysteresisStartedAsync(Guid excursionId, DateTime hysteresisStartedAt, CancellationToken ct = default)
    {
        Write("set_hysteresis");
        Excursions[excursionId].HysteresisStartedAt = hysteresisStartedAt;
        return Task.CompletedTask;
    }

    public Task WatchExcursionAsync(
        Guid excursionId, ExcursionAnswer read, DateTime? watchedUntil, CancellationToken ct = default) =>
        throw new NotSupportedException("no excursion here is answered");

    public Task<Guid?> EndAcknowledgementAsync(
        Guid excursionId, ExcursionAnswer read, DateTime endedAt, DateTime mutedBy, bool renotify, DateTime? renotifyFrom,
        CancellationToken ct = default) =>
        throw new NotSupportedException("no excursion here is answered");

    public Task ClearHysteresisAsync(Guid excursionId, DateTime? renotifyFrom, CancellationToken ct = default)
    {
        Write("clear_hysteresis");
        Excursions[excursionId].HysteresisStartedAt = null;
        return Task.CompletedTask;
    }

    public Task<T> ExecuteInTransactionJudgedByCommitAsync<T>(
        Func<IAlertTrackerRepository, CancellationToken, Task<T>> work,
        Func<T, bool> standsWithoutCheck,
        CancellationToken ct = default) =>
        ExecuteInTransactionAsync(work, ct);

    public async Task<T> ExecuteInTransactionAsync<T>(
        Func<IAlertTrackerRepository, CancellationToken, Task<T>> work,
        CancellationToken ct = default)
    {
        Transactions++;
        _inTransaction = true;
        try
        {
            return await work(this, ct);
        }
        finally
        {
            _inTransaction = false;
        }
    }

    private void Write(string operation)
    {
        Writes.Add(operation);
        if (!_inTransaction)
            WritesOutsideTransaction++;
    }
}
