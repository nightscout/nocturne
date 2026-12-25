using FluentAssertions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Xunit;

namespace Nocturne.API.Tests.Connectors;

[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ConnectorTraitsTests
{
    private static IEnumerable<ConnectorMetadataService.ConnectorDisplayInfo> Connectors =>
        ConnectorMetadataService.GetAll();

    private static bool DeclaresRelay(ConnectorMetadataService.ConnectorDisplayInfo connector) =>
        ConnectorMetadataService.GetRegistrationByConnectorId(connector.ConnectorId)!.Relay;

    [Fact]
    public void RelayConnectors_HoldsExactlyTheConnectorsThatDeclareRelay()
    {
        var registeredIds = Connectors.Select(c => c.DataSourceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var declared = Connectors.Where(DeclaresRelay).Select(c => c.DataSourceId);
        var listedConnectors = DataSources.RelayConnectors.Where(registeredIds.Contains);

        listedConnectors.Should().BeEquivalentTo(declared);
    }

    [Fact]
    public void GlucoseOnlyRelayConnectors_HoldsExactlyTheConnectorsThatDeclareRelaysGlucoseOnly()
    {
        var declared = Connectors
            .Where(c => ConnectorMetadataService.GetRegistrationByConnectorId(c.ConnectorId)!.RelaysGlucoseOnly)
            .Select(c => c.DataSourceId);

        DataSources.GlucoseOnlyRelayConnectors.Should().BeEquivalentTo(declared);
    }

    [Fact]
    public void NoConnectorDeclaresBothRelayAndRelaysGlucoseOnly()
    {
        Connectors.Select(c => ConnectorMetadataService.GetRegistrationByConnectorId(c.ConnectorId)!)
            .Should().NotContain(r => r.Relay && r.RelaysGlucoseOnly);
    }

    [Fact]
    public void EveryRelayListedThatIsNotARegisteredConnector_IsAnImportSource()
    {
        var registeredIds = Connectors.Select(c => c.DataSourceId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        DataSources.RelayConnectors.Where(r => !registeredIds.Contains(r)).Should().BeEquivalentTo(
            [DataSources.MongoDbImport, DataSources.NightscoutApiImport, DataSources.CsvImport, DataSources.TidepoolImport]);
    }

    [Fact]
    public void EveryLegacyDataSourceId_NamesNoOtherDataSource()
    {
        var current = Connectors.Select(c => c.DataSourceId).ToList();
        var legacy = Connectors
            .SelectMany(c => ConnectorMetadataService.GetRegistrationByConnectorId(c.ConnectorId)!.LegacyDataSourceIds)
            .ToList();

        current.Concat(legacy).Should().OnlyHaveUniqueItems(id => id.ToLowerInvariant());
    }

    [Theory]
    [InlineData(DataSources.DexcomConnector, "dexcom")]
    [InlineData(DataSources.LibreConnector, "abbott")]
    [InlineData(DataSources.CareLinkConnector, "medtronic")]
    [InlineData(DataSources.TConnectSyncConnector, "tandem")]
    [InlineData(DataSources.MyLifeConnector, "ypsomed")]
    [InlineData(DataSources.EversenseConnector, "senseonics")]
    [InlineData(DataSources.GlookoConnector, null)]
    [InlineData(DataSources.GlookoXtConnector, null)]
    [InlineData(DataSources.NightscoutConnector, null)]
    [InlineData(DataSources.TwiistConnector, null)]
    [InlineData(DataSources.XDrip, null)]
    [InlineData(null, null)]
    public void ManufacturerOfDataSource_ReadsTheRegistration(string? dataSource, string? manufacturer)
    {
        ConnectorMetadataService.ManufacturerOfDataSource(dataSource).Should().Be(manufacturer);
    }

    [Fact]
    public void ALegacyDataSourceId_ResolvesToItsConnectorsManufacturer()
    {
        ConnectorMetadataService.ManufacturerOfDataSource(DataSources.MiniMedConnector).Should().Be(
            ConnectorMetadataService.GetRegistrationByConnectorId("carelink")!.Manufacturer);
        ConnectorMetadataService.ManufacturerOfDataSource(DataSources.MiniMedConnector.ToUpperInvariant())
            .Should().Be("medtronic");
    }
}
