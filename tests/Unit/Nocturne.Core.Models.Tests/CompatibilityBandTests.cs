using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class CompatibilityBandTests
{
    [Theory]
    [InlineData(100, CompatibilityBand.Excellent)]
    [InlineData(95, CompatibilityBand.Excellent)]
    [InlineData(94.99, CompatibilityBand.Good)]
    [InlineData(85, CompatibilityBand.Good)]
    [InlineData(84.99, CompatibilityBand.Fair)]
    [InlineData(70, CompatibilityBand.Fair)]
    [InlineData(69.99, CompatibilityBand.Poor)]
    [InlineData(50, CompatibilityBand.Poor)]
    [InlineData(49.99, CompatibilityBand.Critical)]
    [InlineData(0, CompatibilityBand.Critical)]
    public void A_score_is_in_the_band_whose_minimum_it_reaches(double score, CompatibilityBand expected)
    {
        CompatibilityBands.From(score, 10).Should().Be(expected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void No_requests_is_no_data_whatever_the_score(int totalRequests)
    {
        CompatibilityBands.From(100, totalRequests).Should().Be(CompatibilityBand.NoData);
    }

    [Fact]
    public void One_request_is_enough_data()
    {
        CompatibilityBands.From(100, 1).Should().Be(CompatibilityBand.Excellent);
    }

    [Fact]
    public void No_score_is_no_data()
    {
        CompatibilityBands.From(null, 10).Should().Be(CompatibilityBand.NoData);
    }

    [Theory]
    [InlineData(CompatibilityBand.Fair, CompatibilityBand.Good, true)]
    [InlineData(CompatibilityBand.Good, CompatibilityBand.Good, false)]
    [InlineData(CompatibilityBand.Excellent, CompatibilityBand.Good, false)]
    [InlineData(CompatibilityBand.Good, CompatibilityBand.Excellent, true)]
    [InlineData(CompatibilityBand.NoData, CompatibilityBand.Excellent, false)]
    public void A_band_is_below_a_bar_only_when_it_has_data_and_ranks_lower(
        CompatibilityBand band, CompatibilityBand bar, bool expected)
    {
        CompatibilityBands.IsBelow(band, bar).Should().Be(expected);
    }

    [Fact]
    public void A_band_is_served_as_its_name()
    {
        JsonSerializer.Serialize(CompatibilityBand.NoData).Should().Be("\"NoData\"");
        JsonSerializer.Deserialize<CompatibilityBand>("\"Critical\"").Should().Be(CompatibilityBand.Critical);
    }
}
