using Nocturne.Connectors.Core.Services;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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
/// seen. Nor is a client reached without one of these types: a raw <c>Socket</c> or
/// <c>TcpClient</c>, or a type of another library. The scan reads the bound sources, so an alias, a
/// fully qualified name, a target-typed <c>new()</c> or a value of one of these types is seen however
/// it is spelt. <c>ConnectorHttpClientConstructionTests</c> is the same rule for an <c>HttpClient</c> a
/// connector builds itself, read from <c>src/Connectors</c> alone. The desktop tray and the widgets are not
/// read: they run on a member's device and reach the server that member signed in to.
/// </remarks>
[Trait("Category", "Guard")]
public class OwnSocketClientGuardTests
{
    private static readonly string[] ServerSources =
    [
        "src/API", "src/Aspire", "src/Connectors", "src/Core", "src/Infrastructure", "src/Services",
    ];

    private static readonly HashSet<string> SocketOpeningClients =
    [
        "System.Net.WebSockets.ClientWebSocket",
        "Microsoft.AspNetCore.SignalR.Client.HubConnectionBuilder",
        "Microsoft.AspNetCore.SignalR.Client.HubConnection",
        "Microsoft.AspNetCore.Http.Connections.Client.HttpConnection",
        "Microsoft.AspNetCore.Http.Connections.Client.HttpConnectionFactory",
        "SocketIOClient.SocketIO",
    ];

    private const string Listeners = "src/API/Nocturne.API/Services/BackgroundServices/";

    private const string ConnectorServices = "src/Connectors/Nocturne.Connectors.Core/Services/";

    private static readonly Dictionary<string, string> MayNameOne = new()
    {
        [ConnectorServices + "ConnectorClientHandler.cs"] =
            "connects the socket it is given with an invoker over a named client's handler " +
            "(NightscoutClientSpanTests, NightscoutRealtimeListenerTests, NocturneRemoteRealtimeListenerTests)",
        [ConnectorServices + "ConnectorClientWebSocket.cs"] =
            "connects its socket through ConnectorClientHandler, over the handler it reads as a connector " +
            "client's (NightscoutClientSpanTests, NightscoutRealtimeListenerTests)",
        ["src/Connectors/Nocturne.Connectors.GlookoXt/Services/GlookoXtSocketDataClient.cs"] =
            "gives its Socket.IO client the connector's HttpClient, read as a connector client's, and " +
            "ConnectorClientWebSocket (GlookoXtSocketClientTests)",
        [Listeners + "NightscoutConnectorBackgroundService.cs"] =
            "gives its Socket.IO client the connector's HttpClient, read as a connector client's, and " +
            "ConnectorClientWebSocket (NightscoutClientSpanTests, NightscoutRealtimeListenerTests)",
        [Listeners + "NocturneRemoteConnectorBackgroundService.cs"] =
            "SendThroughConnectorClient takes over the hub connection's requests and its WebSocket " +
            "(NocturneRemoteRealtimeListenerTests)",
        ["src/API/Nocturne.API/Services/Relay/RelaySocket.cs"] =
            "the Nocturne Relay socket, not a connector's: it connects only to Nocturne Relay's address " +
            "(RelayOptions.BaseUrl), which no member can set, with the headers RelayClient " +
            "signs (RelayWorkerTests)",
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

    [Theory]
    [InlineData("using WS = System.Net.WebSockets.ClientWebSocket;\nclass C { object M() => new WS(); }")]
    [InlineData("class C { object M() => new System.Net.WebSockets.ClientWebSocket(); }")]
    [InlineData("class C { Socket s = new(); }")]
    [InlineData("class C { object M(Maker m) { var hub = m.Make(); return hub; } }")]
    public void The_guard_sees_a_client_however_it_is_spelt(string source)
    {
        var scan = Scan(RepoCompilation.OfSnippet(source, Support));

        scan.Unbound.Should().BeEmpty();
        scan.Names.Should().BeTrue();
    }

    [Fact]
    public void A_global_alias_puts_a_file_in_the_scan()
    {
        var scan = Scan(RepoCompilation.OfSnippet("class C { object M() => new Hub(\"\"); }", Support));

        scan.Unbound.Should().BeEmpty();
        scan.Names.Should().BeTrue();
    }

    [Fact]
    public void A_longer_name_is_not_a_client()
    {
        var scan = Scan(RepoCompilation.OfSnippet("class C { object M() => new System.Net.WebSockets.ClientWebSocketOptions[0]; }"));

        scan.Unbound.Should().BeEmpty();
        scan.Names.Should().BeFalse();
    }

    [Fact]
    public void A_client_the_scan_cannot_bind_is_reported() =>
        Scan(RepoCompilation.OfSnippet("class C { object M() => new Missing.ClientWebSocket(); }")).Unbound.Should().NotBeEmpty();

    private const string Support = """
        global using Hub = SocketIOClient.SocketIO;
        global using Socket = System.Net.WebSockets.ClientWebSocket;
        class Maker { public Microsoft.AspNetCore.SignalR.Client.HubConnection Make() => null!; }
        """;

    private sealed record Scanned(bool Names, IReadOnlyList<string> Unbound);

    private static Scanned Scan(CSharpCompilation snippet) =>
        Scan(snippet, RepoCompilation.SnippetTree(snippet), SpellingsOf(snippet));

    /// <summary>
    /// The server sources in which a name binds to one of <see cref="SocketOpeningClients"/>, a
    /// <c>new</c> builds one or an expression has one of their types. A comment or a <c>cref</c> is
    /// not a name, and neither is a longer type such as <c>ClientWebSocketOptions</c>.
    /// </summary>
    private static List<string> Naming()
    {
        var compilation = RepoCompilation.Under("src");
        var spellings = SpellingsOf(compilation);
        var scans = ServerSources
            .SelectMany(RepoSources.Under)
            .Where(source => spellings.Any(spelling => source.Text.Contains(spelling, StringComparison.Ordinal)))
            .Select(source => (source.Path, Scan: Scan(compilation, source.Tree, spellings)))
            .ToList();

        scans.SelectMany(scan => scan.Scan.Unbound).Should().BeEmpty("a name the scan cannot bind may be such a client");
        return [.. scans.Where(scan => scan.Scan.Names).Select(scan => scan.Path)];
    }

    /// <summary>The text a file that reaches such a client has to hold: a type's simple name, or a global alias of one.</summary>
    private static HashSet<string> SpellingsOf(CSharpCompilation compilation) =>
    [
        .. SocketOpeningClients.Select(type => type[(type.LastIndexOf('.') + 1)..]),
        .. compilation.GlobalAliases(IsClient),
    ];

    private static Scanned Scan(CSharpCompilation compilation, SyntaxTree tree, IReadOnlySet<string> spellings)
    {
        var model = compilation.GetSemanticModel(tree);
        var names = false;
        var unbound = new List<string>();

        foreach (var expression in tree.GetRoot().DescendantNodes().OfType<ExpressionSyntax>())
        {
            var symbol = model.Bound(expression);
            if (IsClient(symbol) || IsClient(model.GetTypeInfo(expression).Type))
                names = true;
            else if (symbol is null && expression is IdentifierNameSyntax name && spellings.Contains(name.Identifier.ValueText))
                unbound.Add($"{tree.FilePath}:{name.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {name}");
        }

        return new Scanned(names, unbound);
    }

    private static bool IsClient(ISymbol? symbol) =>
        symbol is INamedTypeSymbol type && SocketOpeningClients.Contains(type.OriginalDefinition.ToDisplayString());
}
