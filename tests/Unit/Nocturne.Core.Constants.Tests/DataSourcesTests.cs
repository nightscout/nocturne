using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Constants.Tests;

[Trait("Category", "Unit")]
public class DataSourcesTests
{
    [Theory]
    [InlineData(DataSources.NightscoutConnector)]
    [InlineData(DataSources.NocturneRemoteConnector)]
    [InlineData(DataSources.TidepoolConnector)]
    [InlineData(DataSources.GlookoConnector)]
    [InlineData(DataSources.GlurooConnector)]
    [InlineData(DataSources.MongoDbImport)]
    [InlineData(DataSources.NightscoutApiImport)]
    [InlineData(DataSources.CsvImport)]
    [InlineData(DataSources.TidepoolImport)]
    public void A_connector_or_import_that_copies_another_sources_records_is_a_relay(string dataSource)
    {
        DataSources.IsRelay(dataSource).Should().BeTrue();
        DataSources.IsRelay(dataSource.ToUpperInvariant()).Should().BeTrue();
    }

    [Theory]
    [InlineData(DataSources.NightscoutConnector, true)]
    [InlineData(DataSources.NightscoutApiImport, false)]
    [InlineData(DataSources.NocturneRemoteConnector, false)]
    [InlineData("NIGHTSCOUT-CONNECTOR", false)]
    [InlineData(null, false)]
    public void Only_the_nightscout_connectors_own_source_is_pulled_from_nightscout(string? dataSource, bool expected)
    {
        DataSources.IsNightscoutConnector(dataSource).Should().Be(expected);
    }

    [Theory]
    [InlineData(DataSources.DexcomConnector)]
    [InlineData(DataSources.LibreConnector)]
    [InlineData(DataSources.CareLinkConnector)]
    [InlineData(DataSources.TConnectSyncConnector)]
    [InlineData(DataSources.XDrip)]
    [InlineData(DataSources.AndroidAps)]
    [InlineData(DataSources.Loop)]
    [InlineData(DataSources.Trio)]
    [InlineData(DataSources.ManualEntry)]
    [InlineData(DataSources.ApiClient)]
    [InlineData(null)]
    public void A_device_app_or_person_is_not_a_relay(string? dataSource)
    {
        DataSources.IsRelay(dataSource).Should().BeFalse();
    }

    [Fact]
    public void The_relay_set_holds_only_the_sources_named_above()
    {
        DataSources.RelayConnectors.Should().BeEquivalentTo(
            DataSources.NightscoutConnector,
            DataSources.NocturneRemoteConnector,
            DataSources.TidepoolConnector,
            DataSources.GlookoConnector,
            DataSources.GlurooConnector,
            DataSources.MongoDbImport,
            DataSources.NightscoutApiImport,
            DataSources.CsvImport,
            DataSources.TidepoolImport);
    }
}
