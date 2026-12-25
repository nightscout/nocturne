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
    [InlineData(DataSources.GlookoXtConnector)]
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
    [InlineData(DataSources.NightscoutConnector, true)]
    [InlineData(DataSources.XDrip, true)]
    [InlineData(DataSources.NightscoutApiImport, false)]
    [InlineData(DataSources.MongoDbImport, false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void An_import_label_and_a_missing_source_name_no_one_uploader(string? dataSource, bool expected)
    {
        DataSources.NamesOneUploader(dataSource).Should().Be(expected);
    }

    [Fact]
    public void The_glucose_relays_are_the_relays_and_the_glucose_only_relays()
    {
        DataSources.GlucoseRelayConnectors.Should().BeEquivalentTo(
            DataSources.RelayConnectors.Union(DataSources.GlucoseOnlyRelayConnectors, StringComparer.OrdinalIgnoreCase));
        DataSources.GlucoseRelayConnectors.Contains(DataSources.TwiistConnector.ToUpperInvariant()).Should().BeTrue();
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
            DataSources.GlookoXtConnector,
            DataSources.GlurooConnector,
            DataSources.MongoDbImport,
            DataSources.NightscoutApiImport,
            DataSources.CsvImport,
            DataSources.TidepoolImport);
    }

    [Fact]
    public void Twiist_relays_glucose_only_so_it_is_not_a_relay_for_every_kind()
    {
        DataSources.IsRelay(DataSources.TwiistConnector).Should().BeFalse();
        DataSources.IsGlucoseRelay(DataSources.TwiistConnector).Should().BeTrue();
        DataSources.IsGlucoseRelay(DataSources.TwiistConnector.ToUpperInvariant()).Should().BeTrue();
        DataSources.GlucoseOnlyRelayConnectors.Should().BeEquivalentTo(DataSources.TwiistConnector);
    }

    [Fact]
    public void Every_relay_connector_is_a_relay_for_glucose()
    {
        DataSources.RelayConnectors.Should().OnlyContain(r => DataSources.IsGlucoseRelay(r) && DataSources.IsGlucoseRelay(r.ToUpperInvariant()));
    }

    [Theory]
    [InlineData(DataSources.DexcomConnector)]
    [InlineData(DataSources.LibreConnector)]
    [InlineData(DataSources.XDrip)]
    [InlineData(null)]
    public void A_cgms_own_source_is_not_a_relay_for_glucose(string? dataSource)
    {
        DataSources.IsGlucoseRelay(dataSource).Should().BeFalse();
    }
}
