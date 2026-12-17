namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The relay's flood limit as it is in nocturne-cloud (<c>InstanceSocketSession.FrameAllowance</c>):
/// a bucket of <see cref="Burst"/> frames refilled at <see cref="PerSecond"/>. A frame that finds it
/// empty closes the socket with 1008. <see cref="FakeRelay"/> enforces it, and
/// <see cref="RelayFrameBudgetTests"/> holds the instance's own budget against it.
/// </summary>
internal sealed class RelayFloodLimit(TimeProvider time)
{
    public const int PerSecond = 5;
    public const int Burst = 10;

    private double _tokens = Burst;
    private long _refilledAt = time.GetTimestamp();

    public bool TryTake()
    {
        var now = time.GetTimestamp();
        _tokens = Math.Min(Burst, _tokens + time.GetElapsedTime(_refilledAt, now).TotalSeconds * PerSecond);
        _refilledAt = now;
        if (_tokens < 1)
            return false;

        _tokens--;
        return true;
    }
}
