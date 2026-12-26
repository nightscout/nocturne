using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Shared.Caching;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// Singleton cache for per-tenant audit configuration.
/// Uses IDbContextFactory to query the database on cache miss or TTL expiry.
/// </summary>
public sealed class TenantAuditConfigCache : ITenantAuditConfigCache
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private readonly IDbContextFactory<NocturneDbContext> _contextFactory;
    private readonly ConcurrentDictionary<Guid, (TenantAuditConfig Config, DateTime CachedAt)> _cache = new();
    private readonly CacheLoads<Guid> _loads = new();

    /// <inheritdoc />
    public TenantAuditConfigCache(IDbContextFactory<NocturneDbContext> contextFactory)
    {
        _contextFactory = contextFactory;
    }

    /// <inheritdoc />
    public async Task<TenantAuditConfig> GetConfigAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (_cache.TryGetValue(tenantId, out var entry) && DateTime.UtcNow - entry.CachedAt < CacheTtl)
        {
            return entry.Config;
        }

        return await _loads.RunAsync(tenantId, async load =>
        {
            await using var context = await _contextFactory.CreateDbContextAsync(ct);
            var entity = await context.TenantAuditConfig
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);

            var config = entity is not null
                ? new TenantAuditConfig(entity.ReadAuditEnabled, entity.ReadAuditRetentionDays, entity.MutationAuditRetentionDays)
                : TenantAuditConfig.Unset;

            load.StoreUnlessCleared(() => _cache[tenantId] = (config, DateTime.UtcNow));
            return config;
        });
    }

    /// <inheritdoc />
    public void Invalidate(Guid tenantId)
    {
        _loads.Clear(tenantId);
        _cache.TryRemove(tenantId, out _);
    }
}
