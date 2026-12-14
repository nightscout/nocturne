using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Services;
using Xunit;

namespace Nocturne.Core.Models.Tests.Services;

[Trait("Category", "Unit")]
public class DataSourceLabelTests
{
    [Fact]
    public void ALabel_StartsWithNeitherABrandNorAKind()
    {
        var label = new DataSourceLabel();

        label.Id.Should().BeEmpty();
        label.BrandName.Should().BeNull();
        label.Kind.Should().BeNull();
    }

    [Fact]
    public void ALabel_IsServedAsCamelCaseJsonWithTheKindAsItsName()
    {
        var json = JsonSerializer.Serialize(new DataSourceLabel { Id = "csv-import", Kind = DataSourceKind.CsvImport });

        json.Should().Contain("\"id\":\"csv-import\"").And.Contain("\"kind\":\"CsvImport\"").And.Contain("\"brandName\":null");
    }
}
