using Nocturne.API.Helpers;

namespace Nocturne.API.Tests.Helpers;

[Parity("units.js")]
public class LegacyMmolTests
{
    [Theory]
    [InlineData(180, "10.0")]
    [InlineData(100, "5.6")]
    [InlineData(109, "6.1")]
    [InlineData(300, "16.7")]
    [InlineData(40, "2.2")]
    public void FormatMgdl_IsTheNearestTenthOfNightscoutsFactor(double mgdl, string expected) =>
        LegacyMmol.FormatMgdl(mgdl).Should().Be(expected);

    [Theory]
    [InlineData(0.25, 0.3)]
    [InlineData(-0.25, -0.2)]
    [InlineData(-2.5, -2.5)]
    [InlineData(0.05, 0.1)]
    [InlineData(-0.05, -0.0)]
    [InlineData(-0.26, -0.3)]
    public void RoundToTenth_RoundsAHalfTowardPositiveInfinity(double value, double expected) =>
        LegacyMmol.RoundToTenth(value).Should().Be(expected);

    [Fact]
    public void FromMgdl_OfAValueBelowAHalfTenth_IsZeroWithNoSign() =>
        LegacyMmol.FormatMgdl(0.2).Should().Be("0.0");

    [Theory]
    [InlineData(119, 100, 1.0, "+1")]
    [InlineData(109, 100, 0.5, "+0.5")]
    [InlineData(100, 106, -0.3, "-0.3")]
    [InlineData(100, 100, 0.0, "+0")]
    public void Delta_ScalesEachReadingBeforeTheDifference(
        double recent, double previous, double expected, string display)
    {
        var delta = LegacyMmol.Delta(recent, previous);

        delta.Should().Be(expected);
        LegacyMmol.DeltaDisplay(delta).Should().Be(display);
    }

    [Fact]
    public void DeltaDisplay_OfNegativeZero_HasTheSignOfZero() =>
        LegacyMmol.DeltaDisplay(-0.0).Should().Be("+0");
}
