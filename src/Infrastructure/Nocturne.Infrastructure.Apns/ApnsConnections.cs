namespace Nocturne.Infrastructure.Apns;

/// <summary>What may share a connection.</summary>
internal readonly record struct ConnectionIdentity(string Host, KeyIdentity Key);

/// <summary>
/// The open connections to Apple, one pool for each environment, team and key. Apple ties a connection to the team
/// of its first push, and refuses another team on it, and a key that does not belong with the first one.
/// </summary>
/// <remarks>
/// At the limit, the pool that was idle for the longest time closes. A pool that sends is never closed: when all of
/// them send, a new team waits for one that ends.
/// </remarks>
internal sealed class ApnsConnections(Func<HttpMessageInvoker> open, int limit) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ConnectionIdentity, Pool> _pools = [];
    private long _uses;
    private bool _disposed;

    /// <summary>Completes when a pool becomes idle, for the sends that wait for one to close.</summary>
    private TaskCompletionSource _idle = NewSignal();

    private sealed class Pool(HttpMessageInvoker invoker)
    {
        public HttpMessageInvoker Invoker { get; } = invoker;
        public int Sending { get; set; }
        public long LastUse { get; set; }
    }

    /// <summary>The right to send on a pool, which stays open until this is disposed.</summary>
    internal readonly struct Lease(HttpMessageInvoker invoker, Action release) : IDisposable
    {
        public HttpMessageInvoker Invoker { get; } = invoker;

        public void Dispose() => release();
    }

    public async Task<Lease> RentAsync(ConnectionIdentity identity, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Task idle;
            HttpMessageInvoker? closing = null;
            try
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_pools.TryGetValue(identity, out var pool) || (pool = TryOpen(identity, out closing)) is not null)
                    {
                        pool.Sending++;
                        return new Lease(pool.Invoker, () => Release(pool));
                    }

                    idle = _idle.Task;
                }
            }
            finally
            {
                closing?.Dispose();
            }

            await idle.WaitAsync(ct);
        }
    }

    private Pool? TryOpen(ConnectionIdentity identity, out HttpMessageInvoker? closing)
    {
        closing = null;
        if (_pools.Count >= limit)
        {
            var oldest = _pools.Where(entry => entry.Value.Sending == 0).OrderBy(entry => entry.Value.LastUse).FirstOrDefault();
            if (oldest.Value is null)
                return null;
            _pools.Remove(oldest.Key);
            closing = oldest.Value.Invoker;
        }

        return _pools[identity] = new Pool(open());
    }

    private void Release(Pool pool)
    {
        TaskCompletionSource waiting;
        lock (_gate)
        {
            pool.LastUse = ++_uses;
            if (--pool.Sending > 0)
                return;
            waiting = _idle;
            _idle = NewSignal();
        }

        waiting.TrySetResult();
    }

    public void Dispose()
    {
        List<Pool> open;
        lock (_gate)
        {
            _disposed = true;
            open = [.. _pools.Values];
            _pools.Clear();
        }

        _idle.TrySetResult();
        foreach (var pool in open)
            pool.Invoker.Dispose();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
