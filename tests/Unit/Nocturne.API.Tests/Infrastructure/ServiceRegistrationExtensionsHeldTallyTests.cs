using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.V4.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The state span store counts a span another source holds in the tally the connector run reads its
/// sync result from, so the two must be one instance per scope.
/// </summary>
public class ServiceRegistrationExtensionsHeldTallyTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void The_held_tally_is_the_scopes_publish_skip_tally()
    {
        using var provider = new ServiceCollection()
            .AddConnectorInfrastructure(new ConfigurationBuilder().Build())
            .BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IHeldByAnotherSourceTally>()
            .Should().BeSameAs(scope.ServiceProvider.GetRequiredService<PublishSkipTally>());
    }
}
