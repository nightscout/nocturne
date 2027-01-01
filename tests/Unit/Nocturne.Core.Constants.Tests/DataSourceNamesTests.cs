using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Constants.Tests;

[Trait("Category", "Unit")]
public class DataSourceNamesTests
{
    [Fact]
    public void EveryKind_IsTheKindOfExactlyOneSource()
    {
        DataSourceNames.Kinds.Values.Should().BeEquivalentTo(Enum.GetValues<DataSourceKind>());
    }

    [Fact]
    public void NoSource_HasBothABrandAndAKind()
    {
        DataSourceNames.Brands.Keys.Intersect(DataSourceNames.Kinds.Keys, StringComparer.OrdinalIgnoreCase)
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("XDRIP", "xDrip+")]
    [InlineData("spike", "Spike")]
    [InlineData("loop", "Loop")]
    [InlineData("openaps", "OpenAPS")]
    [InlineData("aaps", "AndroidAPS")]
    [InlineData("iaps", "iAPS")]
    [InlineData("trio", "Trio")]
    [InlineData("rockit", "Rockit")]
    [InlineData("xdrip4ios", "xDrip4iOS")]
    [InlineData("zukka", "Zukka")]
    [InlineData("juggluco", "Juggluco")]
    [InlineData("glucotracker", "GlucoTracker")]
    [InlineData("omnipod", "Omnipod")]
    [InlineData("nightscout-uploader", "Nightscout Uploader")]
    [InlineData("prelude", "Prelude")]
    [InlineData("pebble", "Pebble")]
    public void ABrand_IsFoundWithoutCase(string id, string brand)
    {
        DataSourceNames.Brands[id].Should().Be(brand);
    }

    [Fact]
    public void TheBrands_AreExactlyTheAppsTheWatchfaceAndOmnipod()
    {
        DataSourceNames.Brands.Should().HaveCount(16);
    }
}
