using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Services.Relay;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>Only nocturne.run runs a relay: a configured relay address counts only in Development.</summary>
[Trait("Category", "Unit")]
public sealed class RelayAddressPinTests
{
    private const string Elsewhere = "https://relay.example.com";

    private readonly ListLogger<RelayOptions> _logger = new();

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Testing")]
    public void AnOverrideOutsideDevelopment_IsIgnoredWithAWarning(string environment)
    {
        var options = Resolve(environment, new() { ["Relay:BaseUrl"] = Elsewhere, ["Relay:Issuer"] = Elsewhere });

        options.BaseUrl.Should().Be("https://relay.nocturne.run");
        options.ExpectedIssuer.Should().Be("https://relay.nocturne.run");
        options.BaseUri.Should().Be(new Uri("https://relay.nocturne.run/"));
        _logger.Warnings.Should().ContainSingle().Which.Should().Contain(Elsewhere);
    }

    [Fact]
    public void AnIssuerOverrideAloneOutsideDevelopment_IsIgnoredWithAWarning()
    {
        var options = Resolve("Production", new() { ["Relay:Issuer"] = Elsewhere });

        options.ExpectedIssuer.Should().Be("https://relay.nocturne.run");
        _logger.Warnings.Should().ContainSingle();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void AnEmptyAddressInDevelopment_IsNocturneRelay(string? configured)
    {
        var options = Resolve("Development", new() { ["Relay:BaseUrl"] = configured, ["Relay:Issuer"] = configured });

        options.BaseUrl.Should().Be("https://relay.nocturne.run");
        options.ExpectedIssuer.Should().Be("https://relay.nocturne.run");
    }

    [Fact]
    public void AnOverrideInDevelopment_IsUsed()
    {
        var options = Resolve("Development", new() { ["Relay:BaseUrl"] = Elsewhere, ["Relay:Issuer"] = "https://issuer.example.com" });

        options.BaseUrl.Should().Be(Elsewhere);
        options.ExpectedIssuer.Should().Be("https://issuer.example.com");
        _logger.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://relay.nocturne.run/")]
    [InlineData("HTTPS://RELAY.NOCTURNE.RUN")]
    public void NocturneRelaysOwnAddress_GivesNoWarning(string? configured)
    {
        var options = Resolve("Production", new() { ["Relay:BaseUrl"] = configured, ["Relay:Issuer"] = configured });

        options.BaseUrl.Should().Be("https://relay.nocturne.run");
        options.ExpectedIssuer.Should().Be("https://relay.nocturne.run");
        _logger.Warnings.Should().BeEmpty();
    }

    private RelayOptions Resolve(string environment, Dictionary<string, string?> settings)
    {
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns(environment);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILogger<RelayOptions>>(_logger);
        services.AddRelay(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), host.Object);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<RelayOptions>>().Value;
    }
}
