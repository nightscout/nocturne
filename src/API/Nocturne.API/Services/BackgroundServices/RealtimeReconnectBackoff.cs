using System.Collections.Concurrent;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// When each tenant's real-time listener may connect again, after its connects failed or its
/// connections did not last: <see cref="FirstDelay"/> after the first failure, doubling with each
/// failure in a row up to <see cref="MaxDelay"/>, each wait a random point in the upper half of that.
/// </summary>
/// <remarks>
/// A site that refuses the listener (a 400 to the handshake, a proxy that rejects it, a server that
/// is down) is asked again about twice an hour at most, not on every supervision pass. A connection
/// that lasts <see cref="StableConnection"/> clears the failures, so a site that restarts now and then
/// is reconnected at once. A hold is kept per address, in memory only: the address can carry a secret
/// path or token, and a tenant who changes it is not held for the old one's failures.
/// </remarks>
/// <param name="clock">The clock the holds run on.</param>
/// <param name="jitter">A value in [0, 1] for each wait; <see cref="Random.Shared"/> unless a test fixes it.</param>
internal sealed class RealtimeReconnectBackoff(TimeProvider clock, Func<double> jitter)
{
    internal static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(5);

    internal static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(30);

    /// <summary>How long a connection must last for its loss not to count as a failure.</summary>
    internal static readonly TimeSpan StableConnection = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<Guid, Hold> _holds = new();

    private sealed record Hold(Uri Address, int Failures, DateTimeOffset Until);

    /// <param name="clock">The clock the holds run on.</param>
    public RealtimeReconnectBackoff(TimeProvider clock)
        : this(clock, Random.Shared.NextDouble)
    {
    }

    /// <summary>When the tenant's listener at <paramref name="address"/> may connect again, or null when it may now.</summary>
    public DateTimeOffset? HeldUntil(Guid tenantId, Uri address) =>
        _holds.TryGetValue(tenantId, out var hold) && hold.Address == address && clock.GetUtcNow() < hold.Until
            ? hold.Until
            : null;

    /// <summary>Records a failed connect and answers when the next may be made.</summary>
    public DateTimeOffset Failed(Guid tenantId, Uri address)
    {
        var now = clock.GetUtcNow();
        return _holds.AddOrUpdate(
                tenantId,
                _ => new Hold(address, 1, now + Delay(1, jitter())),
                (_, previous) =>
                {
                    var failures = previous.Address == address ? previous.Failures + 1 : 1;
                    return new Hold(address, failures, now + Delay(failures, jitter()));
                })
            .Until;
    }

    /// <summary>
    /// Records the loss of a connection made at <paramref name="connectedAt"/>, or of one whose connect
    /// was never seen when it is null. Answers null when the connection lasted, which clears the
    /// failures; otherwise the loss counts as a failed connect, and the answer is when the next may be made.
    /// </summary>
    public DateTimeOffset? Lost(Guid tenantId, Uri address, DateTimeOffset? connectedAt)
    {
        if (connectedAt is { } at && clock.GetUtcNow() - at >= StableConnection)
        {
            _holds.TryRemove(tenantId, out _);
            return null;
        }

        return Failed(tenantId, address);
    }

    /// <summary>
    /// The wait after <paramref name="failures"/> failures in a row: <see cref="FirstDelay"/> doubled
    /// for each after the first, capped at <see cref="MaxDelay"/>, scaled into its upper half by
    /// <paramref name="jitter"/>.
    /// </summary>
    internal static TimeSpan Delay(int failures, double jitter)
    {
        var full = TimeBounds.Shorter(MaxDelay, FirstDelay * Math.Pow(2, Math.Clamp(failures - 1, 0, 16)));
        return full * (0.5 + 0.5 * Math.Clamp(jitter, 0, 1));
    }
}
