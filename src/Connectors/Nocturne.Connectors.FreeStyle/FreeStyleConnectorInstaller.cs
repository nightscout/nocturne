using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.FreeStyle.Configurations;
using Nocturne.Connectors.FreeStyle.Services;

namespace Nocturne.Connectors.FreeStyle;

public class FreeStyleConnectorInstaller()
    : ConnectorInstaller<LibreLinkUpConnectorConfiguration, LibreConnectorService, LibreLinkAuthTokenProvider>(
        new ConnectorOptions
        {
            DefaultServer = LibreLinkUpConstants.ServerOf(LibreLinkUpConstants.Configuration.DefaultRegion),
            ServerMapping = LibreLinkUpConstants.ServerMapping,
            GetServerRegion = config => ((LibreLinkUpConnectorConfiguration)config).Region,
            AdditionalHeaders = new Dictionary<string, string>
            {
                ["Version"] = "4.16.0",
                ["Product"] = "llu.android"
            },
        })
{
    /// <inheritdoc />
    protected override void InstallAdditional(IServiceCollection services, LibreLinkUpConnectorConfiguration config) =>
        services.AddConnectorPeopleReader<LibrePeopleReader>();
}
