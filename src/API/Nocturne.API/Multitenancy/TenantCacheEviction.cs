using Microsoft.Extensions.Caching.Memory;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Docs;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Multitenancy;

/// <summary>
/// The caches that hold a copy of a tenant row: the host resolution
/// (<see cref="TenantResolutionMiddleware"/>), the documentation paths' own
/// (<see cref="ScalarAuthProvider"/>) and the share-link resolution
/// (<see cref="ShareTokenCacheService"/>). A cache added for the tenant row is evicted here.
/// </summary>
public static class TenantCacheEviction
{
    /// <summary>
    /// Evicts every cache of the tenant. Call it once the write has ended, on every write to
    /// a tenant row that adds, removes, renames, activates or deactivates it or changes what the
    /// docs paths or a share link resolve to (<see cref="TenantRowWrites"/> does).
    /// </summary>
    /// <param name="cache">The memory cache the three resolutions keep their copies in.</param>
    /// <param name="slug">The slug the host resolution and the docs paths cached the tenant under.</param>
    /// <param name="shareTokenHash">The tenant's share-token hash, or null when it has none.</param>
    public static void Evict(IMemoryCache cache, string slug, string? shareTokenHash = null)
    {
        TenantResolutionMiddleware.EvictTenant(cache, slug);
        ScalarAuthProvider.EvictTenant(cache, slug);
        if (shareTokenHash is not null)
            ShareTokenCacheService.EvictByHash(cache, shareTokenHash);
    }

    /// <summary><see cref="Evict"/> once <paramref name="unit"/> ends (<see cref="DbUnitOfWork.EvictAtEnd"/>).</summary>
    public static void EvictAtEnd(DbUnitOfWork unit, IMemoryCache cache, string slug, string? shareTokenHash = null) =>
        unit.EvictAtEnd(() => Evict(cache, slug, shareTokenHash));
}
