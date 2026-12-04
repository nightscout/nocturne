using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.API.Services.ConnectorPublishing;

public static class ConnectorConfigurationViewRegistration
{
    /// <remarks>
    ///     Expects <see cref="IConnectorConfigurationService"/> registered: a connector holds it as
    ///     <see cref="ConnectorStoreFailures{TStore}"/> under <see cref="ConnectorServiceKeys.Configuration"/>,
    ///     and the API's controllers and services keep the raw service.
    /// </remarks>
    public static IServiceCollection AddConnectorConfigurationView(this IServiceCollection services) =>
        services.AddKeyedScoped(
            ConnectorServiceKeys.Configuration,
            (provider, _) => ConnectorStoreFailures<IConnectorConfigurationService>.Over(
                provider.GetRequiredService<IConnectorConfigurationService>()));
}
