using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;

namespace Nocturne.Connectors.GoogleHealth.Configurations;

/// <summary>
/// Enables a tenant's connector exactly while it holds a refresh token its instance's Google
/// client can use, so the stored grant alone decides whether it syncs. While the instance has no
/// Google client every tenant reads as disabled, so scheduled polling skips it quietly instead of
/// failing each tenant's sync and marking it unhealthy for something only the operator can fix.
/// </summary>
public sealed class GoogleHealthConfigurationLoader(
    ConnectorConfigurationLoader<GoogleHealthConnectorConfiguration> inner,
    IGoogleHealthPlatformSettings platform)
    : IConnectorConfigurationLoader<GoogleHealthConnectorConfiguration>
{
    public const string NotConnectedMessage = "Not syncing: Google Health is not connected. Connect it again.";

    public async Task<GoogleHealthConnectorConfiguration> LoadForTenantAsync(CancellationToken ct)
    {
        var configuration = await inner.LoadForTenantAsync(ct);
        var settings = await platform.GetAsync(ct);
        configuration.Enabled = settings.IsConfigured &&
            !string.IsNullOrWhiteSpace(configuration.RefreshToken) &&
            !configuration.IssuedToAnotherClient(settings);
        configuration.NotSyncingReason = configuration.Enabled
            ? null
            : configuration.NotSyncingReason ?? NotConnectedMessage;
        return configuration;
    }
}
