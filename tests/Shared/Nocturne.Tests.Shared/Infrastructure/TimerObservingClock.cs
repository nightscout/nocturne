using Microsoft.Extensions.Time.Testing;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>The due time and period a timer was made with, or was moved to by <see cref="ITimer.Change"/>.</summary>
public readonly record struct TimerSpec(TimeSpan DueTime, TimeSpan Period)
{
    public bool IsOneShot => Period == Timeout.InfiniteTimeSpan;
}

/// <summary>
/// A fake clock that tells a test when code under test made a timer or moved one, which a test cannot
/// otherwise see: a code path that waits on the clock is parked exactly once its timer exists, and a
/// deadline is current once its timer has been moved. Waiting for that, rather than for wall time, is
/// what makes advancing the clock safe. Each wait and count takes a filter on <see cref="TimerSpec"/>
/// so the test sees only the timers it cares about.
/// </summary>
public sealed class TimerObservingClock : FakeTimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<TimerSpec> _created = [];
    private readonly List<TimerSpec> _changed = [];
    private readonly List<Waiter> _waiters = [];

    public TimerObservingClock()
    {
    }

    public TimerObservingClock(DateTimeOffset start) : base(start)
    {
    }

    /// <summary>Raised synchronously, on the thread that makes the timer.</summary>
    public event Action<TimerSpec>? TimerCreated;

    public int Created(Func<TimerSpec, bool>? match = null) => Count(_created, match);

    public int Changed(Func<TimerSpec, bool>? match = null) => Count(_changed, match);

    /// <summary>
    /// Returns once at least <paramref name="count"/> timers matching <paramref name="match"/> have been made in all.
    /// <paramref name="description"/> is what was awaited, as the clause after "waiting for", for the timeout message.
    /// </summary>
    public Task WaitForCreatedAsync(
        int count, Func<TimerSpec, bool>? match = null, string? description = null, TimeSpan? patience = null,
        CancellationToken cancellationToken = default) =>
        WaitAsync(_created, "made", count, match, description, patience, cancellationToken);

    /// <summary>Returns once at least <paramref name="count"/> moves matching <paramref name="match"/> have been made in all.</summary>
    /// <inheritdoc cref="WaitForCreatedAsync"/>
    public Task WaitForChangedAsync(
        int count, Func<TimerSpec, bool>? match = null, string? description = null, TimeSpan? patience = null,
        CancellationToken cancellationToken = default) =>
        WaitAsync(_changed, "moved", count, match, description, patience, cancellationToken);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        var spec = new TimerSpec(dueTime, period);
        Record(_created, spec);
        TimerCreated?.Invoke(spec);
        return new ObservedTimer(timer, this);
    }

    private void Record(List<TimerSpec> list, TimerSpec spec)
    {
        List<Waiter> ready;
        lock (_gate)
        {
            list.Add(spec);
            ready = _waiters.Where(w => ReferenceEquals(w.List, list) && Holds(w)).ToList();
            _waiters.RemoveAll(ready.Contains);
        }

        foreach (var waiter in ready)
            waiter.Done.TrySetResult();
    }

    private int Count(List<TimerSpec> list, Func<TimerSpec, bool>? match)
    {
        lock (_gate)
            return list.Count(spec => match?.Invoke(spec) ?? true);
    }

    private bool Holds(Waiter waiter) => waiter.List.Count(spec => waiter.Match?.Invoke(spec) ?? true) >= waiter.Count;

    private async Task WaitAsync(
        List<TimerSpec> list, string verb, int count, Func<TimerSpec, bool>? match, string? description, TimeSpan? patience,
        CancellationToken cancellationToken)
    {
        var waiter = new Waiter(list, match, count, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate)
        {
            if (Holds(waiter))
                return;
            _waiters.Add(waiter);
        }

        var limit = patience ?? Eventually.DefaultPatience;
        try
        {
            await waiter.Done.Task.WaitAsync(limit, cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            lock (_gate)
                _waiters.Remove(waiter);
            if (ex is OperationCanceledException)
                throw;
            throw new TimeoutException(
                $"Timed out after {limit.TotalSeconds:0.#} s waiting for {description ?? $"{count} matching timers to be {verb}"}; saw {Count(list, match)}.");
        }
    }

    private sealed record Waiter(List<TimerSpec> List, Func<TimerSpec, bool>? Match, int Count, TaskCompletionSource Done);

    private sealed class ObservedTimer(ITimer inner, TimerObservingClock clock) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            var changed = inner.Change(dueTime, period);
            clock.Record(clock._changed, new TimerSpec(dueTime, period));
            return changed;
        }

        public void Dispose() => inner.Dispose();

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
