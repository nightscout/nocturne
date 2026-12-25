namespace Nocturne.Core.Contracts.Audit;

/// <summary>
/// Cached per-tenant audit configuration. Defaults to disabled with no retention limits.
/// </summary>
public record TenantAuditConfig(bool ReadAuditEnabled, int? ReadAuditRetentionDays, int? MutationAuditRetentionDays)
{
    /// <summary>What a tenant that has stored no configuration is read as.</summary>
    public static readonly TenantAuditConfig Unset = new(false, null, null);
}

/// <summary>
/// Caches per-tenant audit configuration with TTL eviction.
/// Singleton — uses IDbContextFactory for DB access.
/// </summary>
public interface ITenantAuditConfigCache
{
    Task<TenantAuditConfig> GetConfigAsync(Guid tenantId, CancellationToken ct = default);
    void Invalidate(Guid tenantId);
}
