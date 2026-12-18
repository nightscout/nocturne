using FluentAssertions;
using Nocturne.API.Multitenancy;

namespace Nocturne.API.Tests.Multitenancy;

[Trait("Category", "Unit")]
public sealed class BaseDomainOptionsOriginTests
{
    [Theory]
    [InlineData("nocturne.run", "https://acme.nocturne.run")]
    [InlineData("localhost:1612", "https://acme.localhost:1612")]
    [InlineData("", null)]
    public void ASiteOriginIsTheSlugUnderTheBaseDomainWithItsPort(string baseDomain, string? expected)
    {
        new BaseDomainOptions { BaseDomain = baseDomain }.TenantOrigin("acme").Should().Be(expected);
    }

    [Theory]
    [InlineData("nocturne.run", "https://abc123.share.nocturne.run")]
    [InlineData("localhost:1612", "https://abc123.share.localhost:1612")]
    [InlineData("", null)]
    public void TheShareOriginIsTheTokenUnderTheShareLabelOfTheBaseDomain(string baseDomain, string? expected)
    {
        new BaseDomainOptions { BaseDomain = baseDomain }.ShareOrigin("abc123").Should().Be(expected);
    }

    [Theory]
    [InlineData("nocturne.run", "https://wrapped.nocturne.run")]
    [InlineData("localhost:1612", "https://wrapped.localhost:1612")]
    [InlineData("", null)]
    public void TheWrappedOriginIsTheWrappedLabelOfTheBaseDomain(string baseDomain, string? expected)
    {
        new BaseDomainOptions { BaseDomain = baseDomain }.WrappedOrigin.Should().Be(expected);
    }

    [Fact]
    public void TheShareAndWrappedOriginsAreTheHostsTheParserTakesForThem()
    {
        var options = new BaseDomainOptions { BaseDomain = "localhost:1612" };

        SubdomainParser.TryExtractShareToken(
            SubdomainParser.Extract(new Uri(options.ShareOrigin("abc123")!).Authority, options.BaseDomain)!,
            out var token).Should().BeTrue();
        token.Should().Be("abc123");
        SubdomainParser.IsWrappedHost(
            SubdomainParser.Extract(new Uri(options.WrappedOrigin!).Authority, options.BaseDomain)!).Should().BeTrue();
    }
}
