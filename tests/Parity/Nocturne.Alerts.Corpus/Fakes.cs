using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.Alerts.Corpus;

/// <summary>
/// Manually-advanced clock, mirroring the ReplayTimeProvider inside AlertReplayService.
/// </summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

    public override DateTimeOffset GetUtcNow() => _now;

    public void SetUtcNow(DateTime utc) =>
        _now = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
}

/// <summary>
/// In-memory <see cref="IConditionTimerStore"/> that records every mutation so the
/// expected snapshot can assert sustained set/clear deltas (the state the host
/// persists between evaluations).
/// </summary>
public sealed class RecordingTimerStore : IConditionTimerStore
{
    private readonly Dictionary<(Guid RuleId, string Path), (bool Running, DateTime At)> _store = new();
    private readonly List<ExpectedTimerOp> _log = new();

    public Task<ConditionTimers> GetAllForRuleAsync(Guid ruleId, CancellationToken ct)
    {
        var rule = _store.Where(kv => kv.Key.RuleId == ruleId).ToList();
        return Task.FromResult(new ConditionTimers(
            rule.Where(kv => kv.Value.Running).ToDictionary(kv => kv.Key.Path, kv => kv.Value.At),
            rule.Where(kv => !kv.Value.Running).ToDictionary(kv => kv.Key.Path, kv => kv.Value.At)));
    }

    public Task SetFirstTrueAsync(Guid ruleId, string path, DateTime at, CancellationToken ct)
    {
        _store[(ruleId, path)] = (true, at);
        _log.Add(new ExpectedTimerOp("set", path, DateTime.SpecifyKind(at, DateTimeKind.Utc)));
        return Task.CompletedTask;
    }

    public Task SetNotTrueAsync(Guid ruleId, string path, DateTime at, CancellationToken ct)
    {
        _store[(ruleId, path)] = (false, at);
        _log.Add(new ExpectedTimerOp("clear", path, DateTime.SpecifyKind(at, DateTimeKind.Utc)));
        return Task.CompletedTask;
    }

    public Task PruneToPathsAsync(Guid ruleId, IReadOnlyCollection<string> retainedPaths, CancellationToken ct)
    {
        var keep = new HashSet<string>(retainedPaths, StringComparer.Ordinal);
        foreach (var k in _store.Keys.Where(k => k.RuleId == ruleId && !keep.Contains(k.Path)).ToList())
            _store.Remove(k);
        return Task.CompletedTask;
    }

    /// <summary>Returns the ops recorded since the last drain, then clears the log.</summary>
    public List<ExpectedTimerOp> DrainOps()
    {
        var ops = new List<ExpectedTimerOp>(_log);
        _log.Clear();
        return ops;
    }
}

/// <summary>
/// In-memory <see cref="IAlertTrackerRepository"/> with deterministic, ordinal-based
/// excursion ids so snapshots are stable across runs and engines.
/// </summary>
public sealed class InMemoryTrackerRepository : IAlertTrackerRepository
{
    private readonly Dictionary<Guid, AlertRule> _rules;
    private readonly Dictionary<Guid, AlertTrackerState> _states = new();
    private readonly Dictionary<Guid, AlertExcursion> _excursions = new();
    private readonly Dictionary<Guid, int> _excursionOrdinals = new();
    private readonly Dictionary<Guid, ExcursionSilence> _silences = new();
    private int _nextOrdinal = 1;

    public InMemoryTrackerRepository(IEnumerable<AlertRule> rules)
    {
        _rules = rules.ToDictionary(r => r.Id);
    }

    public RecordingTimerStore Timers { get; } = new();

    IConditionTimerStore IAlertTrackerRepository.Timers => Timers;

    public Task<AlertTrackerState?> GetTrackerStateAsync(Guid alertRuleId, CancellationToken ct = default) =>
        Task.FromResult(_states.TryGetValue(alertRuleId, out var s) ? s : null);

    public Task UpsertTrackerStateAsync(AlertTrackerState state, CancellationToken ct = default)
    {
        state.HeldBackBy = _states.GetValueOrDefault(state.AlertRuleId)?.HeldBackBy ?? [];
        _states[state.AlertRuleId] = state;
        return Task.CompletedTask;
    }

    public Task RecordHoldBacksAsync(
        Guid alertRuleId, IReadOnlyCollection<Guid> heldBackBy, DateTime at, CancellationToken ct = default)
    {
        if (_states.TryGetValue(alertRuleId, out var state)) state.HeldBackBy = [.. heldBackBy];
        return Task.CompletedTask;
    }

    public Task<AlertRule?> GetRuleAsync(Guid alertRuleId, CancellationToken ct = default) =>
        Task.FromResult(_rules.TryGetValue(alertRuleId, out var r) ? r : null);

    public Task<AlertExcursion> CreateExcursionAsync(
        Guid alertRuleId, DateTime startedAt, ExcursionSilence? silence, DateTime? renotifyFrom,
        CancellationToken ct = default)
    {
        var ordinal = _nextOrdinal++;
        var excursion = new AlertExcursion
        {
            Id = OrdinalGuid(ordinal),
            AlertRuleId = alertRuleId,
            StartedAt = startedAt,
        };
        _excursions[excursion.Id] = excursion;
        _excursionOrdinals[excursion.Id] = ordinal;
        if (silence is not null)
            _silences[excursion.Id] = silence;
        return Task.FromResult(excursion);
    }

    /// <summary>Since when the excursion has been silent, or null.</summary>
    public DateTime? SilencedAt(Guid? excursionId) => SilenceOf(excursionId)?.At;

    /// <summary>The silence the excursion opened with, or null.</summary>
    public ExcursionSilence? SilenceOf(Guid? excursionId) =>
        excursionId is { } id ? _silences.GetValueOrDefault(id) : null;

    public Task<AlertExcursion?> GetExcursionAsync(Guid excursionId, CancellationToken ct = default) =>
        Task.FromResult(_excursions.GetValueOrDefault(excursionId));

    public Task CloseExcursionAsync(Guid excursionId, DateTime endedAt, CancellationToken ct = default)
    {
        if (_excursions.TryGetValue(excursionId, out var e)) e.EndedAt = endedAt;
        return Task.CompletedTask;
    }

    public Task SetHysteresisStartedAsync(Guid excursionId, DateTime hysteresisStartedAt, CancellationToken ct = default)
    {
        if (_excursions.TryGetValue(excursionId, out var e)) e.HysteresisStartedAt = hysteresisStartedAt;
        return Task.CompletedTask;
    }

    public Task ClearHysteresisAsync(Guid excursionId, DateTime? renotifyFrom, CancellationToken ct = default)
    {
        if (_excursions.TryGetValue(excursionId, out var e)) e.HysteresisStartedAt = null;
        return Task.CompletedTask;
    }

    public Task WatchExcursionAsync(
        Guid excursionId, ExcursionAnswer read, DateTime? watchedUntil, CancellationToken ct = default) =>
        throw new NotSupportedException("no excursion here is answered");

    public Task<Guid?> EndAcknowledgementAsync(
        Guid excursionId, ExcursionAnswer read, DateTime endedAt, DateTime mutedBy, bool renotify, DateTime? renotifyFrom,
        CancellationToken ct = default) =>
        throw new NotSupportedException("no excursion here is answered");

    public int? OrdinalOf(Guid? excursionId) =>
        excursionId is { } id && _excursionOrdinals.TryGetValue(id, out var ordinal) ? ordinal : null;

    private static Guid OrdinalGuid(int ordinal) =>
        Guid.Parse($"00000000-0000-0000-0001-{ordinal:D12}");
}
