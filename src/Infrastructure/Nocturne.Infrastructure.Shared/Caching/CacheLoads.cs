namespace Nocturne.Infrastructure.Shared.Caching;

/// <summary>
/// The loads of one cache in progress, by key, so a clear can mark each one it overlaps (<see cref="CacheLoad"/>).
/// Concurrent loads of one key each run. Only this process's loads are known.
/// </summary>
public sealed class CacheLoads<TKey> where TKey : notnull
{
    private readonly Lock _lock = new();
    private readonly Dictionary<TKey, HashSet<CacheLoad>> _running = [];

    /// <summary>
    /// Runs <paramref name="load"/>, which reads the value and stores it through the <see cref="CacheLoad"/> it is given.
    /// </summary>
    public async Task<T> RunAsync<T>(TKey key, Func<CacheLoad, Task<T>> load)
    {
        var running = new CacheLoad();
        lock (_lock)
        {
            if (!_running.TryGetValue(key, out var loads))
                _running[key] = loads = [];
            loads.Add(running);
        }

        try
        {
            return await load(running);
        }
        finally
        {
            lock (_lock)
            {
                var loads = _running[key];
                loads.Remove(running);
                if (loads.Count == 0)
                    _running.Remove(key);
            }
        }
    }

    /// <summary>Marks the loads of <paramref name="key"/> in progress. Call it before removing the stored value.</summary>
    public void Clear(TKey key)
    {
        lock (_lock)
        {
            if (!_running.TryGetValue(key, out var loads))
                return;

            foreach (var load in loads)
                load.Clear();
        }
    }
}
