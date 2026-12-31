namespace Nocturne.API.Extensions;

internal static class OneReceiverHttpClientExtensions
{
    /// <summary>
    /// For a client whose request may reach its address only, and hold nothing but what the caller puts in it: no
    /// redirect, no cookie, no trace header, and none of the default handlers, since service discovery would let a
    /// <c>services</c> setting replace the address. Its loggers are off, so the caller logs what became of a request.
    /// </summary>
    public static IHttpClientBuilder ForOneReceiverOnly(this IHttpClientBuilder builder) =>
        builder.RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ActivityHeadersPropagator = null,
            })
            .ConfigureAdditionalHttpMessageHandlers((handlers, _) => handlers.Clear());
}
