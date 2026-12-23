using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Nocturne.Infrastructure.Cache.Abstractions;

namespace Nocturne.API.Services.Caching;

/// <summary>
/// The loads of cold cache keys in progress, so concurrent readers of one full key run one load
/// between them. A singleton: a <see cref="TenantCache"/> key already names tenant, partition and
/// demo segment, so two partitions never share a run.
/// </summary>
/// <remarks>
/// A load's factory captures its own caller's request scope and token, so the caller that starts
/// a run awaits its own factory, never anyone else's. A joiner that sees the run cancelled by a
/// token that is not its own starts again; any other failure reaches every joiner.
/// <para>
/// A write commits, then clears. A load that began before the clear may hold what the write replaced, so
/// <see cref="RemoveByPatternAsync"/> also ends the runs of the keys it clears: such a run answers the
/// callers it already has, its value is not cached, and a later reader starts a run of its own. Every
/// clear of a key that <see cref="GetOrSetAsync{T}"/> fills therefore goes through it, never straight to
/// <see cref="ICacheService.RemoveByPatternAsync"/>. Only this process's runs are known, as only this
/// process's cache is cleared.
/// </para>
/// </remarks>
public sealed class CacheFlights
{
    private readonly ConcurrentDictionary<(string Key, Type Type), Flight> _flights = new();

    /// <summary>
    /// Reads <paramref name="key"/> from <paramref name="cache"/>, and on a miss runs one
    /// <paramref name="load"/> between concurrent readers and caches its value for the TTL it returns.
    /// </summary>
    public async Task<T?> GetOrSetAsync<T>(
        ICacheService cache, string key, Func<Task<CacheResult<T>>> load, CancellationToken ct) where T : class =>
        await cache.GetAsync<T>(key, ct)
            ?? await RunAsync(key, async flight =>
            {
                if (await cache.GetAsync<T>(key, ct) is { } again)
                    return again;

                var (value, ttl) = await load();
                if (value is not null && ttl is { } expiry)
                    await flight.StoreUnlessClearedAsync(() => cache.SetAsync(key, value, expiry, ct));
                return value;
            }, ct);

    public Task<T> RunAsync<T>(string key, Func<Task<T>> load, CancellationToken ct) =>
        RunAsync(key, _ => load(), ct);

    /// <summary>
    /// Removes the keys of <paramref name="cache"/> that match <paramref name="pattern"/>
    /// (<see cref="CacheKeyPattern"/>), and ends the runs loading one.
    /// </summary>
    public async Task RemoveByPatternAsync(ICacheService cache, string pattern, CancellationToken ct)
    {
        var matcher = CacheKeyPattern.ToRegex(pattern);
        await EndRunsAsync(matcher);
        await cache.RemoveByPatternAsync(pattern, ct);
        // A run that began between the two may have read the value just removed.
        await EndRunsAsync(matcher);
    }

    private async Task EndRunsAsync(Regex matcher)
    {
        foreach (var running in _flights)
        {
            if (!matcher.IsMatch(running.Key.Key))
                continue;

            await running.Value.ClearAsync();
            _flights.TryRemove(running);
        }
    }

    private async Task<T> RunAsync<T>(string key, Func<Flight, Task<T>> load, CancellationToken ct)
    {
        var slot = (key, typeof(T));
        while (true)
        {
            var landing = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var flight = new Flight(landing.Task);
            var running = _flights.GetOrAdd(slot, flight);
            if (running != flight)
            {
                try
                {
                    return await ((Task<T>)running.Landing).WaitAsync(ct);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    continue;
                }
            }

            T value;
            try
            {
                value = await load(flight);
            }
            catch (Exception ex)
            {
                _flights.TryRemove(KeyValuePair.Create(slot, flight));
                landing.SetException(ex);
                return await landing.Task;
            }

            _flights.TryRemove(KeyValuePair.Create(slot, flight));
            landing.SetResult(value);
            return value;
        }
    }

    /// <summary>One run. Its lock orders the store against the clear, so a clear never misses a store already begun.</summary>
    private sealed class Flight(Task landing)
    {
        private readonly Lock _lock = new();
        private bool _cleared;
        private Task _store = Task.CompletedTask;

        public Task Landing => landing;

        public Task StoreUnlessClearedAsync(Func<Task> store)
        {
            lock (_lock)
                return _cleared ? Task.CompletedTask : _store = store();
        }

        /// <summary>Stops a store that has not begun, and waits for one that has.</summary>
        public async Task ClearAsync()
        {
            Task store;
            lock (_lock)
            {
                _cleared = true;
                store = _store;
            }

            await store.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
