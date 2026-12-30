using System.Collections.Frozen;
using System.Threading.RateLimiting;

namespace Nocturne.Services.Push;

/// <summary>How much the service takes, from one caller and from all. A request over a limit is refused at once.</summary>
internal sealed class CallerLimits : IDisposable
{
    private readonly ConcurrencyLimiter _all;
    private readonly List<RateLimiter> _made = [];
    private readonly FrozenDictionary<string, RateLimiter> _callers;

    public CallerLimits(PushOptions options, Callers callers)
    {
        var limits = options.Limits;
        _all = Made(new ConcurrencyLimiter(new() { PermitLimit = limits.AtOnce, QueueLimit = 0 }));
        _callers = callers.Names.ToFrozenDictionary(caller => caller, _ => RateLimiter.CreateChained(
            Made(new ConcurrencyLimiter(new() { PermitLimit = limits.AtOncePerCaller, QueueLimit = 0 })),
            _all,
            // Last, since it does not take back a permit when a limiter after it refuses.
            Made(new FixedWindowRateLimiter(new()
            {
                PermitLimit = limits.PerMinutePerCaller,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }))));
    }

    /// <summary>The room for one request of a caller, held until the lease is disposed.</summary>
    public RateLimitLease Enter(string caller) => _callers[caller].AttemptAcquire();

    public void Dispose() => _made.ForEach(limiter => limiter.Dispose());

    private T Made<T>(T limiter) where T : RateLimiter
    {
        _made.Add(limiter);
        return limiter;
    }
}
