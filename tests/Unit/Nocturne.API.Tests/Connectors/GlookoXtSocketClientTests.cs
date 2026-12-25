using Nocturne.Connectors.Core.Services;
using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.GlookoXt;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Connectors;

/// <summary>
/// The Glooko XT Socket.IO session connects only through the
/// <see cref="GlookoXtConstants.RealtimeHttpClientName"/> connector client
/// (<see cref="Nocturne.Connectors.Core.Services.ConnectorClientHandler.Guarded"/>), as
/// <see cref="OwnSocketClientGuardTests"/> requires of a client that opens its own socket.
/// </summary>
public class GlookoXtSocketClientTests
{
    [Fact]
    public async Task ConnectAsync_ThroughTheConnectorClient_SendsTheHandshakeWithItsHandlersAndHeaders()
    {
        var site = new EngineIoSite();
        await using var app = await site.StartAsync();
        var sent = new ConcurrentQueue<string>();
        using var provider = BuildProvider(sent, connectorClient: true);
        var client = ActivatorUtilities.CreateInstance<GlookoXtSocketDataClient>(provider);

        await using var session = await client.ConnectAsync(app.Urls.Single(), "a.b.c", CancellationToken.None);

        site.WebSocketUserAgent.Should().StartWith("Nocturne");
        sent.Should().Contain(line => line.StartsWith("GET /socket.io/", StringComparison.Ordinal) && line.Contains("token=a.b.c"));
        site.Requests.Count.Should().Be(sent.Count, "the site receives only what the connector client sent");
    }

    [Fact]
    public async Task ConnectAsync_WithNoConnectorClientUnderItsName_SendsNothing()
    {
        var site = new EngineIoSite();
        await using var app = await site.StartAsync();
        var sent = new ConcurrentQueue<string>();
        using var provider = BuildProvider(sent, connectorClient: false);
        var client = ActivatorUtilities.CreateInstance<GlookoXtSocketDataClient>(provider);
        using var deadline = new CancellationTokenSource(Eventually.DefaultPatience);

        var connect = () => client.ConnectAsync(app.Urls.Single(), "token", deadline.Token);

        var thrown = await connect.Should().ThrowAsync<Exception>();
        thrown.Which.ToString().Should().Contain(GlookoXtConstants.RealtimeHttpClientName);
        site.Requests.Should().BeEmpty();
        sent.Should().BeEmpty();
    }

    /// <summary>Only the server's own refusal sends the person to sign in again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectAsync_RefusedByTheServer_SaysThatTheSignInIsNotValid(bool overTheOpenConnection)
    {
        var site = overTheOpenConnection
            ? new EngineIoSite { RefusesConnectWith = "unauthorized" }
            : new EngineIoSite(refuseWebSockets: true) { RefusesWebSocketsWith = StatusCodes.Status401Unauthorized };
        await using var app = await site.StartAsync();
        using var provider = BuildProvider([], connectorClient: true);
        var client = ActivatorUtilities.CreateInstance<GlookoXtSocketDataClient>(provider);

        var connect = () => client.ConnectAsync(app.Urls.Single(), "token", CancellationToken.None);

        (await connect.Should().ThrowAsync<GlookoXtSessionException>())
            .Which.Reason.Should().Be(ConnectorSyncReason.SignInReconnectRequired);
    }

    [Fact]
    public async Task ConnectAsync_ToAServerThatOpensNoSession_SaysNothingAboutTheSignIn()
    {
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();
        using var provider = BuildProvider([], connectorClient: true);
        var client = ActivatorUtilities.CreateInstance<GlookoXtSocketDataClient>(provider);

        var connect = () => client.ConnectAsync(app.Urls.Single(), "token", CancellationToken.None);

        (await connect.Should().ThrowAsync<GlookoXtSessionException>())
            .Which.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    /// <summary>An address that Nocturne does not connect to says nothing about the sign-in or about Glooko XT.</summary>
    [Fact]
    public async Task ConnectAsync_ToAnAddressThatIsRefusedHere_ThrowsThatRefusalItself()
    {
        var site = new EngineIoSite();
        await using var app = await site.StartAsync();
        using var provider = BuildProvider([], connectorClient: true, new OutboundRefusedException("refused here", isFinal: true));
        var client = ActivatorUtilities.CreateInstance<GlookoXtSocketDataClient>(provider);

        var connect = () => client.ConnectAsync(app.Urls.Single(), "token", CancellationToken.None);

        await connect.Should().ThrowAsync<OutboundRefusedException>();
    }

    /// <param name="connectorClient">
    /// False leaves the installer out, so no connector client is registered under the realtime name,
    /// and records to <paramref name="sent"/> from a default every client name gets.
    /// </param>
    private static ServiceProvider BuildProvider(ConcurrentQueue<string> sent, bool connectorClient, Exception? refusal = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();

        if (!connectorClient)
        {
            services.ConfigureHttpClientDefaults(http => http.AddHttpMessageHandler(() => new RecordingHandler(sent)));
            return services.BuildServiceProvider();
        }

        new GlookoXtConnectorInstaller().Install(
            services,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Connectors:GlookoXt:Enabled"] = "true" })
                .Build());
        services.AddHttpClient(GlookoXtConstants.RealtimeHttpClientName)
            .AddHttpMessageHandler(() => new RecordingHandler(sent, refusal));
        return services.BuildServiceProvider();
    }

    private sealed class RecordingHandler(ConcurrentQueue<string> sent, Exception? refusal = null) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent.Enqueue($"{request.Method.Method.ToUpperInvariant()} {request.RequestUri!.PathAndQuery}");
            return refusal is not null ? throw refusal : base.SendAsync(request, cancellationToken);
        }
    }
}
