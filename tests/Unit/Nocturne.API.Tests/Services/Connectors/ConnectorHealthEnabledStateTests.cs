using Nocturne.Core.Models.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// The health surface is where an operator checks whether a connector is running. It reads the same
/// <c>Enabled</c> configuration that decides installation and polling, so a switch the other two
/// honour and this one does not reports a connector as live while nothing syncs it.
/// </summary>
public class ConnectorHealthEnabledStateTests
{
    [Theory]
    [InlineData("Parameters:Connectors:Settings:Enabled")]
    [InlineData("Connectors:Settings:Enabled")]
    public async Task DisablingConnectorsGlobally_ReportsEveryConnectorDisabled(string key)
    {
        var statuses = await Service((key, "false")).GetConnectorStatusesAsync();

        statuses.Should().NotBeEmpty();
        statuses.Should().OnlyContain(status => status.IsEnabled == false && status.Status == ConnectionStatus.Disabled);
    }

    [Fact]
    public async Task TheEnabledVariable_IsReportedAsTheSectionIs()
    {
        var statuses = await Service(
            ("Connectors:Settings:Enabled", "true"),
            ("CONNECT_NOCTURNE_REMOTE_ENABLED", "false")).GetConnectorStatusesAsync();

        statuses.Where(s => !s.IsEnabled).Should().ContainSingle()
            .Which.Id.Should().Be("nocturneremote");
    }

    /// <summary>
    /// The chain enables as well as disables. A connector the configuration switches on is
    /// installed and polled on that alone, with no database row, so the health surface reports it
    /// enabled on the same evidence rather than as unconfigured.
    /// </summary>
    [Theory]
    [InlineData("Parameters:Connectors:Settings:Enabled")]
    [InlineData("Connectors:Settings:Enabled")]
    public async Task EnablingConnectorsGlobally_ReportsThemEnabledWithNoDatabaseRow(string key)
    {
        var statuses = await Service((key, "true")).GetConnectorStatusesAsync();

        statuses.Should().NotBeEmpty();
        statuses.Should().OnlyContain(status => status.IsEnabled && !status.HasDatabaseConfig);
    }

    /// <summary>
    /// Silence is neither a yes nor a no. A connector with no configuration row and no configured
    /// switch is unconfigured, and the aggregate drops an unconfigured connector that holds no data
    /// — so defaulting the missing switch either way would put every connector on the dashboard.
    /// </summary>
    [Fact]
    public async Task WithNoEnabledSettingAnywhere_NoConnectorIsReportedAtAll()
    {
        (await Service().GetConnectorStatusesAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task ConnectorCounts_AreLifetimeAndSayNoWindow(string enabled)
    {
        var statuses = await Service(("Connectors:Settings:Enabled", enabled)).GetConnectorStatusesAsync();

        statuses.Should().NotBeEmpty();
        statuses.Should().OnlyContain(status => status.TotalEntriesWindowDays == null);
    }

    [Fact]
    public async Task OnlyAListedConfigurationIsRead()
    {
        var error = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        var connectorConfig = new Mock<IConnectorConfigurationService>();
        connectorConfig
            .Setup(s => s.GetAllConnectorStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. ConnectorMetadataService.GetAll().Select(c => new ConnectorStatusInfo
            {
                ConnectorName = c.ConnectorName.ToLowerInvariant(),
                HasDatabaseConfig = c.ConnectorName.Equals("Dexcom", StringComparison.OrdinalIgnoreCase),
            })]);
        connectorConfig
            .Setup(s => s.GetConfigurationAsync("dexcom", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse { ConnectorName = "dexcom", IsActive = true, IsHealthy = false, LastErrorAt = error });

        var statuses = await Service(connectorConfig).GetConnectorStatusesAsync();

        var dexcom = statuses.Should().ContainSingle().Subject;
        (dexcom.Id, dexcom.Status, dexcom.LastErrorAt).Should().Be(("dexcom", ConnectionStatus.Error, error));
        connectorConfig.Verify(
            s => s.GetConfigurationAsync(It.Is<string>(name => name != "dexcom"), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AConnectorWithNoGlucoseOrTreatmentShowsItsRecordsAndSaysSo()
    {
        var glooko = ConnectorMetadataService.GetByConnectorId("Glooko")!.DataSourceId;
        var latest = DateTime.UtcNow.AddHours(-1);
        DataSourceStats Holding(string type) => DataSourceStats.Empty(glooko) with
        {
            TypeBreakdown = new() { [type] = 5 }, TypeBreakdownLast24Hours = new() { [type] = 2 }, LastOtherTime = latest,
        };

        var steps = (await Service(NoStoredConfiguration(), Holding("Steps")).GetConnectorStatusesAsync()).Should().ContainSingle().Subject;
        var meter = (await Service(NoStoredConfiguration(), Holding("ManualBG")).GetConnectorStatusesAsync()).Should().ContainSingle().Subject;

        (steps.TotalEntries, steps.EntriesLast24Hours, steps.LastEntryTime).Should().Be((5, 2, latest));
        steps.TotalItemsBreakdown.Should().BeEquivalentTo(new Dictionary<string, long> { ["Steps"] = 5 });
        steps.HasGlucoseOrTreatment.Should().BeFalse();
        meter.HasGlucoseOrTreatment.Should().BeTrue();
    }

    private static Mock<IConnectorConfigurationService> NoStoredConfiguration()
    {
        var connectorConfig = new Mock<IConnectorConfigurationService>();
        connectorConfig
            .Setup(s => s.GetAllConnectorStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        connectorConfig
            .Setup(s => s.GetConfigurationAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectorConfigurationResponse?)null);
        return connectorConfig;
    }

    private static ConnectorHealthService Service(params (string Key, string Value)[] settings) =>
        Service(NoStoredConfiguration(), null, settings);

    private static ConnectorHealthService Service(
        Mock<IConnectorConfigurationService> connectorConfig, params (string Key, string Value)[] settings) =>
        Service(connectorConfig, null, settings);

    private static ConnectorHealthService Service(
        Mock<IConnectorConfigurationService> connectorConfig, DataSourceStats? held, params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();

        var dataSources = new Mock<IDataSourceService>();
        dataSources
            .Setup(s => s.GetDataSourceStatsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> asked, CancellationToken _) =>
                asked.ToDictionary(
                    dataSource => dataSource,
                    dataSource => dataSource == held?.DataSource ? held : DataSourceStats.Empty(dataSource)));
        dataSources
            .Setup(s => s.ConnectorsWithRecordsSinceAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());

        return new ConnectorHealthService(
            configuration,
            dataSources.Object,
            connectorConfig.Object,
            [],
            NoUnreadRecords.Instance,
            Mock.Of<ITenantAccessor>(),
            NullLogger<ConnectorHealthService>.Instance,
            TimeProvider.System);
    }
}
