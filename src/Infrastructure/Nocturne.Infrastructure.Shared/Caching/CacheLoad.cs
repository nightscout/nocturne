namespace Nocturne.Infrastructure.Shared.Caching;

/// <summary>
/// One read of a value to cache. A write commits, then clears the key; a load that began before the clear may hold
/// what the write replaced, so the clear also marks the load, and a marked load answers its caller but stores nothing.
/// </summary>
/// <remarks>
/// The lock orders the store against the clear: a clear waits for a store already begun, so the removal that follows
/// it takes the stored value too. Mark first, then remove.
/// </remarks>
public sealed class CacheLoad
{
    private readonly Lock _lock = new();
    private bool _cleared;

    /// <summary>Runs <paramref name="store"/>, unless a clear marked this load.</summary>
    public void StoreUnlessCleared(Action store)
    {
        lock (_lock)
        {
            if (!_cleared)
                store();
        }
    }

    public void Clear()
    {
        lock (_lock)
            _cleared = true;
    }
}
