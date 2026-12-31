using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Services;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.CareLink;

public class CareLinkConnectorInstaller()
    : ConnectorInstaller<CareLinkConnectorConfiguration, CareLinkConnectorService, CareLinkAuthTokenProvider>(
        new ConnectorOptions
        {
            ServerMapping = new Dictionary<string, string>
            {
                ["EU"] = $"https://{CareLinkConstants.Servers.Eu}",
                ["US"] = $"https://{CareLinkConstants.Servers.Us}",
            },
            GetServerRegion = config => ((CareLinkConnectorConfiguration)config).Server,
        })
{
    protected override void InstallAdditional(IServiceCollection services, CareLinkConnectorConfiguration config) =>
        services.AddHttpClient(nameof(CareLinkConnectorService)).ShowInTelemetry(WithoutPatient);

    /// <summary>The address of <paramref name="request"/> without its query and the username that ends the one of a Guardian.</summary>
    private static string WithoutPatient(Uri request)
    {
        var address = request.GetLeftPart(UriPartial.Path);
        var guardian = address.IndexOf(CareLinkConstants.Endpoints.GuardianData, StringComparison.Ordinal);
        return guardian < 0
            ? address
            : address[..(guardian + CareLinkConstants.Endpoints.GuardianData.Length - 1)] + ConnectorAddress.PathMark;
    }
}
