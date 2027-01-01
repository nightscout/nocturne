using Microsoft.Extensions.Caching.Memory;
using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Security;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Resolves a tenant from its public share token, with a short-lived cache to keep
/// repeated reads off the database. Used by <see cref="Multitenancy.TenantResolutionMiddleware"/>
/// when a request arrives on the <c>{token}.share.{baseDomain}</c> host.
/// </summary>
/// <remarks>
/// Only successful lookups are cached (2-minute TTL). Misses are never cached: a brute-force
/// sweep uses distinct tokens, so caching misses would bloat memory without preventing the
/// per-token database hit — that is the job of rate limiting. Call <see cref="EvictByHash(string)"/> when a
/// token is rotated or removed so the previous link stops resolving immediately.
///
/// The token is only ever stored and cached as its SHA-256 digest, so neither the database nor the
/// cache holds a value that can be replayed as a share link.
/// </remarks>
public sealed class ShareTokenCacheService : IShareTokenResolver
{
    private readonly IMemoryCache _cache;
    private readonly ITenantRepository _tenants;
    private readonly ILogger<ShareTokenCacheService> _logger;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(2);

    public ShareTokenCacheService(
        IMemoryCache cache,
        ITenantRepository tenants,
        ILogger<ShareTokenCacheService> logger)
    {
        _cache = cache;
        _tenants = tenants;
        _logger = logger;
    }

    /// <summary>
    /// Resolves the tenant owning the given share token, or <see langword="null"/> if no
    /// active or inactive tenant holds it.
    /// </summary>
    public Task<TenantContext?> ResolveByTokenAsync(string token) =>
        ResolveAsync(token, recordAccess: true, CancellationToken.None);

    /// <inheritdoc />
    public Task<TenantContext?> ResolveWithoutRecordingAccessAsync(string token, CancellationToken ct) =>
        ResolveAsync(token, recordAccess: false, ct);

    private Task<TenantContext?> ResolveAsync(string token, bool recordAccess, CancellationToken ct)
    {
        var tokenHash = CredentialHash.ShareToken(token);
        return _cache.GetOrLoadAsync(CacheKey(tokenHash), () => LoadAsync(tokenHash, recordAccess, ct));
    }

    private async Task<LoadedValue<TenantContext>> LoadAsync(string tokenHash, bool recordAccess, CancellationToken ct)
    {
        var tenant = await _tenants.FindByShareTokenHashAsync(tokenHash, ct);

        if (tenant == null)
            return default;

        // Stamp last-accessed on the database-hit path only: successful resolutions are
        // cached for CacheTtl, so the write is debounced to at most once per TTL per token.
        // Skipped for inactive tenants, whose requests are refused before anything is served,
        // and non-fatal: the stamp is bookkeeping and must not fail the resolve. Callers that
        // are not serving the share pass recordAccess: false — the value is shown to the owner
        // as "Last viewed", so anything other than a real view is a lie about who opened a link.
        //
        // The stamp can wait for a rotate or disable that holds the row, and that change can evict before this resolve
        // goes on. So a token replaced meanwhile is no link, and a stamp that failed, which leaves that unknown, is
        // answered but not cached.
        var tenantContext = tenant.ToContext();
        if (recordAccess && tenant.IsActive)
        {
            try
            {
                if (!await _tenants.RecordShareAccessAsync(tenant.Id, tokenHash, DateTime.UtcNow, ct))
                    return default;
            }
            catch (Microsoft.EntityFrameworkCore.DbUpdateException ex)
            {
                _logger.LogWarning(ex, "Failed to stamp share_last_accessed_at for tenant {TenantId}", tenant.Id);
                return new(tenantContext, Ttl: null);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(ex, "Failed to stamp share_last_accessed_at for tenant {TenantId}", tenant.Id);
                return new(tenantContext, Ttl: null);
            }
        }

        return new(tenantContext, CacheTtl);
    }

    /// <summary>
    /// Evicts the cached resolution for a stored token digest. Call on rotate or disable, passing
    /// the value held in <c>tenants.share_token</c>.
    /// </summary>
    public void EvictByHash(string tokenHash) => EvictByHash(_cache, tokenHash);

    /// <inheritdoc cref="EvictByHash(string)"/>
    /// <remarks>For a writer that holds the shared cache but not this service.</remarks>
    public static void EvictByHash(IMemoryCache cache, string tokenHash) => cache.Evict(CacheKey(tokenHash));

    private static string CacheKey(string tokenHash) => $"share-token:{tokenHash}";
}
