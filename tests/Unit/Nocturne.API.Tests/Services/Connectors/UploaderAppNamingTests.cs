using FluentAssertions;
using Nocturne.API.Services.Connectors;
using Nocturne.Core.Constants;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

[Trait("Category", "Unit")]
public class UploaderAppNamingTests
{
    public static TheoryData<string> UploaderIds => new(DataSourceService.UploaderApps().Select(a => a.Id));

    [Theory]
    [MemberData(nameof(UploaderIds))]
    public void EveryUploaderApp_IsNamedByItsCatalogueBrand(string id)
    {
        DataSourceNames.Brands.Should().ContainKey(id, "every uploader app has a brand name in the catalogue");

        var app = DataSourceService.UploaderApps().Single(a => a.Id == id);
        app.Name.Should().NotBeNullOrWhiteSpace().And.Be(DataSourceNames.Brands[id]);
    }

    [Fact]
    public void EveryUploaderId_IsListedOnce()
    {
        DataSourceService.UploaderApps().Select(a => a.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void AndroidAps_HasOneNameOnTheListAndInTheCatalogue()
    {
        DataSourceService.UploaderApps().Single(a => a.Id == DataSources.AndroidAps).Name.Should().Be("AndroidAPS");
    }
}
