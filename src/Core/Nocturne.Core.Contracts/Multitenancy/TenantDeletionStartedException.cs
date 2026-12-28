namespace Nocturne.Core.Contracts.Multitenancy;

/// <summary>A tenant whose deletion has begun cannot be made active again: some of its data is already gone.</summary>
public sealed class TenantDeletionStartedException(Guid tenantId)
    : InvalidOperationException($"The deletion of tenant {tenantId} has started, so it cannot be made active again.")
{
    /// <summary>The problem code an API answers this with.</summary>
    public const string Code = "tenant_deletion_started";
}
