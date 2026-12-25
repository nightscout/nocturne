using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.FreeStyle.Configurations;
using Nocturne.Connectors.FreeStyle.Services;
using Xunit;

namespace Nocturne.Connectors.FreeStyle.Tests.Services;

public class LibreLinkUpServerResolutionTests
{
    /// <summary>An account exists on the server of its own region alone.</summary>
    [Theory]
    [InlineData("EU", "api-eu")]
    [InlineData("US", "api-us")]
    [InlineData("AE", "api-ae")]
    [InlineData("AP", "api-ap")]
    [InlineData("AU", "api-au")]
    [InlineData("CA", "api-ca")]
    [InlineData("DE", "api-de")]
    [InlineData("FR", "api-fr")]
    [InlineData("JP", "api-jp")]
    public void AnInstalledConnector_AsksTheServerOfItsRegion(string region, string host)
    {
        using var provider = Installed();

        provider.GetRequiredService<IConnectorServerResolver<LibreLinkUpConnectorConfiguration>>()
            .BuildUrl(new LibreLinkUpConnectorConfiguration { Region = region }, "/llu/connections")
            .Should().Be($"https://{host}.libreview.io/llu/connections");
    }

    /// <summary>LibreLinkUp serves its own app only, which names itself in every request, the sign-in included.</summary>
    [Theory]
    [InlineData(nameof(LibreConnectorService))]
    [InlineData(nameof(LibreLinkAuthTokenProvider))]
    public void AnInstalledConnector_NamesTheAppItReadsAs(string client)
    {
        using var provider = Installed();

        var headers = provider.GetRequiredService<IHttpClientFactory>().CreateClient(client).DefaultRequestHeaders;

        headers.GetValues("Product").Should().Equal("llu.android");
        headers.GetValues("Version").Should().ContainSingle().Which.Should().NotBeEmpty();
    }

    private static ServiceProvider Installed()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        new FreeStyleConnectorInstaller().Install(services, new ConfigurationBuilder().Build());
        return services.BuildServiceProvider();
    }
}
