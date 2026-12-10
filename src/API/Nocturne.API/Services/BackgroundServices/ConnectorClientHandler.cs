using System.Net.Http.Headers;
using System.Net.WebSockets;
using Nocturne.Connectors.Core.Services;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// The handler of a named <see cref="IHttpClientFactory"/> connector client, for a client library that
/// sends without an <see cref="HttpClient"/> the factory built: a WebSocket's handshake, or a
/// connection that builds an <see cref="HttpClient"/> of its own, and the client itself for a library
/// that sends with one it is given (<see cref="GuardedClient"/>). What is sent through either passes
/// the same <see cref="LinkLocalGuardHandler"/>, <see cref="HeaderValueGuardHandler"/>,
/// <see cref="PinnedConnector"/> and telemetry mark as the client's own requests.
/// </summary>
/// <remarks>
/// The factory owns the handler. An invoker over it is told not to dispose it, and a dispose that
/// reaches it from an <see cref="HttpClient"/> built over it does nothing. A connection that has
/// switched protocols leaves the handler's pool, so the factory retiring the handler does not close it.
/// </remarks>
internal static class ConnectorClientHandler
{
    /// <summary>
    /// The handler of <paramref name="clientName"/>, required to be a connector client's: a
    /// <see cref="LinkLocalGuardHandler"/> in its chain with a <see cref="HeaderValueGuardHandler"/>
    /// beneath it, over a transport that follows no redirects and connects through a
    /// <see cref="PinnedConnector"/>. The factory answers every name with a
    /// handler, and a name's options do not tell a registered client from another once client
    /// defaults configure every name, so the handler itself is read.
    /// </summary>
    /// <exception cref="InvalidOperationException">The handler is not a connector client's.</exception>
    public static HttpMessageHandler Guarded(IHttpMessageHandlerFactory handlers, string clientName)
    {
        var handler = handlers.CreateHandler(clientName);
        if (!IsGuarded(handler))
        {
            throw new InvalidOperationException(
                $"The HTTP client '{clientName}' is not registered as a connector client " +
                "(ConfigureConnectorClient), so nothing is sent through it.");
        }

        return handler;
    }

    /// <summary>
    /// The <see cref="HttpClient"/> of <paramref name="clientName"/>, required to be a connector
    /// client's (<see cref="Guarded"/>), for a client library that sends with a client it is given.
    /// The factory builds every handler of a name from the one registration, so the handler read
    /// here answers for the one the client holds.
    /// </summary>
    /// <exception cref="InvalidOperationException">The client is not a connector client.</exception>
    public static HttpClient GuardedClient(
        IHttpClientFactory clients,
        IHttpMessageHandlerFactory handlers,
        string clientName)
    {
        Guarded(handlers, clientName);
        return clients.CreateClient(clientName);
    }

    /// <summary>
    /// Connects <paramref name="socket"/> with its handshake sent through <paramref name="handler"/>,
    /// which the caller has from <see cref="Guarded"/>.
    /// </summary>
    public static async Task ConnectAsync(
        ClientWebSocket socket,
        Uri uri,
        HttpMessageHandler handler,
        CancellationToken cancellationToken)
    {
        using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
        await socket.ConnectAsync(uri, invoker, cancellationToken);
    }

    /// <summary>
    /// Puts a client's default headers on a socket's handshake. An <see cref="HttpClient"/> adds them,
    /// and its handlers do not.
    /// </summary>
    public static void CarryDefaultHeaders(ClientWebSocketOptions socket, HttpRequestHeaders defaultHeaders)
    {
        foreach (var (name, values) in defaultHeaders.NonValidated)
            socket.SetRequestHeader(name, values.ToString());
    }

    private static bool IsGuarded(HttpMessageHandler? handler)
    {
        var linkLocal = false;
        var headerValues = false;
        for (; handler is DelegatingHandler outer; handler = outer.InnerHandler)
        {
            linkLocal |= outer is LinkLocalGuardHandler;
            headerValues |= linkLocal && outer is HeaderValueGuardHandler;
        }

        return headerValues
            && handler is SocketsHttpHandler { AllowAutoRedirect: false, ConnectCallback.Target: PinnedConnector };
    }
}
