using FluentAssertions;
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
/// seen. Nor is a client reached without one of these types: a raw <c>Socket</c> or
/// <c>TcpClient</c>, or a type of another library. A type is read by the model, so one behind a
/// <c>using</c> alias, local or global, counts, and a type of another namespace that shares a name does
/// not. A file that spells neither a type nor an alias to it is not read.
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
        "System.Net.WebSockets.ClientWebSocket",
        "Microsoft.AspNetCore.SignalR.Client.HubConnectionBuilder",
        "Microsoft.AspNetCore.SignalR.Client.HubConnection",
        "Microsoft.AspNetCore.Http.Connections.Client.HttpConnection",
        "Microsoft.AspNetCore.Http.Connections.Client.HttpConnectionFactory",
        "SocketIOClient.SocketIO",
    ];

    private const string Listeners = "src/API/Nocturne.API/Services/BackgroundServices/";

    private static readonly Dictionary<string, string> MayNameOne = new()
    {
        [Listeners + "ConnectorClientHandler.cs"] =
            "connects the socket it is given with an invoker over a named client's handler " +
            "(NightscoutClientSpanTests, NightscoutRealtimeListenerTests, NocturneRemoteRealtimeListenerTests)",
        [Listeners + "ConnectorClientWebSocket.cs"] =
            "connects its socket through ConnectorClientHandler, over the handler it reads as a connector " +
            "client's (NightscoutClientSpanTests, NightscoutRealtimeListenerTests)",
        [Listeners + "NightscoutConnectorBackgroundService.cs"] =
            "gives its Socket.IO client the connector's HttpClient, read as a connector client's, and " +
            "ConnectorClientWebSocket (NightscoutClientSpanTests, NightscoutRealtimeListenerTests)",
        [Listeners + "NocturneRemoteConnectorBackgroundService.cs"] =
            "SendThroughConnectorClient takes over the hub connection's requests and its WebSocket " +
            "(NocturneRemoteRealtimeListenerTests)",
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

    [Fact]
    public void NoServerNameOfAClientIsLeftUnbound()
    {
        var compilation = RepoCompilation.Under("src");

        ServerSources.SelectMany(RepoSources.Under)
            .SelectMany(source => compilation.Naming(source, SocketOpeningClients).UnboundMembers(source))
            .Should().BeEmpty("a name the scan cannot bind proves nothing about the client it makes");
    }

    [Theory]
    [InlineData("class C { System.Net.WebSockets.ClientWebSocket? s; }", 1)]
    [InlineData("using WS = System.Net.WebSockets.ClientWebSocket;\nclass C { WS? s; }", 2)]
    [InlineData("class C { Socket? s; }", 1)]
    [InlineData("class C { Hub? h; }", 1)]
    [InlineData("using Microsoft.AspNetCore.SignalR.Client;\nclass C { object M() => new HubConnectionBuilder(); }", 1)]
    [InlineData("using Hubs = Microsoft.AspNetCore.SignalR.Client;\nclass C { Hubs.HubConnection? h; }", 1)]
    [InlineData("class C { ClientWebSocketOptions? o; }\nclass ClientWebSocketOptions { }", 0)]
    [InlineData("namespace Mine { class HubConnection { } class C { HubConnection? h; } }", 0)]
    [InlineData("class C { object? HubConnection; object? M() => HubConnection; }", 0)]
    public void TheGuardSeesAClientHoweverItIsSpelt(string source, int expected)
    {
        const string support = "global using Socket = System.Net.WebSockets.ClientWebSocket;\nglobal using Hub = Microsoft.AspNetCore.SignalR.Client.HubConnection;";
        var compilation = RepoCompilation.OfSnippet(source, support);
        var reached = compilation.Naming(SourceFile.Of(RepoCompilation.SnippetTree(compilation)), SocketOpeningClients);

        reached.Unbound.Should().BeEmpty();
        reached.Nodes.Should().HaveCount(expected);
    }

    [Fact]
    public void TheGuardSeesASocketIOClient()
    {
        var compilation = RepoCompilation.OfSnippet("class C { SocketIOClient.SocketIO? io; }");
        var reached = compilation.Naming(SourceFile.Of(RepoCompilation.SnippetTree(compilation)), SocketOpeningClients);

        reached.Unbound.Should().BeEmpty();
        reached.Nodes.Should().HaveCount(1);
    }

    /// <summary>
    /// The server sources that name one of <see cref="SocketOpeningClients"/> in code. A comment or a
    /// <c>cref</c> is not a name, and neither is a longer identifier such as
    /// <c>ClientWebSocketOptions</c> or <c>HubConnectionContext</c>.
    /// </summary>
    private static List<string> Naming()
    {
        var compilation = RepoCompilation.Under("src");

        return [.. ServerSources
            .SelectMany(RepoSources.Under)
            .Where(source => compilation.Naming(source, SocketOpeningClients).Nodes.Count > 0)
            .Select(source => source.Path)];
    }
}
