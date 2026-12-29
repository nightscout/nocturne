using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

[Trait("Category", "Unit")]
public class ConnectorHealthSourceEndTests
{
    private static readonly DateTimeOffset Before = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset After = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_failed_mylife_sync_names_the_end_of_mylife_Cloud_from_1_January()
    {
        (await StatusAsync(Before, ConnectorSyncReason.SignInUnavailable, healthy: false)).SourceEnd.Should().BeNull();

        var status = await StatusAsync(After, ConnectorSyncReason.SignInUnavailable, healthy: false);
        status.StateReason.Should().Be(ConnectorSyncReason.SignInUnavailable);
        status.SourceEnd.Should().Be(ConnectorSourceEnd.MyLifeCloud);
    }

    [Fact]
    public async Task An_error_with_no_reason_names_the_end_too()
    {
        var status = await StatusAsync(After, reason: null, healthy: false);

        status.Status.Should().Be(ConnectionStatus.Error);
        status.SourceEnd.Should().Be(ConnectorSourceEnd.MyLifeCloud);
    }

    [Fact]
    public async Task A_mylife_connector_that_still_syncs_does_not_name_the_end()
    {
        (await StatusAsync(After, reason: null, healthy: true)).SourceEnd.Should().BeNull();
    }

    private static async Task<Nocturne.API.Models.ConnectorStatusDto> StatusAsync(
        DateTimeOffset now, ConnectorSyncReason? reason, bool healthy)
    {
        _ = typeof(MyLifeConnectorConfiguration);
        var dataSources = new Mock<IDataSourceService>();
        dataSources
            .Setup(s => s.GetDataSourceStatsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> asked, CancellationToken _) =>
                asked.ToDictionary(source => source, DataSourceStats.Empty));
        dataSources
            .Setup(s => s.ConnectorsWithRecordsSinceAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());

        var stored = new Mock<IConnectorConfigurationService>();
        stored.Setup(s => s.GetAllConnectorStatusAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        stored
            .Setup(s => s.GetConfigurationAsync("mylife", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = "mylife",
                IsActive = true,
                IsHealthy = healthy,
                LastErrorReason = reason,
                LastErrorAt = healthy ? null : now.UtcDateTime,
            });

        var service = new ConnectorHealthService(
            new ConfigurationBuilder().Build(), dataSources.Object, stored.Object, [Mock.Of<IConnectorWriteBackPauses>()],
            NoUnreadRecords.Instance, Mock.Of<ITenantAccessor>(), NullLogger<ConnectorHealthService>.Instance, new FakeTimeProvider(now));
        return (await service.GetConnectorStatusesAsync()).Single(s => s.Id == "mylife");
    }
}
