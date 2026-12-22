using Microsoft.Extensions.Caching.Memory;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The treatments this process has reported skipping on a connector's recent route
/// (<see cref="TreatmentDecomposer.SelectForRepublishAsync"/>), by tenant and legacy id. A record stays in
/// the recent window for many syncs, so it is reported on the first only. The memo is bounded and forgets a
/// record after <see cref="Expiry"/>, longer than the window, so a restart or an evicted entry reports it
/// once more at most.
/// </summary>
internal sealed class SkippedTreatmentMemo : IDisposable
{
    private const int Capacity = 10_000;

    private static readonly TimeSpan Expiry = TimeSpan.FromDays(1);

    // Stryker disable once Initializer : the bound shows only once the memo holds more records than a unit test writes
    private readonly MemoryCache _reported = new(new MemoryCacheOptions { SizeLimit = Capacity });

    /// <summary>Records <paramref name="legacyId"/> of <paramref name="tenantId"/>, and whether it was not yet recorded.</summary>
    public bool IsFirst(Guid tenantId, string legacyId)
    {
        var key = (tenantId, legacyId);
        if (_reported.TryGetValue(key, out _))
            return false;

        // Stryker disable once Boolean : only the key's presence is read, never the value
        _reported.Set(key, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = Expiry });
        return true;
    }

    public void Dispose() => _reported.Dispose();
}
