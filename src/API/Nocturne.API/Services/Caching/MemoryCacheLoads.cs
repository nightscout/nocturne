using System.Runtime.CompilerServices;
using Microsoft.Extensions.Caching.Memory;
using Nocturne.Infrastructure.Shared.Caching;

namespace Nocturne.API.Services.Caching;

/// <summary>
/// Reads through <see cref="IMemoryCache"/> for the values a write evicts: an eviction also keeps a load in progress
/// from storing what it read (<see cref="CacheLoad"/>). A key that <see cref="Evict"/> clears is filled only here.
/// </summary>
/// <remarks>
/// The loads are kept per cache instance, so a writer that holds only the shared cache evicts through it.
/// </remarks>
public static class MemoryCacheLoads
{
    private static readonly ConditionalWeakTable<IMemoryCache, CacheLoads<string>> Loads = new();

    /// <summary>
    /// The value stored under <paramref name="key"/>, a stored null included, or on a miss what
    /// <paramref name="load"/> returns.
    /// </summary>
    /// <inheritdoc cref="LoadAsync{T}" path="/param"/>
    public static async Task<T?> GetOrLoadAsync<T>(
        this IMemoryCache cache, string key, Func<Task<LoadedValue<T>>> load) where T : class =>
        cache.TryGetValue(key, out T? cached) ? cached : await cache.LoadAsync(key, load);

    /// <summary>Runs <paramref name="load"/> whatever is stored, and stores its value.</summary>
    /// <param name="cache">The cache the value is stored in and evicted from.</param>
    /// <param name="key">The key to store under.</param>
    /// <param name="load">Reads the value and says how long it is kept.</param>
    public static Task<T?> LoadAsync<T>(
        this IMemoryCache cache, string key, Func<Task<LoadedValue<T>>> load) where T : class =>
        Loads.GetOrCreateValue(cache).RunAsync(key, async running =>
        {
            var (value, ttl) = await load();
            if (ttl is { } expiry)
                running.StoreUnlessCleared(() => cache.Set(key, value, expiry));
            return value;
        });

    /// <summary>
    /// Removes <paramref name="key"/> and keeps a load of it in progress from storing. Call it after the write commits.
    /// </summary>
    public static void Evict(this IMemoryCache cache, string key)
    {
        Loads.GetOrCreateValue(cache).Clear(key);
        cache.Remove(key);
    }
}

/// <summary>
/// A value read for the cache and how long it is kept. A null <see cref="Ttl"/> returns the value unstored; a null
/// <see cref="Value"/> with a TTL is stored as an answer.
/// </summary>
public readonly record struct LoadedValue<T>(T? Value, TimeSpan? Ttl) where T : class;
