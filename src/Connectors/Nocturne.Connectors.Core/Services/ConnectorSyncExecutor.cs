using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     Runs one connector's sync: loads the tenant's config through
///     <see cref="IConnectorConfigurationLoader{TConfig}"/>, refuses one the loader decided not to sync,
///     and delegates to the service.
/// </summary>
public class ConnectorSyncExecutor<TService, TConfig> : IConnectorSyncExecutor
    where TService : class, IConnectorService<TConfig>
    where TConfig : BaseConnectorConfiguration
{
    /// <inheritdoc />
    /// <seealso cref="ConnectorRegistrationAttribute.DeclaredOn"/>
    public string ConnectorId { get; } =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(TConfig)).ConnectorId;

    public async Task<SyncResult> ExecuteSyncAsync(
        IServiceProvider scopeProvider,
        SyncRequest request,
        CancellationToken ct,
        ISyncProgressReporter? progressReporter = null)
    {
        var loader = scopeProvider.GetRequiredService<IConnectorConfigurationLoader<TConfig>>();

        var config = await loader.LoadForTenantAsync(ct);
        if (!config.Enabled)
        {
            var reason = config.NotSyncingReason ?? ConnectorSyncReason.TurnedOff;
            var detail = config.NotSyncingDetail ?? "Not syncing: the connector is turned off.";
            return new SyncResult { Success = false, Reason = reason, Message = detail, Errors = { detail } };
        }

        var tenantId = scopeProvider.GetService<ITenantAccessor>()?.TenantId ?? Guid.Empty;
        using var call = ConnectorCall.Enter(tenantId, config);
        var service = scopeProvider.GetRequiredService<TService>();
        return await service.SyncDataAsync(request, config, ct, progressReporter);
    }
}
