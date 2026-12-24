using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Tidepool.Configurations;
using Xunit;

namespace Nocturne.Connectors.Tidepool.Tests.Services;

public class TidepoolServerResolutionTests
{
    [Theory]
    [InlineData("US", "https://api.tidepool.org/data")]
    [InlineData("Development", "https://dev-api.tidepool.org/data")]
    public void AnInstalledConnector_AsksTheServerOfItsSetting(string server, string expected)
    {
        var services = new ServiceCollection();
        new TidepoolConnectorInstaller().Install(services, new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IConnectorServerResolver<TidepoolConnectorConfiguration>>()
            .BuildUrl(new TidepoolConnectorConfiguration { Server = server }, "/data").Should().Be(expected);
    }
}
