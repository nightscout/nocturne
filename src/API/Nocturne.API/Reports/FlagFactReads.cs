using System.Collections.Concurrent;
using Nocturne.API.Services.Caching;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using static Nocturne.API.Helpers.ExecutionFlow;

namespace Nocturne.API.Reports;

/// <summary>
/// The background reads that warm the keeps <see cref="FlagFactEvaluator"/> serves, for every request in the process,
/// under one limit.
/// </summary>
/// <remarks>
/// <para>
/// A request reads no flag fact itself, so the limit, sized to the core count, holds only these reads: many staff
/// opening the People page at once cannot hold more of the pool than that between them, and no request waits behind
/// them.
/// </para>
/// <para>
/// A background read outlives its request, so it starts without the request's execution context and runs in a scope
/// of its own from the root (<see cref="TenantJobScope.OpenFor(IServiceScopeFactory, TenantReader, string)"/>), for the
/// reader captured from the overview's scope for the person: it reads what that scope reads, its keep lands in that
/// reader's partition, and it never touches the request's scope. Two reads of one keep merge through the person's cache
/// (<see cref="ITenantCache.GetOrCreateLocalAsync{T}(string, Func{Task{T}}, TimeSpan, Func{T, bool}, CancellationToken)"/>),
/// before either waits on the limit.
/// </para>
/// </remarks>
internal sealed class FlagFactReads
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<FlagFactReads> _logger;
    private readonly SemaphoreSlim _limit;
    private readonly ConcurrentDictionary<Task, byte> _running = new();
    private int _kept;
    private int _failed;
    private int _died;
    private int _waiting;

    public FlagFactReads(IServiceScopeFactory scopes, TimeProvider time, ILogger<FlagFactReads> logger)
        : this(scopes, time, logger, Environment.ProcessorCount)
    {
    }

    internal FlagFactReads(IServiceScopeFactory scopes, TimeProvider time, ILogger<FlagFactReads> logger, int size)
    {
        _scopes = scopes;
        _time = time;
        _logger = logger;
        Size = size;
        _limit = new SemaphoreSlim(size, size);
    }

    /// <summary>The most reads that run at once.</summary>
    public int Size { get; }

    /// <inheritdoc cref="FlagFactReadCounts"/>
    internal FlagFactReadCounts Counts => new(
        Volatile.Read(ref _kept), Volatile.Read(ref _failed), Volatile.Read(ref _died), Size - _limit.CurrentCount, Volatile.Read(ref _waiting));

    /// <summary>
    /// A read to keep for a person, and the reader and key it is kept under. For a read of the condition's days before its
    /// days to now, <paramref name="Current"/> is the read of the days to now. That read is kept first, and the days before
    /// are read back from the instant it was read, so the two periods meet. The keep of the days before holds the figures it
    /// was read back from (<see cref="FlagFactKeep.ToNow"/>).
    /// </summary>
    internal sealed record Warm(
        Guid TenantId,
        TenantReader Reader,
        FlagFactCondition Condition,
        ReportReadShape Shape,
        IReadOnlySet<string> Granted,
        string Key,
        TimeSpan Life,
        Warm? Current = null);

    /// <summary>Starts <paramref name="warms"/> in the background and returns at once.</summary>
    public void Start(IReadOnlyList<Warm> warms)
    {
        if (warms.Count == 0)
            return;

        var run = WithoutFlow(() => Task.Run(() => Task.WhenAll(warms.Select(warm => CountedAsync(WarmAsync(warm))))));
        _running.TryAdd(run, 0);
        WithoutFlow(() => run.ContinueWith(
            finished =>
            {
                _running.TryRemove(finished, out _);
                if (finished.Exception is { } defect)
                    _logger.LogError(defect, "A background flag fact read failed");
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default));
    }

    /// <summary>Completes when every background read started so far has finished.</summary>
    internal async Task WhenIdleAsync()
    {
        while (!_running.IsEmpty)
            await Task.WhenAll(_running.Keys).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    /// <summary><paramref name="warm"/>, counted as died when it ends with nothing kept.</summary>
    private async Task CountedAsync(Task warm)
    {
        try
        {
            await warm;
        }
        finally
        {
            if (!warm.IsCompletedSuccessfully)
                Interlocked.Increment(ref _died);
        }
    }

    private async Task WarmAsync(Warm warm)
    {
        await using var scope = TenantJobScope.OpenFor(_scopes, warm.Reader, FlagFactEvaluator.AuditEndpoint);
        var services = scope.ServiceProvider;
        var cache = services.GetRequiredService<ITenantCache>();
        if (warm.Current is not { } current)
        {
            await KeptAsync(warm, cache, services);
            return;
        }

        var toNow = await KeptAsync(current, cache, services);
        await cache.GetOrCreateLocalAsync(
            warm.Key,
            async () => toNow.Figures is null
                ? new FlagFactKeep(null, toNow.ReadAt)
                : (await LimitedAsync(() => KeepAsync(warm, services, toNow.ReadAt))) with { ToNow = toNow.Figures },
            warm.Life,
            keep => keep.ReadAt == toNow.ReadAt,
            CancellationToken.None);
    }

    /// <summary>The keep of <paramref name="warm"/>, read now unless one is held that is not yet due to be read again.</summary>
    private Task<FlagFactKeep> KeptAsync(Warm warm, ITenantCache cache, IServiceProvider services)
    {
        var refresh = warm.Life * FlagFactEvaluator.RefreshAfter;
        return cache.GetOrCreateLocalAsync(
            warm.Key,
            () => LimitedAsync(() => KeepAsync(warm, services, anchor: null)),
            warm.Life,
            keep => _time.GetUtcNow() - keep.ReadAt < refresh,
            CancellationToken.None);
    }

    private async Task<T> LimitedAsync<T>(Func<Task<T>> read)
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            await _limit.WaitAsync();
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }

        try
        {
            return await read();
        }
        finally
        {
            _limit.Release();
        }
    }

    /// <summary>
    /// The person's read, or a failed keep when it fails, logged once for the keep it makes. With <paramref name="anchor"/>,
    /// the instant the days to now were read at, the read covers the days before them and is kept under that instant.
    /// </summary>
    private async Task<FlagFactKeep> KeepAsync(Warm warm, IServiceProvider services, DateTimeOffset? anchor)
    {
        var now = anchor ?? _time.GetUtcNow();
        var to = anchor is null
            ? now
            : now.AddDays(-(warm.Condition.Days ?? throw new InvalidOperationException(
                $"{warm.Condition.Dataset.Name}.{warm.Condition.Field.Name} has no days, so no days before them")));
        try
        {
            var figures = await FlagFactEvaluator.ReadAsync(warm.Condition, warm.Shape, warm.Granted, services, to, CancellationToken.None);
            Interlocked.Increment(ref _kept);
            return new FlagFactKeep(figures, now);
        }
        // The one person's read is the boundary: whatever fails it, the store or a defect, is kept as a failure for the
        // keep's life, so the person is judged failed rather than read again, and pending, on every call.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Interlocked.Increment(ref _failed);
            _logger.LogError(ex, "Flag facts could not be read for tenant {TenantId}; its rules wait for the next read", warm.TenantId);
            return new FlagFactKeep(null, now);
        }
    }
}

/// <summary>What <see cref="FlagFactReads"/> has done since the host started, and what it holds now.</summary>
/// <param name="Kept">Reads kept with their figures.</param>
/// <param name="Failed">Reads that failed and were kept as failures (<see cref="FlagPersonState.Failed"/>).</param>
/// <param name="Died">Warms that ended with nothing kept, so the people they were for stay pending.</param>
/// <param name="Reading">Reads that hold a slot of the limit now.</param>
/// <param name="Waiting">Reads that wait for a slot now.</param>
internal sealed record FlagFactReadCounts(int Kept, int Failed, int Died, int Reading, int Waiting);
