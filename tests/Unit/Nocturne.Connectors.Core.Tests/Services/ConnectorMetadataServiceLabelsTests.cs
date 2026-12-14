using FluentAssertions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

[Trait("Category", "Unit")]
public class ConnectorMetadataServiceLabelsTests
{
    [ConnectorRegistration("LabelTest", "label-test", "LABEL_TEST", "LabelTest", "label-test-connector", displayName: "Label Test", Manufacturer = null, Relay = false, LegacyDataSourceIds = ["Label-Test-Old"])]
    public class LabelConfig : BaseConnectorConfiguration;

    private static Dictionary<string, Nocturne.Core.Models.Services.DataSourceLabel> Labels =>
        ConnectorMetadataService.GetDataSourceLabels().ToDictionary(l => l.Id);

    [Theory]
    [InlineData("label-test-connector")]
    [InlineData("label-test-old")]
    public void ARegisteredConnector_CurrentAndLegacyId_IsServedUnderItsDisplayNameInLowerCase(string id)
    {
        Labels[id].BrandName.Should().Be("Label Test");
        Labels[id].Kind.Should().BeNull();
    }

    [Fact]
    public void TheLegacyIdOfAConnector_IsNotServedAsTheMixedCaseItWasDeclaredIn()
    {
        Labels.Should().NotContainKey("Label-Test-Old");
    }

    [Fact]
    public void AnAppBrand_IsServedWithItsBrandNameAndNoKind()
    {
        Labels[DataSources.XDrip].BrandName.Should().Be("xDrip+");
        Labels[DataSources.XDrip].Kind.Should().BeNull();
    }

    [Fact]
    public void ASourceWithNoBrand_IsServedWithItsKindAndNoBrandName()
    {
        Labels[DataSources.CsvImport].Kind.Should().Be(DataSourceKind.CsvImport);
        Labels[DataSources.CsvImport].BrandName.Should().BeNull();
    }

    [Fact]
    public void TheLabels_AreOrderedById()
    {
        var ids = ConnectorMetadataService.GetDataSourceLabels().Select(l => l.Id).ToList();

        ids.Should().BeInAscendingOrder(StringComparer.Ordinal);
        ids.Should().OnlyHaveUniqueItems();
    }
}
