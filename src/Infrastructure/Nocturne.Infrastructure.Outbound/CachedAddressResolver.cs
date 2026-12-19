using System.Net;

namespace Nocturne.Infrastructure.Outbound;

/// <summary>
/// Reuses a recent answer of an <see cref="OutboundDestination.AddressResolver"/> for a host, so a
/// burst of requests to one host sends one lookup rather than one each.
/// </summary>
/// <remarks>
/// For a check that only refuses early and legibly. <see cref="PinnedConnector"/> still resolves
/// fresh on every connection, which is why an answer up to <see cref="Lifetime"/> old is safe here:
/// the socket is checked again against the address it opens. An answer with no addresses, or a
/// lookup that throws, is not kept, so a transient DNS failure is looked up again on the next call.
/// Callers that ask while a lookup is in flight share it, and a caller that cancels leaves it
/// running for the others.
/// </remarks>
public sealed class CachedAddressResolver(
    OutboundDestination.AddressResolver inner, TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public OutboundDestination.AddressResolver Resolver => ResolveAsync;

    private async ValueTask<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        Task<IReadOnlyList<IPAddress>> lookup;
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (_entries.TryGetValue(host, out var entry) && !entry.IsExpiredAt(now))
            {
                lookup = entry.Lookup;
            }
            else
            {
                // Stryker disable once Statement : pruning only bounds memory, since an expired entry is looked up again either way
                foreach (var expired in _entries.Where(pair => pair.Value.IsExpiredAt(now)).ToList())
                    _entries.Remove(expired.Key);

                entry = new Entry();
                _entries[host] = entry;
                lookup = entry.Lookup = LookUpAsync(host, entry);
            }
        }

        return await lookup.WaitAsync(ct);
    }

    private async Task<IReadOnlyList<IPAddress>> LookUpAsync(string host, Entry entry)
    {
        // Entry.Lookup is assigned after this method returns its task, and Forget removes an entry
        // that has to be in the map by then, so the lookup must not finish on the caller's stack.
        await Task.Yield();

        IReadOnlyList<IPAddress> addresses;
        try
        {
            addresses = await inner(host, CancellationToken.None);
        }
        catch
        {
            Forget(host);
            throw;
        }

        if (addresses.Count == 0)
            Forget(host);
        else
            lock (_gate)
                entry.ExpiresAt = time.GetUtcNow() + Lifetime;

        return addresses;
    }

    private void Forget(string host)
    {
        lock (_gate)
            _entries.Remove(host);
    }

    private sealed class Entry
    {
        public Task<IReadOnlyList<IPAddress>> Lookup { get; set; } = null!;

        /// <summary>Null while the lookup is in flight, which is never expired.</summary>
        public DateTimeOffset? ExpiresAt { get; set; }

        public bool IsExpiredAt(DateTimeOffset now) => ExpiresAt <= now;
    }
}
