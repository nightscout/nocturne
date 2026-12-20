using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>The highest reading chart data and actogram data carry: the data's own, with no floor or cap.</summary>
[Trait("Category", "Unit")]
public class GlucoseMaxTests
{
    private static List<GlucosePointDto> Points(params double[] mgdl) =>
        [.. mgdl.Select(sgv => new GlucosePointDto { Sgv = sgv })];

    [Theory]
    [InlineData(100)]
    [InlineData(500)]
    public void IsTheHighestReading_HoweverLowOrHigh(double mgdl)
    {
        new DashboardChartData { GlucoseData = Points(90, mgdl, 80) }.GlucoseMax.Should().Be(mgdl);
        new ActogramReportData { Glucose = Points(90, mgdl, 80) }.GlucoseMax.Should().Be(mgdl);
    }

    [Fact]
    public void ChartData_CountsAnInvalidReadingAboveTheTrustedOnes()
    {
        new DashboardChartData { GlucoseData = Points(120), InvalidGlucoseData = Points(350) }
            .GlucoseMax.Should().Be(350);
    }

    [Fact]
    public void IsNull_WithNoReadings()
    {
        new DashboardChartData().GlucoseMax.Should().BeNull();
        new ActogramReportData().GlucoseMax.Should().BeNull();
    }
}
