using Microsoft.Extensions.DependencyInjection.Extensions;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Jobs;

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
        services.AddSingleton<RelayPlanCheck>();
        services.AddSingleton<RelayHealthService>();
        services.AddSingleton<IRelayChannelGate, RelayChannelGate>();
        services.AddSingleton<IRelaySignInSwitch, RelaySignInSwitch>();
        services.AddSingleton<RelaySignIn>();
        services.AddSingleton<IRelaySignIn>(provider => provider.GetRequiredService<RelaySignIn>());
        services.AddSingleton<IRelaySocketConnector, ClientWebSocketConnector>();
        services.AddSingleton<RelayChat>();
        services.AddSingleton<IRelayDiscordStore, RelayDiscordStore>();
        services.AddSingleton<RelayDiscordSender>();
        services.AddSingleton<RelayDiscordLinks>();
        services.AddScoped<IRelayDiscordNotice, RelayDiscordNotice>();
        services.AddSingleton<RelayDiscordNoticeSweep>();
        services.AddSingleton<IScheduledJob>(provider => provider.GetRequiredService<RelayDiscordNoticeSweep>());
        services.AddSingleton<IRelayDiscordLinkNotices>(provider => provider.GetRequiredService<RelayDiscordNoticeSweep>());
        services.AddHostedService<RelayInboundForwarder>();
        services.AddHostedService<RelayDirectorySync>();
        services.AddSingleton<RelayWorker>();
        services.AddHostedService(provider => provider.GetRequiredService<RelayWorker>());
        services.AddScheduledJob<RelayEndingNoticeJob>();
        services.AddScoped<IRelayNoticeOutbox, RelayNoticeOutbox>();
        services.AddSingleton<RelayOutageNoticeJob>();
        services.AddSingleton<IScheduledJob>(provider => provider.GetRequiredService<RelayOutageNoticeJob>());
        services.AddSingleton<IRelayOutageNotices>(provider => provider.GetRequiredService<RelayOutageNoticeJob>());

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
