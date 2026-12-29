using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Multitenancy;

/// <summary>
/// Whether the current site is the only one of the server, which an account, an address or a key in the server's
/// own settings is for. On a server with several sites the settings do not say whose they are.
/// </summary>
public interface IOnlySite
{
    /// <summary>
    /// <see cref="InstanceStanding.IsOnlyTenantAsync"/> for the current tenant; false when none is resolved.
    /// </summary>
    Task<bool> IsAsync(CancellationToken ct);
}

/// <inheritdoc cref="IOnlySite"/>
public sealed class OnlySite(ITenantAccessor tenant, ITenantRepository tenants) : IOnlySite
{
    public async Task<bool> IsAsync(CancellationToken ct) =>
        tenant.IsResolved && await InstanceStanding.IsOnlyTenantAsync(tenants, tenant.TenantId, ct);
}
