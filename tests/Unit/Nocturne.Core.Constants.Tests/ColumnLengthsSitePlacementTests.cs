using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Constants.Tests;

/// <summary>A placement stores its kind, zone and orientation by member name, so every name fits its column.</summary>
[Trait("Category", "Unit")]
public class ColumnLengthsSitePlacementTests
{
    [Fact]
    public void Every_kind_fits_its_column() =>
        Enum.GetNames<SitePlacementKind>().Should().OnlyContain(name => name.Length <= ColumnLengths.SitePlacement.Kind);

    [Fact]
    public void Every_zone_fits_its_column() =>
        Enum.GetNames<BodySite>().Should().OnlyContain(name => name.Length <= ColumnLengths.SitePlacement.BodySite);

    [Fact]
    public void Every_orientation_fits_its_column() =>
        Enum.GetNames<Orientation>().Should().OnlyContain(name => name.Length <= ColumnLengths.SitePlacement.Orientation);
}
