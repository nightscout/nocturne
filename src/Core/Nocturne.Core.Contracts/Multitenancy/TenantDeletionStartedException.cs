namespace Nocturne.Core.Contracts.Multitenancy;

/// <summary>An edit would activate a tenant whose deletion has begun.</summary>
public sealed class TenantDeletionStartedException(Guid tenantId)
    : InvalidOperationException($"The deletion of tenant {tenantId} has started, so it cannot be made active again.")
{
    /// <summary>The problem code an API answers this with.</summary>
    public const string Code = "tenant_deletion_started";
}
