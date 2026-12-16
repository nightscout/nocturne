using Microsoft.Extensions.DependencyInjection.Extensions;
using Nocturne.API.Extensions;

namespace Nocturne.API.Services.Relay;

public static class RelayServiceRegistration
{
    public static IServiceCollection AddRelay(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddOptions<RelayOptions>()
            .Bind(configuration.GetSection(RelayOptions.SectionName))
            .PostConfigure<ILogger<RelayOptions>>((options, logger) =>
                RelayOptions.PinOutsideDevelopment(options, environment, logger));
        services.TryAddSingleton(TimeProvider.System);

        services.AddSingleton<IRelayRegistrationStore, RelayRegistrationStore>();
        services.AddSingleton<RelayClient>();
        services.AddSingleton<RelayEntitlements>();
        services.AddSingleton<RelayConnectionState>();
        services.AddSingleton<RelayWakeup>();
        services.AddSingleton<RelayConnector>();
        services.AddSingleton<RelayStatusReader>();
        services.AddSingleton<IRelaySignInSwitch, RelaySignInSwitch>();
        services.AddSingleton<RelaySignIn>();
        services.AddSingleton<IRelaySignIn>(provider => provider.GetRequiredService<RelaySignIn>());
        services.AddSingleton<IRelaySocketConnector, ClientWebSocketConnector>();
        services.AddSingleton<RelayWorker>();
        services.AddHostedService(provider => provider.GetRequiredService<RelayWorker>());
        services.AddScheduledJob<RelayEndingNoticeJob>();

        // The relay is Nocturne Relay's own address, which no member and, outside Development, no
        // operator can set, so it needs no address pin. Redirects are off: a proof is bound to the
        // URL it was made for.
        services.AddHttpClient(RelayClient.HttpClientName, client => client.Timeout = RelayClient.Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            });

        return services;
    }
}
