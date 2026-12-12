using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

[Trait("Category", "Unit")]
public class NightscoutWriteBackPauseRegistrationTests
{
    private sealed class Probe : NightscoutConnectorInstaller
    {
        public void Add(IServiceCollection services) => InstallAdditional(services, new NightscoutConnectorConfiguration());
    }

    [Fact]
    public void TheInstalledBreaker_IsTheOneThatEndsAPauseOnASaveAndReportsItToHealth()
    {
        var services = new ServiceCollection();
        new Probe().Add(services);
        using var provider = services.BuildServiceProvider();

        var breaker = provider.GetRequiredService<NightscoutCircuitBreaker>();

        provider.GetRequiredService<IConnectorWriteBackPauses>().Should().BeSameAs(breaker);
        provider.GetServices<IConnectorCacheInvalidator>().Should().Contain(breaker);
    }
}
