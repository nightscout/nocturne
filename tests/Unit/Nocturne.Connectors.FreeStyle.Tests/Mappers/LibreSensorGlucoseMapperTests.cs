using FluentAssertions;
using Nocturne.Connectors.FreeStyle.Mappers;
using Nocturne.Connectors.FreeStyle.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.FreeStyle.Tests.Mappers;

public class LibreSensorGlucoseMapperTests
{
    [Theory]
    [InlineData(0, GlucoseDirection.NotComputable)]
    [InlineData(1, GlucoseDirection.SingleDown)]
    [InlineData(2, GlucoseDirection.FortyFiveDown)]
    [InlineData(3, GlucoseDirection.Flat)]
    [InlineData(4, GlucoseDirection.FortyFiveUp)]
    [InlineData(5, GlucoseDirection.SingleUp)]
    public void ConvertMeasurement_ReadsTheTrendArrow(int arrow, GlucoseDirection expected) =>
        Convert("1/14/2025 3:30:00 PM", arrow)!.Direction.Should().Be(expected);

    /// <summary>FactoryTimestamp names no zone and is UTC. How it is read does not follow the host's culture.</summary>
    [Theory]
    [InlineData("1/14/2025 3:30:00 PM", "en-US")]
    [InlineData("14/1/2025 15:30:00", "en-US")]
    [InlineData("14/1/2025 15:30:00", "th-TH")]
    public void ConvertMeasurement_ReadsTheFactoryTimestampAsUtc(string factoryTimestamp, string culture)
    {
        using var _ = new CultureScope(culture);

        Convert(factoryTimestamp)!.Timestamp.Should().Be(new DateTime(2025, 1, 14, 15, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void ConvertMeasurement_AnUnreadableTime_IsNotAReading() =>
        Convert("soon").Should().BeNull();

    private static SensorGlucose? Convert(string factoryTimestamp, int arrow = 3) =>
        new LibreSensorGlucoseMapper().ConvertMeasurement(new LibreGlucoseMeasurement
        {
            FactoryTimestamp = factoryTimestamp, ValueInMgPerDl = 120, TrendArrow = arrow,
        });
}
