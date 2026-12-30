namespace Nocturne.API.Services.AppPush;

internal static class PushServiceRegistration
{
    /// <remarks>
    /// The key goes nowhere but to the address that the operator set: no redirect, and none of the default handlers,
    /// since service discovery would let a <c>services</c> setting replace it. The request carries no cookie and no trace
    /// header. Its loggers are off, and the job logs what became of a push.
    /// </remarks>
    public static IServiceCollection AddPushService(this IServiceCollection services)
    {
        services.AddSingleton<IAppPushSender, PushServiceSender>();
        services.AddHttpClient(PushServiceSender.HttpClientName, client =>
            {
                // The sender has a time of its own, on the clock that the tests can move.
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.MaxResponseContentBufferSize = PushServiceSender.LongestBody;
            })
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ActivityHeadersPropagator = null,
            })
            .ConfigureAdditionalHttpMessageHandlers((handlers, _) => handlers.Clear());
        return services;
    }
}
