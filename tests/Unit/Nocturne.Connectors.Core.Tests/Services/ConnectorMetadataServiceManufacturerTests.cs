using FluentAssertions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ConnectorMetadataServiceManufacturerTests
{
    [ConnectorRegistration("ManufacturerTest", "manufacturer-test", "MANUFACTURER_TEST", "ManufacturerTest", "manufacturer-test-connector", Manufacturer = "acme", Relay = false, LegacyDataSourceIds = ["manufacturer-test-old"])]
    public class ManufacturerConfig : BaseConnectorConfiguration;

    [ConnectorRegistration("AggregatorTest", "aggregator-test", "AGGREGATOR_TEST", "AggregatorTest", "aggregator-test-connector", Manufacturer = null, Relay = false, LegacyDataSourceIds = ["aggregator-test-old"])]
    public class AggregatorConfig : BaseConnectorConfiguration;

    [Theory]
    [InlineData("manufacturer-test-connector", "acme")]
    [InlineData("MANUFACTURER-TEST-CONNECTOR", "acme")]
    [InlineData("manufacturer-test-old", "acme")]
    [InlineData("aggregator-test-connector", null)]
    [InlineData("aggregator-test-old", null)]
    [InlineData("not-a-connector", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ManufacturerOfDataSource_IsTheDeclaredManufacturerOfTheConnectorThatOwnsTheSource(
        string? dataSource, string? expected)
    {
        ConnectorMetadataService.ManufacturerOfDataSource(dataSource).Should().Be(expected);
    }
}
