using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

[Trait("Category", "Unit")]
public class NightscoutWriteBackPauseRegistrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheInstalledBreaker_IsTheOneThatEndsAPauseOnASaveAndReportsItToHealth(bool connectorEnabled)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Nightscout:Enabled"] = connectorEnabled ? "true" : "false",
            })
            .Build();
        var services = new ServiceCollection();
        new NightscoutConnectorInstaller().Install(services, configuration);
        using var provider = services.BuildServiceProvider();

        var breaker = provider.GetRequiredService<NightscoutCircuitBreaker>();

        provider.GetRequiredService<IConnectorWriteBackPauses>().Should().BeSameAs(breaker);
        provider.GetRequiredService<IConnectorWriteBackBreaker>().Should().BeSameAs(breaker);
        provider.GetServices<IConnectorCacheInvalidator>().Should().Contain(breaker);
        services.Any(d => d.ServiceType == typeof(RecordLookups)).Should().Be(connectorEnabled);
    }
}
