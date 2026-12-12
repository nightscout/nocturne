using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Nocturne.Gateway.Tests;

public sealed class ReverseProxyConfigurationTests
{
    // The keys a REVERSEPROXY__ROUTES__route0__MATCH__PATH style variable binds to, in the shape
    // the AppHost's AddYarp configuration emits: a specific route and a catch-all fallback
    // across two clusters, the edge transforms switched off and the original Host kept.
    private static IReadOnlyDictionary<string, string?> AspireShape(Uri api, Uri web) =>
        new Dictionary<string, string?>
        {
            ["REVERSEPROXY:ROUTES:route0:MATCH:PATH"] = "/api/oauth/{**catch-all}",
            ["REVERSEPROXY:ROUTES:route0:CLUSTERID"] = "cluster_nocturne-api",
            ["REVERSEPROXY:ROUTES:route0:TRANSFORMS:0:X-Forwarded"] = "Off",
            ["REVERSEPROXY:ROUTES:route0:TRANSFORMS:0:HeaderPrefix"] = "X-Forwarded-",
            ["REVERSEPROXY:ROUTES:route0:TRANSFORMS:1:RequestHeaderOriginalHost"] = "True",
            ["REVERSEPROXY:ROUTES:route1:MATCH:PATH"] = "/{**catch-all}",
            ["REVERSEPROXY:ROUTES:route1:CLUSTERID"] = "cluster_nocturne-web",
            ["REVERSEPROXY:ROUTES:route1:TRANSFORMS:0:X-Forwarded"] = "Off",
            ["REVERSEPROXY:ROUTES:route1:TRANSFORMS:0:HeaderPrefix"] = "X-Forwarded-",
            ["REVERSEPROXY:CLUSTERS:cluster_nocturne-api:DESTINATIONS:destination1:ADDRESS"] = api.ToString(),
            ["REVERSEPROXY:CLUSTERS:cluster_nocturne-web:DESTINATIONS:destination1:ADDRESS"] = web.ToString(),
        };

    [Fact]
    public async Task Routes_from_the_aspire_configuration_reach_their_clusters()
    {
        await using var api = await GatewayFixture.StartAsync(Echo("api"), _ => new Dictionary<string, string?>());
        await using var web = await GatewayFixture.StartAsync(Echo("web"), _ => new Dictionary<string, string?>());
        await using var gateway = await GatewayFixture.StartAsync(
            _ => { },
            _ => AspireShape(api.DestinationUri, web.DestinationUri));
        using var client = new HttpClient { BaseAddress = gateway.GatewayUri };

        var specific = await client.GetStringAsync("/api/oauth/token");
        var fallback = await client.GetStringAsync("/anything/else");

        specific.Should().StartWith("api /api/oauth/token");
        fallback.Should().StartWith("web /anything/else");
    }

    [Fact]
    public async Task The_aspire_transforms_keep_the_original_host_and_add_no_forwarded_headers()
    {
        await using var api = await GatewayFixture.StartAsync(Echo("api"), _ => new Dictionary<string, string?>());
        await using var web = await GatewayFixture.StartAsync(Echo("web"), _ => new Dictionary<string, string?>());
        await using var gateway = await GatewayFixture.StartAsync(
            _ => { },
            _ => AspireShape(api.DestinationUri, web.DestinationUri));
        using var client = new HttpClient { BaseAddress = gateway.GatewayUri };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/oauth/token");
        request.Headers.Host = "tenant.example.test";

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body.Should().Contain("host=tenant.example.test");
        body.Should().Contain("forwardedFor=;");
    }

    // Compose gives the clusters service names, which the services__* variables resolve.
    [Fact]
    public async Task A_service_name_destination_resolves_through_the_service_variables()
    {
        await using var api = await GatewayFixture.StartAsync(Echo("api"), _ => new Dictionary<string, string?>());
        await using var gateway = await GatewayFixture.StartAsync(
            _ => { },
            destination => new Dictionary<string, string?>
            {
                ["REVERSEPROXY:ROUTES:route0:MATCH:PATH"] = "/{**catch-all}",
                ["REVERSEPROXY:ROUTES:route0:CLUSTERID"] = "cluster_nocturne-api",
                ["REVERSEPROXY:CLUSTERS:cluster_nocturne-api:DESTINATIONS:destination1:ADDRESS"] =
                    "http://nocturne-api",
                ["services:nocturne-api:http:0"] = api.DestinationUri.ToString().TrimEnd('/'),
            });
        using var client = new HttpClient { BaseAddress = gateway.GatewayUri };

        var body = await client.GetStringAsync("/status");

        body.Should().StartWith("api /status");
    }

    private static Action<WebApplication> Echo(string name) =>
        destination => destination.MapGet("/{**path}", (HttpContext context) =>
            Results.Text(
                $"{name} {context.Request.Path} host={context.Request.Host.Value} "
                + $"forwardedFor={context.Request.Headers["X-Forwarded-For"]};"));
}
