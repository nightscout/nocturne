using Microsoft.Extensions.DependencyInjection.Extensions;
using Nocturne.API.Extensions;

namespace Nocturne.API.Services.Relay;

public static class RelayServiceRegistration
{
    public static IServiceCollection AddRelay(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<RelayOptions>(configuration.GetSection(RelayOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);

        services.AddSingleton<IRelayRegistrationStore, RelayRegistrationStore>();
        services.AddSingleton<RelayClient>();
        services.AddSingleton<RelayEntitlements>();
        services.AddSingleton<RelayConnectionState>();
        services.AddSingleton<RelayWakeup>();
        services.AddSingleton<RelayConnector>();
        services.AddSingleton<RelayStatusReader>();
        services.AddSingleton<IRelaySocketConnector, ClientWebSocketConnector>();
        services.AddSingleton<RelayWorker>();
        services.AddHostedService(provider => provider.GetRequiredService<RelayWorker>());
        services.AddScheduledJob<RelayEndingNoticeJob>();

        // The relay is the operator's configured address, not one a user typed, so it needs no
        // address pin. Redirects are off: a proof is bound to the URL it was made for.
        services.AddHttpClient(RelayClient.HttpClientName, client => client.Timeout = RelayClient.Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            });

        return services;
    }
}
