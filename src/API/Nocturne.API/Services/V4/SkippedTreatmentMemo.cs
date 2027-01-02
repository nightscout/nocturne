using Microsoft.Extensions.Caching.Memory;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The treatments this process has reported skipping of those it read from a Nightscout site, by tenant and
/// legacy id. A record stays in a connector's recent window
/// (<see cref="TreatmentDecomposer.SelectForRepublishAsync"/>) for many syncs, without end on a site that no
/// longer receives data, so it is reported on the first only. A record is forgotten once no sync has read it for
/// <see cref="Expiry"/>. The memo is bounded for the whole process: one a full memo cannot take is reported again.
/// </summary>
internal sealed class SkippedTreatmentMemo : IDisposable
{
    internal const int Capacity = 10_000;

    private static readonly TimeSpan Expiry = TimeSpan.FromDays(1);

    private readonly MemoryCache _reported = new(new MemoryCacheOptions { SizeLimit = Capacity });

    /// <summary>Records <paramref name="legacyId"/> of <paramref name="tenantId"/>, and whether it was not yet recorded.</summary>
    public bool IsFirst(Guid tenantId, string legacyId)
    {
        var key = (tenantId, legacyId);
        if (_reported.TryGetValue(key, out _))
            return false;

        // Stryker disable once Boolean : only the key's presence is read, never the value
        _reported.Set(key, true, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = Expiry });
        return true;
    }

    /// <summary>Whether <paramref name="key"/> of <paramref name="tenantId"/> is recorded.</summary>
    public bool Holds(Guid tenantId, string key) => _reported.TryGetValue((tenantId, key), out _);

    public void Dispose() => _reported.Dispose();
}
