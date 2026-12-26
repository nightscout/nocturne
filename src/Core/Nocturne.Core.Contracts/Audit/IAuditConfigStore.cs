namespace Nocturne.Core.Contracts.Audit;

/// <summary>Reads and writes the current tenant's audit configuration, and reads its soft-delete retention window.</summary>
public interface IAuditConfigStore
{
    /// <summary>The current tenant's stored audit configuration, or <see cref="TenantAuditConfig.Unset"/> when it has none.</summary>
    Task<TenantAuditConfig> GetAsync(CancellationToken ct = default);

    /// <summary>The current tenant's own soft-delete retention days, or null when it has no override row or none set.</summary>
    Task<int?> GetSoftDeleteRetentionDaysAsync(CancellationToken ct = default);

    /// <summary>Creates or replaces the current tenant's audit configuration and returns what is stored.</summary>
    Task<TenantAuditConfig> SaveAsync(TenantAuditConfig config, CancellationToken ct = default);
}
