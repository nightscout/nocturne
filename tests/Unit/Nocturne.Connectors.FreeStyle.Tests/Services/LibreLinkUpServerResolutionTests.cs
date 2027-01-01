using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.FreeStyle.Configurations;
using Nocturne.Connectors.FreeStyle.Services;
using Xunit;

namespace Nocturne.Connectors.FreeStyle.Tests.Services;

public class LibreLinkUpServerResolutionTests
{
    private static readonly Dictionary<string, string> Servers = new()
    {
        ["AE"] = "api-ae.libreview.io",
        ["AP"] = "api-ap.libreview.io",
        ["AU"] = "api-au.libreview.io",
        ["CA"] = "api-ca.libreview.io",
        ["DE"] = "api-de.libreview.io",
        ["EU"] = "api-eu.libreview.io",
        ["EU2"] = "api-eu2.libreview.io",
        ["FR"] = "api-fr.libreview.io",
        ["JP"] = "api-jp.libreview.io",
        ["LA"] = "api-la.libreview.io",
        ["US"] = "api-us.libreview.io",
    };

    public static TheoryData<string, string> Regions()
    {
        var data = new TheoryData<string, string>();
        foreach (var (region, host) in Servers)
            data.Add(region, host);
        return data;
    }

    [Fact]
    public void TheRegionsThatCanBeSelected_AreTheOnesWithAServer()
    {
        var offered = typeof(LibreLinkUpConnectorConfiguration)
            .GetProperty(nameof(LibreLinkUpConnectorConfiguration.Region))!
            .GetCustomAttribute<ConnectorPropertyAttribute>()!.AllowedValues;

        offered.Should().BeEquivalentTo(Servers.Keys);
        LibreLinkUpConstants.ServerMapping.Should().BeEquivalentTo(Servers);
    }

    /// <summary>An account exists on the server of its own region alone.</summary>
    [Theory]
    [MemberData(nameof(Regions))]
    public void AnInstalledConnector_AsksTheServerOfItsRegion(string region, string host)
    {
        using var provider = Installed();

        provider.GetRequiredService<IConnectorServerResolver<LibreLinkUpConnectorConfiguration>>()
            .BuildUrl(new LibreLinkUpConnectorConfiguration { Region = region }, "/llu/connections")
            .Should().Be($"https://{host}/llu/connections");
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
