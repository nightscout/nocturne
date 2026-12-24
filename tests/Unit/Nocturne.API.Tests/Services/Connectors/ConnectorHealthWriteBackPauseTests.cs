using Nocturne.Core.Models.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// A paused write-back is served beside the connector's state, not in place of it: the connector
/// still reads from its source, so its state and health stay what the sync made them.
/// </summary>
public class ConnectorHealthWriteBackPauseTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    [Theory]
    [InlineData(ConnectorWriteBackPause.NeedsApiSecret)]
    [InlineData(ConnectorWriteBackPause.ApiSecretRefused)]
    public async Task APausedConnector_ReportsItsPause_AndKeepsItsState(ConnectorWriteBackPause pause)
    {
        var pauses = new Mock<IConnectorWriteBackPauses>();
        pauses.Setup(p => p.Get("nightscout", Tenant)).Returns(pause);

        var statuses = (await Service(pauses.Object).GetConnectorStatusesAsync()).ToList();

        statuses.Single(s => s.Id == "nightscout").WriteBackPause.Should().Be(pause);
        statuses.Where(s => s.Id != "nightscout").Should().OnlyContain(s => s.WriteBackPause == null);
        statuses.Single(s => s.Id == "nightscout").Status.Should().Be(ConnectionStatus.Quiet);
    }

    [Fact]
    public async Task AConnectorWithNoPause_ReportsNone()
    {
        var statuses = await Service(Mock.Of<IConnectorWriteBackPauses>()).GetConnectorStatusesAsync();

        statuses.Should().NotBeEmpty();
        statuses.Should().OnlyContain(s => s.WriteBackPause == null);
    }

    private static ConnectorHealthService Service(IConnectorWriteBackPauses pauses)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>("Connectors:Settings:Enabled", "true")])
            .Build();

        var dataSources = new Mock<IDataSourceService>();
        dataSources
            .Setup(s => s.GetDataSourceStatsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> asked, CancellationToken _) =>
                asked.ToDictionary(dataSource => dataSource, DataSourceStats.Empty));

        dataSources
            .Setup(s => s.ConnectorsWithRecordsSinceAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());

        var connectorConfig = new Mock<IConnectorConfigurationService>();
        connectorConfig
            .Setup(s => s.GetAllConnectorStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        connectorConfig
            .Setup(s => s.GetConfigurationAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectorConfigurationResponse?)null);

        var tenant = new Mock<ITenantAccessor>();
        tenant.SetupGet(t => t.TenantId).Returns(Tenant);

        return new ConnectorHealthService(
            configuration,
            dataSources.Object,
            connectorConfig.Object,
            [pauses],
            NoUnreadRecords.Instance,
            tenant.Object,
            NullLogger<ConnectorHealthService>.Instance,
            TimeProvider.System);
    }
}
