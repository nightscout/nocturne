using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Jobs;

namespace Nocturne.API.Tests.Services.Jobs;

/// <summary>
/// A clock that counts each move of a one-shot timer made on it; the lease-end deadline is the only one
/// <see cref="JobLeaseRenewal"/> makes. A renewal the ledger granted is not handled until the loop has moved that
/// deadline, and that is the last time the loop reads the clock before it parks on its beat, which a
/// <see cref="PeriodicTimer"/> keeps a tick for if the clock moves first.
/// A test that moves the clock after a granted renewal waits for <see cref="DeadlineMoved"/> first.
/// </summary>
internal sealed class DeadlineTrackingClock : FakeTimeProvider
{
    public DeadlineTrackingClock() { }

    public DeadlineTrackingClock(DateTimeOffset start) : base(start) { }

    /// <summary>Released once for each move of a deadline.</summary>
    public SemaphoreSlim DeadlineMoved { get; } = new(0);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        return period == Timeout.InfiniteTimeSpan ? new MovedTimer(timer, DeadlineMoved) : timer;
    }

    private sealed class MovedTimer(ITimer inner, SemaphoreSlim moved) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            var changed = inner.Change(dueTime, period);
            moved.Release();
            return changed;
        }

        public void Dispose() => inner.Dispose();

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
