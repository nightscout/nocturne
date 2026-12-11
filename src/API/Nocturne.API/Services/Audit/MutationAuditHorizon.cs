using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Services.Audit;

/// <summary>
/// The earliest time from which the scope tenant's mutation audit log still holds every row a person
/// wrote: <see cref="AuditRetentionJob"/> purges older rows at the tenant's effective window
/// (<see cref="AuditRetentionPolicy.ResolveMutationDays"/>). Null when no purge applies.
/// </summary>
/// <remarks>
/// The window is today's setting. A window that was shorter before and has since been lengthened
/// purged rows this horizon reads as still held.
/// </remarks>
public sealed class MutationAuditHorizon(
    ITenantAccessor tenant, ITenantAuditConfigCache configs, IConfiguration configuration, TimeProvider time)
{
    public async Task<DateTime?> CompleteSinceAsync(CancellationToken ct)
    {
        var config = await configs.GetConfigAsync(tenant.TenantId, ct);
        return AuditRetentionPolicy.ResolveMutationDays(config.MutationAuditRetentionDays, configuration) is { } days
            ? time.GetUtcNow().UtcDateTime.AddDays(-days)
            : null;
    }
}
