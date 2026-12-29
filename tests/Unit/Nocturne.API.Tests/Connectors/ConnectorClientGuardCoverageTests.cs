using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Migration;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Connectors.Nightscout;
using Nocturne.Connectors.NocturneRemote;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.API.Tests.Connectors;

/// <summary>
/// Every HTTP client a connector installer, or the Nightscout import, registers must carry
/// <see cref="LinkLocalGuardHandler"/> with <see cref="HeaderValueGuardHandler"/> beneath it, and
/// have transport-level redirects and the automatic cookie jar off.
/// </summary>
/// <remarks>
/// The guard is installed by <c>ConfigureConnectorClient</c>, and nothing forces an installer to
/// call it — a bare <c>services.AddHttpClient&lt;T&gt;()</c> compiles, runs, and silently opts that
/// client out. MyLife registered all three of its clients that way while three docstrings claimed
/// full coverage, and Gluroo's no-URL branch did the same; both were live request-forgery paths for
/// any tenant member, because MyLife's <c>ServiceUrl</c> is member-supplied. A per-installer test
/// like this is the only thing that catches the next one: it fails when a connector is added
/// without the extension, which no amount of reviewing the guard itself would.
/// <para>
/// Installers are discovered by reflection over the loaded connector assemblies rather than listed,
/// so a new connector project is covered without editing this file. It lives in the API test
/// project because that is what transitively references every connector — the Connectors.Core test
/// project only sees Core, so the scan there would find nothing.
/// </para>
/// </remarks>
public class ConnectorClientGuardCoverageTests
{
    public static TheoryData<string> Installers()
    {
        var data = new TheoryData<string>();
        foreach (var installer in ConnectorInstallers.Discover())
            data.Add(ConnectorInstallers.NameOf(installer));
        return data;
    }

    [Fact]
    public void ConnectorInstallers_AreDiscovered()
    {
        // Guards the guard: if reflection finds nothing, every theory case below silently vanishes
        // and this file would pass while testing nothing at all.
        ConnectorInstallers.Discover().Should().HaveCountGreaterThan(5,
            "the connector installers are discovered by reflection; finding none would make the " +
            "coverage theory vacuous");
    }

    [Fact]
    public void ConnectorRegistryIsReadable()
    {
        // The other half of the same concern: client names come from an internal framework type by
        // reflection, so a rename would empty every case below without failing anything.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient<TypedClientProbe>();

        using var provider = services.BuildServiceProvider();

        HttpClientNames(services, provider).Should().Contain(nameof(TypedClientProbe),
            "client names are read from HttpClientMappingRegistry by reflection; if that stops " +
            "working the coverage theory passes while checking nothing");
    }

    [Fact]
    public void ANamedClientIsReadFromItsConfiguration()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient("logging-probe").RemoveAllLoggers();
        services.AddHttpClient("handler-probe").AddHttpMessageHandler<LinkLocalGuardHandler>();
        using var provider = services.BuildServiceProvider();

        HttpClientNames(services, provider).Should().Contain(["logging-probe", "handler-probe"],
            "a named client is read from the name of its configured HttpClientFactoryOptions by " +
            "reflection; if that stops working no named connector client is checked");
    }

    [Fact]
    public void TheNightscoutNamedClientsAreDiscovered()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMigrationServices();
        new NightscoutConnectorInstaller().Install(services, EnablingConfiguration("Nightscout"));
        using var provider = services.BuildServiceProvider();

        HttpClientNames(services, provider).Should().Contain(
            [NightscoutConnectorInstaller.RealtimeHttpClientName, MigrationJobService.HttpClientName],
            "named clients are found from their configuration, so the coverage checks reach them");
    }

    [Fact]
    public void TheNocturneRemoteRealtimeClientIsDiscovered()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        new NocturneRemoteConnectorInstaller().Install(services, EnablingConfiguration("NocturneRemote"));
        using var provider = services.BuildServiceProvider();

        HttpClientNames(services, provider).Should().Contain(
            NocturneRemoteConnectorInstaller.RealtimeHttpClientName,
            "the real-time listener sends its negotiate request and every transport through this " +
            "client, so the coverage checks have to reach it");
    }

    [Fact]
    public void EveryClientTheNightscoutImportRegisters_CarriesTheGuardAndNoTransportRedirects()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMigrationServices();
        using var provider = services.BuildServiceProvider();

        var clientNames = HttpClientNames(services, provider);

        clientNames.Should().Contain(MigrationJobService.HttpClientName);
        foreach (var clientName in clientNames)
            AssertGuarded(provider, "The Nightscout import", clientName);
    }

    [Theory]
    [MemberData(nameof(Installers))]
    public void EveryClientAConnectorRegisters_CarriesTheGuardAndNoTransportRedirects(
        string connectorName)
    {
        var installer = ConnectorInstallers.Discover()
            .Single(i => ConnectorInstallers.NameOf(i) == connectorName);

        var services = new ServiceCollection();
        services.AddLogging();
        installer.Install(services, EnablingConfiguration(connectorName));

        using var provider = services.BuildServiceProvider();

        // A push-only connector (e.g. Home Assistant) registers no outbound client.
        foreach (var clientName in HttpClientNames(services, provider))
            AssertGuarded(provider, connectorName, clientName);
    }

    private static void AssertGuarded(IServiceProvider provider, string connectorName, string clientName)
    {
        var monitor = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>();
        var builder = new HandlerBuilder(provider);
        foreach (var configure in monitor.Get(clientName).HttpMessageHandlerBuilderActions)
            configure(builder);

        builder.AdditionalHandlers.Should().ContainItemsAssignableTo<LinkLocalGuardHandler>(
            "{0}'s '{1}' client must go through ConfigureConnectorClient; a bare " +
            "AddHttpClient opts it out of the link-local guard",
            connectorName, clientName);

        var handlers = builder.AdditionalHandlers.ToList();
        handlers.FindIndex(handler => handler is HeaderValueGuardHandler).Should().BeGreaterThan(
            handlers.FindIndex(handler => handler is LinkLocalGuardHandler),
            "{0}'s '{1}' client must go through ConfigureConnectorClient, which puts the header value " +
            "guard beneath the link-local guard, so a request and each redirect hop it follows pass it",
            connectorName, clientName);

        builder.AdditionalHandlers.Should().ContainItemsAssignableTo<ResponseCaptureHandler>(
            "{0}'s '{1}' client must go through ConfigureConnectorClient; without it the operator " +
            "cannot capture its responses",
            connectorName, clientName);

        handlers.FindIndex(handler => handler is ResponseSizeHandler).Should().BeGreaterThan(
            handlers.FindIndex(handler => handler is ResponseCaptureHandler),
            "{0}'s '{1}' client must go through ConfigureConnectorClient, which limits the length of an " +
            "answer beneath the capture, so a captured read is limited too",
            connectorName, clientName);

        var primary = builder.PrimaryHandler;
        var followsRedirects = primary switch
        {
            SocketsHttpHandler sockets => sockets.AllowAutoRedirect,
            HttpClientHandler legacy => legacy.AllowAutoRedirect,
            // A handler this test cannot read counts as following redirects rather than being
            // skipped: "redirects are off" and "the test could not tell" must not look alike.
            _ => true,
        };

        followsRedirects.Should().BeFalse(
            "{0}'s '{1}' client must have redirects off on its primary handler (a {2}); the " +
            "guard only ever sees the first URI, so a 3xx the transport follows is fetched " +
            "unwatched. An unrecognised handler type fails here too: a connector's primary " +
            "handler has to be one whose redirect behaviour this test can verify",
            connectorName, clientName, primary.GetType().Name);

        var pin = (primary as SocketsHttpHandler)?.ConnectCallback?.Target as PinnedConnector;

        pin.Should().NotBeNull(
            "{0}'s '{1}' client must connect through a PinnedConnector; without it the guard's " +
            "verdict binds the host name and the transport resolves it again for the socket, " +
            "so a name that answers differently the second time is reached anyway",
            connectorName, clientName);

        pin!.Policy.Should().Be(OutboundAddressPolicy.PublicUnlessPermitted,
            "{0}'s '{1}' client is a connector: private and LAN targets are supported where the " +
            "guard permits them, and link-local is always refused",
            connectorName, clientName);

        var usesCookies = primary switch
        {
            SocketsHttpHandler sockets => sockets.UseCookies,
            HttpClientHandler legacy => legacy.UseCookies,
            // Same rule as the redirect check: a handler this test cannot read counts as
            // keeping a cookie jar rather than being skipped.
            _ => true,
        };

        usesCookies.Should().BeFalse(
            "{0}'s '{1}' client must have the automatic cookie jar off on its primary handler " +
            "(a {2}); the handler is pooled across tenants, so a Set-Cookie one tenant's " +
            "sign-in returns would be replayed on another's requests and override the Cookie " +
            "header the connector manages per session",
            connectorName, clientName, primary.GetType().Name);
    }

    /// <summary>
    /// An installer returns early unless its connector is enabled, so the registrations never
    /// happen and the test would pass vacuously.
    /// </summary>
    private static IConfiguration EnablingConfiguration(string connectorName) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"Parameters:Connectors:{connectorName}:Enabled"] = "true",
                [$"Connectors:{connectorName}:Enabled"] = "true",
            })
            .Build();

    /// <summary>
    /// Names of the HTTP clients registered on <paramref name="services"/>: every typed client, from
    /// the <c>HttpClientMappingRegistry</c> instance <c>AddHttpClient</c> puts in the collection, and
    /// every named client that configures anything, from the names of its
    /// <see cref="IConfigureOptions{TOptions}"/> of <see cref="HttpClientFactoryOptions"/>.
    /// </summary>
    /// <remarks>
    /// Reflection over internal and option types, because there is no public way to ask a service
    /// collection which client names exist. The registry records typed registrations only, and a
    /// bare typed <c>AddHttpClient&lt;T&gt;()</c> configures nothing, so the options alone cannot tell
    /// it from no registration. The options name the named clients the registry does not record. A
    /// named client that configures nothing at all stays invisible: it is the factory's default
    /// client under another name. If a framework upgrade renames the registry or the options'
    /// <c>Name</c>, <see cref="ConnectorRegistryIsReadable"/> or
    /// <see cref="ANamedClientIsReadFromItsConfiguration"/> fails rather than the coverage silently
    /// emptying.
    /// </remarks>
    private static List<string> HttpClientNames(IServiceCollection services, IServiceProvider provider) =>
        [.. TypedClientNames(services).Concat(ConfiguredClientNames(provider)).Distinct()];

    private static IEnumerable<string> ConfiguredClientNames(IServiceProvider provider) =>
        provider.GetServices<IConfigureOptions<HttpClientFactoryOptions>>()
            .Select(configure => configure.GetType().GetProperty("Name")?.GetValue(configure) as string)
            .OfType<string>()
            .Where(name => name.Length > 0);

    private static IEnumerable<string> TypedClientNames(IServiceCollection services)
    {
        var registry = services
            .Select(d => d.ImplementationInstance)
            .FirstOrDefault(i => i?.GetType().Name == "HttpClientMappingRegistry");

        if (registry?.GetType().GetProperty("NamedClientRegistrations")?.GetValue(registry)
            is not System.Collections.IDictionary registrations)
        {
            return [];
        }

        return [.. registrations.Keys.Cast<object>()
            .Select(k => k as string ?? (k as Type)?.Name)
            .OfType<string>()
            .Where(name => name.Length > 0)
            .Distinct()];
    }

    /// <summary>
    /// Stands in for a connector's typed client, which the registry records. A named client is read
    /// from its configuration instead.
    /// </summary>
    private sealed class TypedClientProbe(HttpClient client)
    {
        public HttpClient Client { get; } = client;
    }

    private sealed class HandlerBuilder(IServiceProvider services) : HttpMessageHandlerBuilder
    {
        public override string? Name { get; set; }

        // The framework's own default, and it allows redirects — so a client that configures no
        // primary handler is left holding one that follows a 3xx, and fails the redirect assertion
        // rather than being waved through.
        public override HttpMessageHandler PrimaryHandler { get; set; } = new HttpClientHandler();
        public override IList<DelegatingHandler> AdditionalHandlers { get; } = [];
        public override IServiceProvider Services { get; } = services;
        public override HttpMessageHandler Build() => PrimaryHandler;
    }
}
