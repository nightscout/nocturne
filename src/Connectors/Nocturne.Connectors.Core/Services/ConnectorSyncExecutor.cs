using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     Runs one connector's sync: loads the tenant's config through
///     <see cref="IConnectorConfigurationLoader{TConfig}"/>, refuses one the loader decided not to sync,
///     and delegates to the service. It is a person's own request, so it ends a
///     <see cref="ConnectorSignInHold"/>, and starts one when the source refuses the sign-in again.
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
        using var reach = PrivateAddressPermit.Enter(config.ApprovedOrigins);
        var service = scopeProvider.GetRequiredService<TService>();

        var holds = scopeProvider.GetRequiredService<ConnectorSignInHold>();
        var held = await holds.FindAsync(config, ct);
        if (held is not null)
            await holds.EndAsync(config, ct);

        var tokenCache = scopeProvider.GetRequiredService<IConnectorTokenCache>();
        var connectorName = ConnectorRegistrationAttribute.DeclaredOn(typeof(TConfig)).ConnectorName;
        tokenCache.SetSignInFailure(connectorName, tenantId, null);

        SyncResult? result = null;
        try
        {
            result = await service.SyncDataAsync(request, config, ct, progressReporter);
            return result;
        }
        finally
        {
            var failure = tokenCache.GetSignInFailure(connectorName, tenantId)
                          ?? (result is { Success: false } ? result.Reason : null);
            if (!await holds.StartIfRefusedAsync(config, failure, earlier: null)
                && held is not null && result is { Success: true })
                await ClearErrorAsync(scopeProvider, connectorName, ct);
        }
    }

    /// <summary>
    ///     Takes back the stored error of a hold this run ended, which says that Nocturne waits for the
    ///     person. The next scheduled run records its own health.
    /// </summary>
    private static async Task ClearErrorAsync(IServiceProvider scopeProvider, string connectorName, CancellationToken ct)
    {
        try
        {
            await scopeProvider
                .GetRequiredKeyedService<IConnectorConfigurationService>(ConnectorServiceKeys.Configuration)
                .UpdateHealthStateAsync(
                    connectorName, lastErrorMessage: string.Empty, lastErrorAt: DateTime.MinValue, isHealthy: true, ct: ct);
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, ct))
        {
            // The sync itself worked, and the next scheduled run records that.
        }
    }
}
