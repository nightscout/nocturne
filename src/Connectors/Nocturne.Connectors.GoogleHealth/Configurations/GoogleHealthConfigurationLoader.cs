using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.GoogleHealth.Configurations;

/// <summary>
/// Enables a tenant's connector exactly while it holds a refresh token its instance's Google
/// client can use, so the stored grant alone decides whether it syncs. While the instance has no
/// Google client every tenant reads as disabled, so scheduled polling skips it quietly instead of
/// failing each tenant's sync and marking it unhealthy for something only the operator can fix.
/// A connector the inner loader refused for its own reason stays refused.
/// </summary>
public sealed class GoogleHealthConfigurationLoader(
    ConnectorConfigurationLoader<GoogleHealthConnectorConfiguration> inner,
    IGoogleHealthPlatformSettings platform)
    : IConnectorConfigurationLoader<GoogleHealthConnectorConfiguration>
{
    public async Task<GoogleHealthConnectorConfiguration> LoadForTenantAsync(CancellationToken ct)
    {
        var configuration = await inner.LoadForTenantAsync(ct);
        if (configuration.NotSyncingReason is not null)
            return configuration;

        var settings = await platform.GetAsync(ct);
        if (!settings.IsConfigured)
            configuration.StopSyncing(
                ConnectorSyncReason.GoogleHealthNoClient, "Not syncing: this server has no Google Health client.");
        else if (string.IsNullOrWhiteSpace(configuration.RefreshToken))
            configuration.StopSyncing(
                ConnectorSyncReason.GoogleHealthNotConnected, "Not syncing: Google Health is not connected.");
        else if (configuration.IssuedToAnotherClient(settings))
            configuration.StopSyncing(
                ConnectorSyncReason.GoogleHealthClientChanged, "Not syncing: Google Health was connected with another client.");
        else
            configuration.Enabled = true;
        return configuration;
    }
}
