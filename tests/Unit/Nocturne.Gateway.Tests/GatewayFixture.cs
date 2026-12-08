using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Nocturne.Gateway.Tests;

/// <summary>
/// A destination and a gateway on real Kestrel loopback sockets. TestServer has no connection
/// layer, so it never enforces MinRequestBodyDataRate.
/// </summary>
internal sealed class GatewayFixture : IAsyncDisposable
{
    private WebApplication _destination = null!;
    private WebApplication _gateway = null!;

    public Uri GatewayUri { get; private set; } = null!;

    public Uri DestinationUri { get; private set; } = null!;

    public WebApplication Gateway => _gateway;

    /// <param name="mapDestination">Routes of the destination.</param>
    /// <param name="proxyConfiguration">
    /// The ReverseProxy section as the REVERSEPROXY__* variables Aspire emits bind to it, with
    /// the destination's address passed in.
    /// </param>
    /// <param name="minRequestBodyDataRate">Replaces the gateway's production rate.</param>
    public static async Task<GatewayFixture> StartAsync(
        Action<WebApplication> mapDestination,
        Func<Uri, IReadOnlyDictionary<string, string?>> proxyConfiguration,
        MinDataRate? minRequestBodyDataRate = null)
    {
        var fixture = new GatewayFixture();

        var destinationBuilder = WebApplication.CreateSlimBuilder();
        destinationBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        // Off, so that only the gateway's limit is under test.
        destinationBuilder.WebHost.ConfigureKestrel(k => k.Limits.MinRequestBodyDataRate = null);
        fixture._destination = destinationBuilder.Build();
        mapDestination(fixture._destination);
        await fixture._destination.StartAsync();
        fixture.DestinationUri = AddressOf(fixture._destination);

        var gatewayBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
        });
        gatewayBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        gatewayBuilder.Configuration.AddInMemoryCollection(proxyConfiguration(fixture.DestinationUri));
        fixture._gateway = GatewayHost.Build(gatewayBuilder, minRequestBodyDataRate);
        await fixture._gateway.StartAsync();
        fixture.GatewayUri = AddressOf(fixture._gateway);

        return fixture;
    }

    public async ValueTask DisposeAsync()
    {
        await _gateway.DisposeAsync();
        await _destination.DisposeAsync();
    }

    private static Uri AddressOf(WebApplication app) =>
        new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
}
