using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Eversense.Configurations;
using Nocturne.Connectors.Eversense.Services;

namespace Nocturne.Connectors.Eversense;

public class EversenseConnectorInstaller()
    : ConnectorInstaller<EversenseConnectorConfiguration, EversenseConnectorService, EversenseAuthTokenProvider>(
        new ConnectorOptions
        {
            ServerMapping = new Dictionary<string, string>
            {
                ["US"] = EversenseConstants.Servers.UsData,
                ["OUS"] = EversenseConstants.Servers.OusData
            },
            GetServerRegion = config => ((EversenseConnectorConfiguration)config).Server,
        })
{
    /// <inheritdoc />
    protected override void InstallAdditional(IServiceCollection services, EversenseConnectorConfiguration config) =>
        services.AddConnectorPeopleReader<EversensePeopleReader>();
}
