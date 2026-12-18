using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.API.Services.Compatibility;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Controllers.V4.TenantAdmin;

/// <summary>The transition status reports the write-back breaker of the tenant asking, and no other.</summary>
[Trait("Category", "Unit")]
public class NightscoutTransitionWriteBackBreakerTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid OtherTenant = Guid.NewGuid();

    private static readonly ConnectorWriteBackSettings WriteBackOn = new(true, true);

    private readonly NightscoutCircuitBreaker _breaker = new(TimeProvider.System);

    private readonly Mock<IConnectorConfigurationService> _connectors = new();

    private NightscoutTransitionController Controller(
        ConnectorWriteBackSettings? settings, bool synced, double? compatibilityScore = null, int totalRequests = 100)
    {
        _connectors
            .Setup(c => c.GetWriteBackSettingsAsync("Nightscout", It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);
        _connectors
            .Setup(c => c.GetHealthStateAsync("Nightscout", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorHealthStateDto { LastSuccessfulSync = synced ? DateTime.UtcNow : null });
        var tenant = new Mock<ITenantAccessor>();
        tenant.SetupGet(t => t.TenantId).Returns(Tenant);
        var persistence = new Mock<IDiscrepancyPersistenceService>();
        persistence
            .Setup(p => p.GetCompatibilityMetricsAsync(
                It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CompatibilityMetrics
            {
                TotalRequests = totalRequests,
                CompatibilityScore = compatibilityScore ?? 100,
            });
        return new NightscoutTransitionController(
            _connectors.Object,
            Options.Create(new CompatibilityProxyConfiguration { Enabled = compatibilityScore is not null }),
            NullLogger<NightscoutTransitionController>.Instance,
            tenant.Object,
            [_breaker],
            _breaker,
            persistence.Object);
    }

    private async Task<NightscoutTransitionStatus> StatusAsync(
        ConnectorWriteBackSettings? settings, bool synced = true, double? compatibilityScore = null, int totalRequests = 100) =>
        ((await Controller(settings, synced, compatibilityScore, totalRequests).GetTransitionStatus()).Result as OkObjectResult)!.Value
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

        var status = await StatusAsync(WriteBackOn);

        status.WriteBack.CircuitBreakerOpen.Should().BeTrue();
        status.Recommendation.Status.Should().Be("not-ready");
        status.Recommendation.Blockers.Should().Equal(DisconnectBlocker.WriteBackUnhealthy);
    }

    [Fact]
    public async Task AnotherTenantsBreaker_AndTheTenantsProxyBreaker_AreNotReported()
    {
        Fail(OtherTenant, NightscoutBreakerTraffic.WriteBack);
        Fail(Tenant, NightscoutBreakerTraffic.CompatibilityProxy);

        var status = await StatusAsync(WriteBackOn);

        status.WriteBack.CircuitBreakerOpen.Should().BeFalse();
        status.Recommendation.Blockers.Should().NotContain(DisconnectBlocker.WriteBackUnhealthy);
    }

    [Fact]
    public async Task AStoredWriteBackChoice_ClearsTheWriteBackBlocker()
    {
        var status = await StatusAsync(WriteBackOn);

        status.Recommendation.Status.Should().Be("safe");
        status.Recommendation.Blockers.Should().BeEmpty();
    }

    [Fact]
    public async Task AStoredWriteBackOff_StillBlocksDisconnect()
    {
        var status = await StatusAsync(new ConnectorWriteBackSettings(true, false));

        status.Recommendation.Status.Should().Be("almost-ready");
        status.Recommendation.Blockers.Should().Equal(DisconnectBlocker.WriteBackNotEnabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATenantWithNoStoredRow_OrADisabledOne_IsNotConfigured(bool storedRow)
    {
        var status = await StatusAsync(storedRow ? new ConnectorWriteBackSettings(false, true) : null);

        status.Recommendation.Status.Should().Be("not-ready");
        status.Recommendation.Blockers.Should().Equal(DisconnectBlocker.ConnectorNotConfigured);
        status.Migration.IsComplete.Should().BeFalse();
        status.Migration.LastSyncTime.Should().BeNull();
    }

    [Theory]
    [InlineData(ConnectorWriteBackPause.NeedsApiSecret)]
    [InlineData(ConnectorWriteBackPause.ApiSecretRefused)]
    public async Task APausedWriteBack_BlocksDisconnectAndNamesItsReason(ConnectorWriteBackPause reason)
    {
        _breaker.Pause(Tenant, reason, "fingerprint");

        var status = await StatusAsync(WriteBackOn);

        status.WriteBack.Pause.Should().Be(reason);
        status.Recommendation.Status.Should().Be("not-ready");
        status.Recommendation.Blockers.Should().Equal(DisconnectBlocker.WriteBackPaused);
    }

    [Fact]
    public async Task AnotherTenantsPause_IsNotReportedAndDoesNotBlock()
    {
        _breaker.Pause(OtherTenant, ConnectorWriteBackPause.NeedsApiSecret, "fingerprint");

        var status = await StatusAsync(WriteBackOn);

        status.WriteBack.Pause.Should().BeNull();
        status.Recommendation.Status.Should().Be("safe");
        status.Recommendation.Blockers.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, CompatibilityBand.Critical, true)]
    [InlineData(84.9, CompatibilityBand.Fair, true)]
    [InlineData(94.9, CompatibilityBand.Good, true)]
    [InlineData(95.0, CompatibilityBand.Excellent, false)]
    [InlineData(100, CompatibilityBand.Excellent, false)]
    public async Task ACompatibilityBandBelowExcellent_BlocksDisconnect(
        double score, CompatibilityBand band, bool blocked)
    {
        var status = await StatusAsync(WriteBackOn, compatibilityScore: score);

        status.Compatibility!.CompatibilityScore.Should().Be(score);
        status.Compatibility.Band.Should().Be(band);
        status.Recommendation.Status.Should().Be(blocked ? "almost-ready" : "safe");
        status.Recommendation.Blockers.Should().Equal(
            blocked ? [DisconnectBlocker.CompatibilityBelowThreshold] : []);
    }

    [Fact]
    public async Task AProxyWithNoComparisons_HasNoDataAndDoesNotBlockDisconnect()
    {
        var status = await StatusAsync(WriteBackOn, compatibilityScore: 0, totalRequests: 0);

        status.Compatibility!.Band.Should().Be(CompatibilityBand.NoData);
        status.Compatibility.CompatibilityScore.Should().BeNull();
        status.Recommendation.Status.Should().Be("safe");
        status.Recommendation.Blockers.Should().BeEmpty();
    }

    [Fact]
    public async Task AMigrationNotStarted_IsItsOwnBlocker()
    {
        var status = await StatusAsync(WriteBackOn, synced: false);

        status.Recommendation.Status.Should().Be("not-ready");
        status.Recommendation.Blockers.Should().Equal(DisconnectBlocker.MigrationNotStarted);
    }

    [Fact]
    public async Task OneStatusRequest_ReadsTheSettingsAndTheHealthStateOnce()
    {
        await StatusAsync(WriteBackOn);

        _connectors.Verify(c => c.GetWriteBackSettingsAsync("Nightscout", It.IsAny<CancellationToken>()), Times.Once);
        _connectors.Verify(c => c.GetHealthStateAsync("Nightscout", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ATenantThatIsNotConfigured_ReadsNoHealthState()
    {
        await StatusAsync(null);

        _connectors.Verify(c => c.GetHealthStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnEnabledTenantWithASuccessfulSync_ReportsMigrationComplete()
    {
        var status = await StatusAsync(new ConnectorWriteBackSettings(true, false));

        status.Migration.IsComplete.Should().BeTrue();
        status.Migration.LastSyncTime.Should().NotBeNull();
    }
}
