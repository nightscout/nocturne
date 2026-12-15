using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Controllers.V4.TenantAdmin;

/// <summary>The transition status reports the write-back breaker of the tenant asking, and no other.</summary>
[Trait("Category", "Unit")]
public class NightscoutTransitionWriteBackBreakerTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid OtherTenant = Guid.NewGuid();

    private readonly NightscoutCircuitBreaker _breaker = new(TimeProvider.System);

    private NightscoutTransitionController Controller()
    {
        var connectors = new Mock<IConnectorConfigurationService>();
        connectors
            .Setup(c => c.GetHealthStateAsync("Nightscout", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorHealthStateDto { LastSuccessfulSync = DateTime.UtcNow });
        var tenant = new Mock<ITenantAccessor>();
        tenant.SetupGet(t => t.TenantId).Returns(Tenant);
        return new NightscoutTransitionController(
            connectors.Object,
            Options.Create(new CompatibilityProxyConfiguration()),
            NullLogger<NightscoutTransitionController>.Instance,
            tenant.Object,
            new NightscoutConnectorConfiguration { Enabled = true, WriteBackEnabled = true },
            _breaker);
    }

    private async Task<NightscoutTransitionStatus> StatusAsync() =>
        ((await Controller().GetTransitionStatus()).Result as OkObjectResult)!.Value
            .Should().BeOfType<NightscoutTransitionStatus>().Subject;

    private void Fail(Guid tenant, NightscoutBreakerTraffic traffic)
    {
        for (var i = 0; i < 5; i++)
            _breaker.RecordFailure(tenant, traffic);
    }

    [Fact]
    public async Task TheTenantsOpenWriteBackBreaker_IsReportedAndBlocksDisconnect()
    {
        Fail(Tenant, NightscoutBreakerTraffic.WriteBack);

        var status = await StatusAsync();

        status.WriteBack.CircuitBreakerOpen.Should().BeTrue();
        status.Recommendation.Status.Should().Be("not-ready");
        status.Recommendation.Blockers.Should().Contain("Write-back connection unhealthy");
    }

    [Fact]
    public async Task AnotherTenantsBreaker_AndTheTenantsProxyBreaker_AreNotReported()
    {
        Fail(OtherTenant, NightscoutBreakerTraffic.WriteBack);
        Fail(Tenant, NightscoutBreakerTraffic.CompatibilityProxy);

        var status = await StatusAsync();

        status.WriteBack.CircuitBreakerOpen.Should().BeFalse();
        status.Recommendation.Blockers.Should().NotContain("Write-back connection unhealthy");
    }
}
