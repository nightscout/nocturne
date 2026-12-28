using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using YamlDotNet.RepresentationModel;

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
            ["REVERSEPROXY:ROUTES:route2:MATCH:PATH"] = "/api/v1/{**catch-all}",
            ["REVERSEPROXY:ROUTES:route2:MATCH:HEADERS:0:NAME"] = "Cookie",
            ["REVERSEPROXY:ROUTES:route2:MATCH:HEADERS:0:MODE"] = "NotExists",
            ["REVERSEPROXY:ROUTES:route2:CLUSTERID"] = "cluster_nocturne-api",
            ["REVERSEPROXY:ROUTES:route2:TRANSFORMS:0:RequestHeaderRemove"] = "X-Instance-Key",
            ["REVERSEPROXY:ROUTES:route2:TRANSFORMS:1:RequestHeaderRemove"] = "X-Instance-Service",
            ["REVERSEPROXY:ROUTES:route2:TRANSFORMS:2:RequestHeaderRemove"] = "X-Nocturne-Client-Ip",
            ["REVERSEPROXY:ROUTES:route2:TRANSFORMS:3:RequestHeaderRemove"] = "X-Nocturne-Client-Ip-Signature",
            ["REVERSEPROXY:ROUTES:route3:MATCH:PATH"] = "/api/v2/{**catch-all}",
            ["REVERSEPROXY:ROUTES:route3:MATCH:HEADERS:0:NAME"] = "Cookie",
            ["REVERSEPROXY:ROUTES:route3:MATCH:HEADERS:0:MODE"] = "NotExists",
            ["REVERSEPROXY:ROUTES:route3:CLUSTERID"] = "cluster_nocturne-api",
            ["REVERSEPROXY:ROUTES:route4:MATCH:PATH"] = "/api/v3/{**catch-all}",
            ["REVERSEPROXY:ROUTES:route4:MATCH:HEADERS:0:NAME"] = "Cookie",
            ["REVERSEPROXY:ROUTES:route4:MATCH:HEADERS:0:MODE"] = "NotExists",
            ["REVERSEPROXY:ROUTES:route4:CLUSTERID"] = "cluster_nocturne-api",
            ["REVERSEPROXY:ROUTES:route5:MATCH:PATH"] = "/api/{**catch-all}",
            ["REVERSEPROXY:ROUTES:route5:CLUSTERID"] = "cluster_nocturne-web",
            ["REVERSEPROXY:CLUSTERS:cluster_nocturne-api:DESTINATIONS:destination1:ADDRESS"] = api.ToString(),
            ["REVERSEPROXY:CLUSTERS:cluster_nocturne-web:DESTINATIONS:destination1:ADDRESS"] = web.ToString(),
        };

    private static IReadOnlyDictionary<string, string?> PublishedAspireShape(Uri api, Uri web)
    {
        var path = Path.Combine(RepoTree.Root, "deploy", "docker-compose", "docker-compose.yaml");
        using var reader = File.OpenText(path);
        var yaml = new YamlStream();
        yaml.Load(reader);
        var root = (YamlMappingNode)yaml.Documents.Single().RootNode;
        var services = (YamlMappingNode)root[new YamlScalarNode("services")];
        var gateway = (YamlMappingNode)services[new YamlScalarNode("gateway")];
        var environment = (YamlMappingNode)gateway[new YamlScalarNode("environment")];
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var (key, value) in environment.Children)
        {
            var name = ((YamlScalarNode)key).Value!;
            if (!name.StartsWith("REVERSEPROXY__", StringComparison.Ordinal))
                continue;

            var setting = ((YamlScalarNode)value).Value!;
            setting = setting.Replace("http://nocturne-api", api.ToString().TrimEnd('/'), StringComparison.Ordinal)
                .Replace("http://nocturne-web", web.ToString().TrimEnd('/'), StringComparison.Ordinal);
            result[name.Replace("__", ":", StringComparison.Ordinal)] = setting;
        }

        return result;
    }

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

    [Fact]
    public async Task Cookie_free_legacy_requests_go_to_the_api_and_cookie_requests_fall_through_to_web()
    {
        await using var api = await GatewayFixture.StartAsync(Echo("api"), _ => new Dictionary<string, string?>());
        await using var web = await GatewayFixture.StartAsync(Echo("web"), _ => new Dictionary<string, string?>());
        await using var gateway = await GatewayFixture.StartAsync(
            _ => { },
            _ => AspireShape(api.DestinationUri, web.DestinationUri));
        using var client = new HttpClient { BaseAddress = gateway.GatewayUri };
        using var anonymous = new HttpRequestMessage(HttpMethod.Get, "/api/v1/entries");
        anonymous.Headers.Add("X-Instance-Key", "spoofed-key");
        anonymous.Headers.Add("X-Instance-Service", "spoofed-service");
        anonymous.Headers.Add("X-Nocturne-Client-Ip", "spoofed-ip");
        anonymous.Headers.Add("X-Nocturne-Client-Ip-Signature", "spoofed-signature");

        var direct = await client.SendAsync(anonymous);
        var directBody = await direct.Content.ReadAsStringAsync();
        using var cookieRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/entries.json");
        cookieRequest.Headers.Add("Cookie", "session=present");
        var throughWeb = await client.SendAsync(cookieRequest);
        var webBody = await throughWeb.Content.ReadAsStringAsync();

        directBody.Should().StartWith("api /api/v1/entries");
        directBody.Should().Contain("instanceKey=; instanceService=; clientIp=; clientIpSignature=;");
        webBody.Should().StartWith("web /api/v1/entries.json");
        (await client.GetStringAsync("/api/v2/entries.json")).Should().StartWith("api /api/v2/");
        (await client.GetStringAsync("/api/v3/entries.json")).Should().StartWith("api /api/v3/");
        (await client.GetStringAsync("/api/v4/platform/tls-authorize")).Should().StartWith("web /api/v4/");

        using var socket = new TcpClient();
        await socket.ConnectAsync(gateway.GatewayUri.Host, gateway.GatewayUri.Port);
        var stream = socket.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET /api/v1/%2e%2e/v4/platform/tls-authorize HTTP/1.1\r\nHost: {gateway.GatewayUri.Authority}\r\nConnection: close\r\n\r\n"));
        using var reply = new MemoryStream();
        await stream.CopyToAsync(reply);
        Encoding.ASCII.GetString(reply.ToArray()).Should().Contain("web /api/v4/platform/tls-authorize");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Guard")]
    public async Task Published_AppHost_routes_send_cookie_free_legacy_requests_to_the_API()
    {
        await using var api = await GatewayFixture.StartAsync(Echo("api"), _ => new Dictionary<string, string?>());
        await using var web = await GatewayFixture.StartAsync(Echo("web"), _ => new Dictionary<string, string?>());
        await using var gateway = await GatewayFixture.StartAsync(
            _ => { },
            _ => PublishedAspireShape(api.DestinationUri, web.DestinationUri));
        using var client = new HttpClient { BaseAddress = gateway.GatewayUri };

        using var upload = new HttpRequestMessage(HttpMethod.Post, "/api/v1/entries")
        {
            Content = new StringContent("uploader-body", Encoding.UTF8, "application/json"),
        };
        using var direct = await client.SendAsync(upload);
        var directBody = await direct.Content.ReadAsStringAsync();

        using var browser = new HttpRequestMessage(HttpMethod.Post, "/api/v1/entries")
        {
            Content = new StringContent("browser-body", Encoding.UTF8, "application/json"),
        };
        browser.Headers.Add("Cookie", "session=present");
        using var throughWeb = await client.SendAsync(browser);
        var webBody = await throughWeb.Content.ReadAsStringAsync();

        directBody.Should().Contain("api /api/v1/entries").And.Contain("uploader-body");
        throughWeb.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        webBody.Should().Contain("web /api/v1/entries").And.Contain("browser-body");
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
        destination => destination.MapMethods("/{**path}", ["GET", "POST"], async (HttpContext context) =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body);
            return Results.Text(
                $"{name} {context.Request.Path} host={context.Request.Host.Value} "
                + $"forwardedFor={context.Request.Headers["X-Forwarded-For"]}; "
                + $"instanceKey={context.Request.Headers["X-Instance-Key"]}; "
                + $"instanceService={context.Request.Headers["X-Instance-Service"]}; "
                + $"clientIp={context.Request.Headers["X-Nocturne-Client-Ip"]}; "
                + $"clientIpSignature={context.Request.Headers["X-Nocturne-Client-Ip-Signature"]}; "
                + $"body={Encoding.UTF8.GetString(body.ToArray())}");
        });
}
