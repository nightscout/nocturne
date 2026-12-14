using FluentAssertions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Xunit;

namespace Nocturne.API.Tests.Connectors;

[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class DataSourceLabelsTests
{
    private static Dictionary<string, Nocturne.Core.Models.Services.DataSourceLabel> Labels =>
        ConnectorMetadataService.GetDataSourceLabels().ToDictionary(l => l.Id);

    private static IEnumerable<string> DataSourceConstants =>
        typeof(DataSources)
            .GetFields()
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!);

    public static TheoryData<string> ConstantIds => new(DataSourceConstants);

    [Theory]
    [MemberData(nameof(ConstantIds))]
    public void EveryDataSourcesConstant_HasABrandNameOrAKind(string id)
    {
        Labels.Should().ContainKey(id);
        var label = Labels[id];
        (label.BrandName is not null ^ label.Kind is not null).Should().BeTrue(
            $"{id} carries a brand name or a kind, not both and not neither");
    }

    [Fact]
    public void EveryRegisteredConnector_CurrentAndLegacyIds_HasItsDisplayNameAsBrand()
    {
        foreach (var connector in ConnectorMetadataService.GetAll())
        {
            var registration = ConnectorMetadataService.GetRegistrationByConnectorId(connector.ConnectorId)!;
            foreach (var id in registration.LegacyDataSourceIds.Prepend(connector.DataSourceId))
            {
                Labels.Should().ContainKey(id.ToLowerInvariant());
                Labels[id.ToLowerInvariant()].BrandName.Should().Be(registration.DisplayName);
            }
        }
    }

    [Fact]
    public void ALegacyCareLinkId_ShowsCareLinksBrandName()
    {
        var careLink = ConnectorMetadataService.GetByDataSourceId(DataSources.CareLinkConnector)!;

        Labels[DataSources.MiniMedConnector].BrandName.Should().Be(careLink.DisplayName);
        Labels[DataSources.CareLinkConnector].BrandName.Should().Be(careLink.DisplayName);
    }

    [Fact]
    public void TheAppBrands_AreTheOnesTheWebShowedBeforeTheyMovedToTheBackend()
    {
        DataSourceNames.Brands.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [DataSources.XDrip] = "xDrip+",
            [DataSources.Spike] = "Spike",
            [DataSources.Loop] = "Loop",
            [DataSources.OpenAps] = "OpenAPS",
            [DataSources.AndroidAps] = "AndroidAPS",
            [DataSources.IAps] = "iAPS",
            [DataSources.Trio] = "Trio",
            [DataSources.Rockit] = "Rockit",
        });
    }

    [Fact]
    public void ASourceHasOneKindOrOneBrand_NeverBoth()
    {
        DataSourceNames.Brands.Keys.Intersect(DataSourceNames.Kinds.Keys, StringComparer.OrdinalIgnoreCase)
            .Should().BeEmpty();
        ConnectorMetadataService.GetDataSourceLabels()
            .Select(l => l.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void EveryKind_NamesASourceThatCanBeServed()
    {
        DataSourceNames.Kinds.Values.Should().BeEquivalentTo(Enum.GetValues<DataSourceKind>());
    }

    [Fact]
    public void EveryServedId_IsLowerCase()
    {
        Labels.Keys.Should().OnlyContain(id => id == id.ToLowerInvariant());
    }
}
