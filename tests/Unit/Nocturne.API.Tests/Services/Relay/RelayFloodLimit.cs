namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The relay's flood limit as it is in nocturne-cloud (<c>InstanceSocketSession.FrameAllowance</c>,
/// wire protocol v1.4 section 6): a bucket of <see cref="Burst"/> frames refilled at
/// <see cref="PerSecond"/>. A frame that finds it empty closes the socket with 1008. The frames other
/// than sends that carry an id have their own bucket (<see cref="ControlBurst"/>,
/// <see cref="ControlPerSecond"/>), answered with <c>rate_limited</c>. <see cref="FakeRelay"/>
/// enforces the flood limit, and <see cref="RelayFrameBudgetTests"/> holds the instance's own
/// budgets against both.
/// </summary>
internal sealed class RelayFloodLimit(TimeProvider time, int burst = RelayFloodLimit.Burst, int perSecond = RelayFloodLimit.PerSecond)
{
    public const int PerSecond = 50;
    public const int Burst = 100;

    public const int ControlPerSecond = 5;
    public const int ControlBurst = 10;

    private double _tokens = burst;
    private long _refilledAt = time.GetTimestamp();

    public static RelayFloodLimit Control(TimeProvider time) => new(time, ControlBurst, ControlPerSecond);

    public bool TryTake()
    {
        var now = time.GetTimestamp();
        _tokens = Math.Min(burst, _tokens + time.GetElapsedTime(_refilledAt, now).TotalSeconds * perSecond);
        _refilledAt = now;
        if (_tokens < 1)
            return false;

        _tokens--;
        return true;
    }
}
