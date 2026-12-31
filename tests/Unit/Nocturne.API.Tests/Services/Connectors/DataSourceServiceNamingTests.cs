using FluentAssertions;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// Covers how <see cref="DataSourceService.CreateDataSourceInfo"/> names a source: by the catalogue the
/// web reads (<see cref="ConnectorMetadataService.GetDataSourceLabels"/>), so a source has one name.
/// </summary>
[Trait("Category", "Unit")]
public class DataSourceServiceNamingTests
{
    private static Dictionary<string, DataSourceLabel> Labels =>
        ConnectorMetadataService.GetDataSourceLabels().ToDictionary(l => l.Id);

    public static TheoryData<string> RecognizedSourceIds =>
        new(DataSourceService.RecognizedSources.Select(s => s.SourceId));

    [Theory]
    [MemberData(nameof(RecognizedSourceIds))]
    public void EveryRecognizedSource_IsNamedByItsCatalogueBrand(string sourceId)
    {
        Labels.Should().ContainKey(sourceId.ToLowerInvariant());
        var brand = Labels[sourceId.ToLowerInvariant()].BrandName;
        brand.Should().NotBeNullOrWhiteSpace();
        DataSourceService.BrandOf(sourceId).Should().Be(brand);
    }

    [Theory]
    [InlineData("xDrip4iOS-iPhone", null, DataSources.XDrip4iOS)]
    [InlineData("xDrip4iO5", null, DataSources.XDrip4iOS)]
    [InlineData("Zukka", null, DataSources.Zukka)]
    [InlineData("juggluco-pixel", null, DataSources.Juggluco)]
    [InlineData("glucotracker", null, DataSources.GlucoTracker)]
    [InlineData("Omnipod DASH", null, DataSources.Omnipod)]
    [InlineData("dexcom-g7", null, DataSources.DexcomConnector)]
    [InlineData("FreeStyle Libre 3", null, DataSources.LibreConnector)]
    [InlineData("tandem t:slim X2", null, DataSources.TConnectSyncConnector)]
    [InlineData("medtronic-780g", DataSources.CareLinkConnector, DataSources.CareLinkConnector)]
    public void AHardwareOrAppDevice_ReadsAsItsCatalogueBrand(string device, string? dataSource, string sourceId)
    {
        var info = DataSourceService.CreateDataSourceInfo(device, dataSource, SourceHandle.Device);

        info.Name.Should().Be(Labels[sourceId].BrandName);
        info.Kind.Should().BeNull();
    }

    [Fact]
    public void AConnectorSource_ReadsAsItsRegisteredDisplayName()
    {
        var info = DataSourceService.CreateDataSourceInfo(
            DataSources.GlookoConnector, DataSources.GlookoConnector, SourceHandle.DataSource);

        info.Category.Should().Be("connector");
        info.Name.Should().Be(ConnectorMetadataService.GetByDataSourceId(DataSources.GlookoConnector)!.DisplayName);
    }

    [Theory]
    [InlineData(DataSources.CsvImport, DataSourceKind.CsvImport)]
    [InlineData(DataSources.ManualEntry, DataSourceKind.ManualEntry)]
    [InlineData(DataSources.DemoService, DataSourceKind.Demo)]
    public void ASourceWithNoBrand_CarriesItsKind(string dataSource, DataSourceKind kind)
    {
        var info = DataSourceService.CreateDataSourceInfo("pump-42", dataSource, SourceHandle.Device);

        info.Kind.Should().Be(kind);
    }

    [Fact]
    public void DemoData_KeepsItsDemoCategory()
    {
        var info = DataSourceService.CreateDataSourceInfo("pump-42", DataSources.DemoService, SourceHandle.Device);

        info.Category.Should().Be("demo");
        info.SourceType.Should().Be("demo");
    }

    [Fact]
    public void AnUnrecognizedDevice_HasNoKind()
    {
        var info = DataSourceService.CreateDataSourceInfo("my-phone", null, SourceHandle.Device);

        info.Kind.Should().BeNull();
        info.Category.Should().Be("unknown");
    }

    [Fact]
    public void AStreamRenamedAndroidAps_LosesTheKindOfItsDataSource()
    {
        var info = DataSourceService.DescribeStream(
            DataSources.ApiClient, "pixel", new HashSet<string> { "pixel" });

        info.Name.Should().Be(DataSourceNames.Brands[DataSources.AndroidAps]);
        info.Kind.Should().BeNull();
    }
}
