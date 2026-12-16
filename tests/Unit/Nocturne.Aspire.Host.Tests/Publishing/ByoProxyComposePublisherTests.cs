using FluentAssertions;
using Nocturne.Aspire.Host.Publishing;
using Xunit;

namespace Nocturne.Aspire.Host.Tests.Publishing;

public class ByoProxyComposePublisherTests
{
    private const string Compose = """
        services:
          caddy:
            image: caddy
          gateway:
            image: gateway
            expose:
              - "5000"
        """;

    [Fact]
    public void TheGatewayPortComesFromTheEnvFileAndDefaultsToTheStacksProxyPort()
    {
        var published = ByoProxyComposePublisherExtensions.BuildByoProxyOverride(Compose);

        published.Should().Contain(
            $"- \"${{NOCTURNE_PROXY_BIND:+${{NOCTURNE_PROXY_BIND}}:}}${{NOCTURNE_PROXY_PORT:-{PublishedStack.ProxyPort}}}:5000\"");
    }

    [Fact]
    public void TheHeaderNamesTheSettingAndItsDefault()
    {
        var published = ByoProxyComposePublisherExtensions.BuildByoProxyOverride(Compose);

        published.Should().Contain(
            $"# Set NOCTURNE_PROXY_PORT in .env to publish another host port (default {PublishedStack.ProxyPort}), for a\n"
            + "# host where that port is taken. The install script sets it from PROXY_PORT.\n");
    }

    [Fact]
    public void ThereIsNoOverrideWithoutTheBundledEdge()
    {
        ByoProxyComposePublisherExtensions.BuildByoProxyOverride("services:\n  gateway:\n    image: gateway\n")
            .Should().BeNull();
    }
}
