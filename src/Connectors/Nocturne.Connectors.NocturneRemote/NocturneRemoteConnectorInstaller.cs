using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Connectors.NocturneRemote.Services;

namespace Nocturne.Connectors.NocturneRemote;

public class NocturneRemoteConnectorInstaller()
    : TenantUrlConnectorInstaller<NocturneRemoteConnectorConfiguration, NocturneRemoteConnectorService>(
        new ConnectorOptions(),
        config => config.Url)
{
    /// <summary>The client the real-time listener's negotiate request and every SignalR transport send through.</summary>
    public const string RealtimeHttpClientName = "NocturneRemoteRealtime";

    protected override void InstallAdditional(
        IServiceCollection services,
        NocturneRemoteConnectorConfiguration config)
    {
        services.TryAddSingleton<RecordLookups>();
        ConfigureClient(services.AddHttpClient(RealtimeHttpClientName), config);
    }
}
