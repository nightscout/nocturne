using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;

namespace Nocturne.Connectors.GoogleHealth.Configurations;

/// <summary>
/// Enables a tenant's connector exactly while the person has it turned on and it holds a refresh token its
/// instance's Google client can use, so the stored grant decides whether a connector that is on syncs. While the
/// instance has no Google client every tenant reads as disabled, so scheduled polling skips it quietly instead of
/// failing each tenant's sync and marking it unhealthy for something only the operator can fix.
/// </summary>
public sealed class GoogleHealthConfigurationLoader(
    ConnectorConfigurationLoader<GoogleHealthConnectorConfiguration> inner,
    IGoogleHealthPlatformSettings platform)
    : IConnectorConfigurationLoader<GoogleHealthConnectorConfiguration>
{
    public const string NotConnectedMessage = "Not syncing: Google Health is not connected. Connect it again.";

    public const string NoClientMessage =
        "Not syncing: this server has no Google Health client. Ask the server administrator to set one up.";

    public async Task<GoogleHealthConnectorConfiguration> LoadForTenantAsync(CancellationToken ct)
    {
        var configuration = await inner.LoadForTenantAsync(ct);
        if (!configuration.Enabled)
            return configuration;

        var settings = await platform.GetAsync(ct);
        if (!settings.IsConfigured)
            configuration.StopSyncing(NoClientMessage);
        else if (string.IsNullOrWhiteSpace(configuration.RefreshToken) || configuration.IssuedToAnotherClient(settings))
            configuration.StopSyncing(NotConnectedMessage);
        return configuration;
    }
}
