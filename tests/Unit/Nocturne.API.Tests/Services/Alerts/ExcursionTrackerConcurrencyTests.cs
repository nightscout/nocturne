using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Services.Alerts.Engines;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// The 30s sweep and the per-reading pass evaluate the same rule from separate scopes, so
/// two <see cref="ExcursionTracker"/> instances share the singleton
/// <see cref="AlertRuleEvaluationGate"/> here, exactly as they do in the container.
/// </summary>
[Trait("Category", "Unit")]
public class ExcursionTrackerConcurrencyTests
{
    // An evaluation the gate serialises waits this long for a partner that cannot arrive; it is part of the assertion, not a hang guard.
    private static readonly TimeSpan SerialisedEvaluationWaits = TimeSpan.FromMilliseconds(500);

    private static readonly DateTimeOffset Now = new(2026, 3, 22, 12, 0, 0, TimeSpan.Zero);

    [NativeFact]
    public async Task Concurrent_evaluations_of_one_rule_open_exactly_one_excursion()
    {
        var ruleId = Guid.NewGuid();
        // Both evaluations rendezvous inside the state read, so unguarded they would each
        // observe "idle" and open their own excursion.
        var repository = new RendezvousTrackerRepository(
            [Rule(ruleId)], participants: 2, rendezvousTimeout: SerialisedEvaluationWaits);
        var gate = new AlertRuleEvaluationGate();

        var transitions = await Task.WhenAll(
            Evaluate(repository, gate, ruleId),
            Evaluate(repository, gate, ruleId));

        repository.Excursions.Should().ContainSingle();
        transitions.Count(t => t.Type == ExcursionTransitionType.ExcursionOpened).Should().Be(1);
        transitions.Count(t => t.Type == ExcursionTransitionType.ExcursionContinues).Should().Be(1);

        var state = await repository.GetTrackerStateAsync(ruleId);
        state!.ActiveExcursionId.Should().Be(repository.Excursions.Single().Id,
            "the surviving state must reference the one excursion that was opened");
    }

    [NativeFact]
    public async Task Concurrent_evaluations_of_different_rules_are_not_serialised()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        // The rendezvous only completes if both rules are inside the state read at once — a
        // gate that isn't striped per rule would hold the second out until the first finished.
        var repository = new RendezvousTrackerRepository(
            [Rule(first), Rule(second)], participants: 2, rendezvousTimeout: Eventually.DefaultPatience);
        var gate = new AlertRuleEvaluationGate();

        // Twice the rendezvous's patience, so an unstriped gate reaches the named assertion and a deadlocked one still fails.
        var transitions = await Task.WhenAll(
            Evaluate(repository, gate, first),
            Evaluate(repository, gate, second)).WaitAsync(Eventually.DefaultPatience * 2);

        repository.Overlapped.Should().BeTrue("evaluations of different rules must run concurrently");
        transitions.Should().OnlyContain(t => t.Type == ExcursionTransitionType.ExcursionOpened);
        repository.Excursions.Should().HaveCount(2);
    }

    private static Task<ExcursionTransition> Evaluate(
        IAlertTrackerRepository repository, AlertRuleEvaluationGate gate, Guid ruleId) =>
        Task.Run(() => EngineTestHarness.BuildRustTracker(new FakeTimeProvider(Now), repository, gate)
            .ProcessEvaluationAsync(ruleId, true, null, CancellationToken.None));

    private static AlertRule Rule(Guid id) => new()
    {
        Id = id,
        Name = "Test Rule",
    };

    /// <summary>
    /// In-memory tracker persistence whose state read blocks until every participant has
    /// entered it (or the rendezvous times out), turning the read-modify-write window into a
    /// deterministic one instead of one that depends on thread scheduling.
    /// </summary>
    private sealed class RendezvousTrackerRepository(
        IReadOnlyList<AlertRule> rules, int participants, TimeSpan rendezvousTimeout)
        : IAlertTrackerRepository
    {
        private readonly TaskCompletionSource _allInside = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _sync = new();
        private readonly Dictionary<Guid, AlertTrackerState> _states = [];
        private int _inside;

        public List<AlertExcursion> Excursions { get; } = [];

        public IConditionTimerStore Timers { get; } = new RecordingTimerStore();

        /// <summary>Whether every participant was inside the state read at the same moment.</summary>
        public bool Overlapped { get; private set; }

        public async Task<AlertTrackerState?> GetTrackerStateAsync(Guid alertRuleId, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _inside) >= participants)
            {
                Overlapped = true;
                _allInside.TrySetResult();
            }

            try
            {
                await _allInside.Task.WaitAsync(rendezvousTimeout, ct);
            }
            catch (TimeoutException)
            {
                // Serialised callers never meet; carry on with whatever state is committed.
            }

            Interlocked.Decrement(ref _inside);

            lock (_sync)
            {
                return _states.TryGetValue(alertRuleId, out var state)
                    ? new AlertTrackerState
                    {
                        AlertRuleId = state.AlertRuleId,
                        State = state.State,
                        ActiveExcursionId = state.ActiveExcursionId,
                        UpdatedAt = state.UpdatedAt,
                    }
                    : null;
            }
        }

        public Task UpsertTrackerStateAsync(AlertTrackerState state, CancellationToken ct = default)
        {
            lock (_sync) _states[state.AlertRuleId] = state;
            return Task.CompletedTask;
        }

        public Task<AlertRule?> GetRuleAsync(Guid alertRuleId, CancellationToken ct = default) =>
            Task.FromResult(rules.FirstOrDefault(r => r.Id == alertRuleId));

        public Task<AlertExcursion> CreateExcursionAsync(
            Guid alertRuleId, DateTime startedAt, ExcursionSilence? silence, DateTime? renotifyFrom,
        CancellationToken ct = default)
        {
            var excursion = new AlertExcursion
            {
                Id = Guid.CreateVersion7(),
                AlertRuleId = alertRuleId,
                StartedAt = startedAt,
            };

            lock (_sync) Excursions.Add(excursion);
            return Task.FromResult(excursion);
        }

        public Task<AlertExcursion?> GetExcursionAsync(Guid excursionId, CancellationToken ct = default)
        {
            lock (_sync) return Task.FromResult(Excursions.FirstOrDefault(e => e.Id == excursionId));
        }

        public Task CloseExcursionAsync(Guid excursionId, DateTime endedAt, CancellationToken ct = default)
        {
            lock (_sync)
            {
                var excursion = Excursions.FirstOrDefault(e => e.Id == excursionId);
                if (excursion is not null) excursion.EndedAt = endedAt;
            }

            return Task.CompletedTask;
        }

        public Task RecordHoldBacksAsync(
            Guid alertRuleId, IReadOnlyCollection<Guid> heldBackBy, DateTime at, CancellationToken ct = default) => Task.CompletedTask;

        public Task SetHysteresisStartedAsync(
            Guid excursionId, DateTime hysteresisStartedAt, CancellationToken ct = default)
        {
            lock (_sync)
            {
                var excursion = Excursions.FirstOrDefault(e => e.Id == excursionId);
                if (excursion is not null) excursion.HysteresisStartedAt = hysteresisStartedAt;
            }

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
            lock (_sync)
            {
                var excursion = Excursions.FirstOrDefault(e => e.Id == excursionId);
                if (excursion is not null) excursion.HysteresisStartedAt = null;
            }

            return Task.CompletedTask;
        }
    }
}
