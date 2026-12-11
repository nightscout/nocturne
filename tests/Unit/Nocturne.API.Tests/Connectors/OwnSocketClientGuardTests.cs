using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Tests.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Connectors;

/// <summary>
/// A client that opens a socket of its own (a <c>ClientWebSocket</c>, a SignalR hub connection or the
/// HTTP connection under it, a Socket.IO client) is not built by <c>IHttpClientFactory</c>, so the
/// connector client checks (<see cref="ConnectorClientGuardCoverageTests"/>) do not see it. The
/// server's sources name such a type only in the files listed here, each of which sends the socket
/// through a connector client's handlers.
/// </summary>
/// <remarks>
/// The list says where such a client may be built, not that it is built well: the tests named beside
/// each file hold that, and a second client added to a listed file, sent past the handlers, is not
/// seen. Nor is a client reached without one of these names: a raw <c>Socket</c> or
/// <c>TcpClient</c>, a type of another library, or one of these behind a <c>using</c> alias.
/// <c>ConnectorHttpClientConstructionTests</c> is the same rule for an <c>HttpClient</c> a connector
/// builds itself, read from <c>src/Connectors</c> alone. The desktop tray and the widgets are not
/// read: they run on a member's device and reach the server that member signed in to.
/// </remarks>
[Trait("Category", "Guard")]
public class OwnSocketClientGuardTests
{
    private static readonly string[] ServerSources =
    [
        "src/API", "src/Aspire", "src/Connectors", "src/Core", "src/Infrastructure", "src/Services",
    ];

    private static readonly string[] SocketOpeningClients =
    [
        "ClientWebSocket", "HubConnectionBuilder", "HubConnection", "HttpConnection", "HttpConnectionFactory",
        "SocketIO",
    ];

    private const string Listeners = "src/API/Nocturne.API/Services/BackgroundServices/";

    private const string ConnectorCore = "src/Connectors/Nocturne.Connectors.Core/Services/";

    private static readonly Dictionary<string, string> MayNameOne = new()
    {
        [ConnectorCore + "ConnectorClientHandler.cs"] =
            "connects the socket it is given with an invoker over a named client's handler " +
            "(NightscoutClientSpanTests, NightscoutRealtimeListenerTests, NocturneRemoteRealtimeListenerTests)",
        [ConnectorCore + "ConnectorClientWebSocket.cs"] =
            "connects its socket through ConnectorClientHandler, over the handler it reads as a connector " +
            "client's (NightscoutClientSpanTests, NightscoutRealtimeListenerTests)",
        [Listeners + "NightscoutConnectorBackgroundService.cs"] =
            "gives its Socket.IO client the connector's HttpClient, read as a connector client's, and " +
            "ConnectorClientWebSocket (NightscoutClientSpanTests, NightscoutRealtimeListenerTests)",
        [Listeners + "NocturneRemoteConnectorBackgroundService.cs"] =
            "SendThroughConnectorClient takes over the hub connection's requests and its WebSocket " +
            "(NocturneRemoteRealtimeListenerTests)",
        ["src/Connectors/Nocturne.Connectors.Glooko/Xt/GlookoXtSocketDataClient.cs"] =
            "gives its Socket.IO client the GlookoXtRealtime connector client and ConnectorClientWebSocket " +
            "(GlookoXtSocketClientTests)",
    };

    [Fact]
    public void OnlyTheListedFilesNameAClientThatOpensItsOwnSocket()
    {
        Naming().Except(MayNameOne.Keys).Should().BeEmpty(
            "a ClientWebSocket, a SignalR hub or HTTP connection and a Socket.IO client connect outside " +
            "IHttpClientFactory, so each has to be sent through a connector client's handlers " +
            "(ConnectorClientHandler) and its file listed here with the test that proves it");
    }

    [Fact]
    public void EveryListedFileNamesOne()
    {
        Naming().Should().Contain(MayNameOne.Keys,
            "the list has to name files that still build such a client, or the scan has stopped " +
            "seeing the types it looks for");
    }

    /// <summary>
    /// The server sources that name one of <see cref="SocketOpeningClients"/> in code. A comment or a
    /// <c>cref</c> is not a name, and neither is a longer identifier such as
    /// <c>ClientWebSocketOptions</c> or <c>HubConnectionContext</c>.
    /// </summary>
    private static List<string> Naming() =>
        [.. ServerSources
            .SelectMany(RepoSources.Under)
            .Where(source => SocketOpeningClients.Any(type => source.Text.Contains(type, StringComparison.Ordinal)))
            .Where(source => source.Tree.GetRoot().DescendantNodes()
                .OfType<IdentifierNameSyntax>()
                .Any(name => SocketOpeningClients.Contains(name.Identifier.ValueText)))
            .Select(source => source.Path)];
}
