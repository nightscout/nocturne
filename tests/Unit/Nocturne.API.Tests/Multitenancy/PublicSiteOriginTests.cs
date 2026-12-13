using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Multitenancy;
using Xunit;

namespace Nocturne.API.Tests.Multitenancy;

[Trait("Category", "Unit")]
public class PublicSiteOriginTests
{
    private const string BaseDomain = "nocturne.test";

    private static DefaultHttpContext Request(string host, string baseDomain, string? site, string scheme = "https")
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<IOptions<BaseDomainOptions>>(
                    Options.Create(new BaseDomainOptions { BaseDomain = baseDomain }))
                .BuildServiceProvider(),
        };
        http.Request.Scheme = scheme;
        http.Request.Host = new HostString(host);
        if (site is not null)
            http.SetTenantContext(new TenantContext(Guid.NewGuid(), site, site, true, false));
        return http;
    }

    [Theory]
    [InlineData("rhys.nocturne.test", "rhys", "https://rhys.nocturne.test")]
    [InlineData("second.nocturne.test", "second", "https://second.nocturne.test")]
    public void ASiteHostAmongSeveralSitesNamesItsOwnSite(string host, string slug, string expected) =>
        Request(host, BaseDomain, slug).PublicSiteOrigin().Should().Be(expected);

    [Fact]
    public void TheApexOfASingleSiteInstallNamesTheApex() =>
        Request(BaseDomain, BaseDomain, "default").PublicSiteOrigin().Should().Be("https://nocturne.test");

    [Fact]
    public void ThePublicShareHostNamesTheSiteItShares() =>
        Request("tok.share.nocturne.test", BaseDomain, "default").PublicSiteOrigin()
            .Should().Be("https://default.nocturne.test");

    [Fact]
    public void ABaseDomainWithAPortKeepsThePort() =>
        Request("rhys.nocturne.localhost:1612", "nocturne.localhost:1612", "rhys").PublicSiteOrigin()
            .Should().Be("https://rhys.nocturne.localhost:1612");

    [Fact]
    public void AHostOutsideTheBaseDomainNamesTheApexNotTheHost() =>
        Request("attacker.example", BaseDomain, "default").PublicSiteOrigin().Should().Be("https://nocturne.test");

    [Fact]
    public void ASubdomainThatResolvedToNoSiteNamesTheApex() =>
        Request("ghost.nocturne.test", BaseDomain, null).PublicSiteOrigin().Should().Be("https://nocturne.test");

    [Theory]
    [InlineData("https", "https://box.lan:8080")]
    [InlineData("http", "http://box.lan:8080")]
    public void WithNoBaseDomainTheRequestNamesTheSite(string scheme, string expected) =>
        Request("box.lan:8080", "", "default", scheme).PublicSiteOrigin().Should().Be(expected);

    [Fact]
    public void AnOriginHeaderNeverChangesTheAddress()
    {
        var http = Request("rhys.nocturne.test", BaseDomain, "rhys");
        http.Request.Headers.Origin = "https://elsewhere.example";
        http.Request.Headers.Referer = "https://elsewhere.example/page";

        http.PublicSiteOrigin().Should().Be("https://rhys.nocturne.test");
    }
}
