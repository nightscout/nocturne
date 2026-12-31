using Nocturne.API.Extensions;

namespace Nocturne.API.Services.AppPush;

internal static class PushServiceRegistration
{
    public static IServiceCollection AddPushService(this IServiceCollection services)
    {
        services.AddSingleton<IAppPushSender, PushServiceSender>();
        services.AddHttpClient(PushServiceSender.HttpClientName, client =>
            {
                // The sender has a time of its own, on the clock that the tests can move.
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.MaxResponseContentBufferSize = PushServiceSender.LongestBody;
            })
            .ForOneReceiverOnly();
        return services;
    }
}
