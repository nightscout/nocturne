using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Services;

namespace Nocturne.Connectors.GlookoXt;

public class GlookoXtConnectorInstaller()
    : ConnectorInstaller<GlookoXtConnectorConfiguration, GlookoXtConnectorService, GlookoXtAuthTokenProvider>(
        new ConnectorOptions())
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    /// <inheritdoc />
    protected override void InstallAdditional(IServiceCollection services, GlookoXtConnectorConfiguration config)
    {
        services.AddConnectorCredentialVerifier<GlookoXtCredentialVerifier>();
        services.TryAddSingleton<IGlookoXtDataClient, GlookoXtSocketDataClient>();
        services.AddHttpClient(GlookoXtConstants.RealtimeHttpClientName)
            .ConfigureConnectorClient(null, timeout: GlookoXtConstants.RequestTimeout, connectTimeout: ConnectTimeout);

        // No retries: each password request emails another code, and a code works once.
        services.AddHttpClient<GlookoXtLoginClient>()
            .ConfigureConnectorClient(null, timeout: TimeSpan.FromSeconds(30), connectTimeout: ConnectTimeout);
    }
}
