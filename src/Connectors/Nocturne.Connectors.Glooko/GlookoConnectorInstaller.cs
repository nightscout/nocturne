using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;

namespace Nocturne.Connectors.Glooko;

public class GlookoConnectorInstaller()
    : ConnectorInstaller<GlookoConnectorConfiguration, GlookoConnectorService, GlookoAuthTokenProvider>(
        new ConnectorOptions
        {
            Timeout = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AddResilience = true,
        })
{
    /// <inheritdoc />
    protected override void InstallAdditional(IServiceCollection services, GlookoConnectorConfiguration config)
    {
        services.AddConnectorCredentialVerifier<GlookoCredentialVerifier>();
        services.TryAddScoped<ConnectorConfigurationLoader<GlookoConnectorConfiguration>>();
        services.Replace(ServiceDescriptor.Scoped<IConnectorConfigurationLoader<GlookoConnectorConfiguration>, GlookoConfigurationLoader>());
        services.AddHttpClient(GlookoAuthTokenProvider.RegionLookupClientName)
            .ConfigureConnectorClient(
                null, userAgent: GlookoConstants.UserAgent, timeout: GlookoConstants.RegionLookupTimeout);
    }
}
