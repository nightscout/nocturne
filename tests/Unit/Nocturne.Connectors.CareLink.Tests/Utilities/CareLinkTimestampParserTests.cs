using System.Globalization;
using FluentAssertions;
using Nocturne.Connectors.CareLink.Utilities;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Utilities;

public class CareLinkTimestampParserTests
{
    [Fact]
    public void CalculatePumpOffset_ReturnsCorrectOffset_WhenPumpIsAheadOfServer()
    {
        var pumpTimeString = "2024-01-15T14:30:00";
        var serverTimeMs = new DateTimeOffset(2024, 1, 15, 13, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var offsetMs = CareLinkTimestampParser.CalculatePumpOffsetMs(pumpTimeString, serverTimeMs);
        offsetMs.Should().Be(TimeSpan.FromHours(1).TotalMilliseconds);
    }

    [Fact]
    public void CalculatePumpOffset_ReturnsNegativeOffset_WhenPumpIsBehindServer()
    {
        var pumpTimeString = "2024-01-15T08:30:00";
        var serverTimeMs = new DateTimeOffset(2024, 1, 15, 13, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var offsetMs = CareLinkTimestampParser.CalculatePumpOffsetMs(pumpTimeString, serverTimeMs);
        offsetMs.Should().Be(TimeSpan.FromHours(-5).TotalMilliseconds);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(330)]
    [InlineData(570)]
    [InlineData(345)]
    [InlineData(-210)]
    public void CalculatePumpOffset_ReturnsTheZoneOffset_ForWholeHalfAndThreeQuarterHourZones(
        int zoneOffsetMinutes)
    {
        var serverTimeMs = new DateTimeOffset(2024, 1, 15, 13, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var pumpTime = ServerNowPlusOffset(serverTimeMs, zoneOffsetMinutes);

        var offsetMs = CareLinkTimestampParser.CalculatePumpOffsetMs(pumpTime, serverTimeMs);

        offsetMs.Should().Be(TimeSpan.FromMinutes(zoneOffsetMinutes).TotalMilliseconds);
    }

    [Theory]
    [InlineData(330, 4)]
    [InlineData(330, -4)]
    [InlineData(345, 4)]
    [InlineData(-210, -4)]
    [InlineData(60, 3)]
    public void CalculatePumpOffset_AbsorbsAFewMinutesOfClockDrift(int zoneOffsetMinutes, int driftMinutes)
    {
        var serverTimeMs = new DateTimeOffset(2024, 1, 15, 13, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var pumpTime = ServerNowPlusOffset(serverTimeMs, zoneOffsetMinutes + driftMinutes);

        var offsetMs = CareLinkTimestampParser.CalculatePumpOffsetMs(pumpTime, serverTimeMs);

        offsetMs.Should().Be(TimeSpan.FromMinutes(zoneOffsetMinutes).TotalMilliseconds);
    }

    [Fact]
    public void ParseSgTimestamp_LandsOnTheRightInstant_ForAHalfHourZone()
    {
        var serverTimeMs = new DateTimeOffset(2024, 1, 15, 4, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var offsetMs = CareLinkTimestampParser.CalculatePumpOffsetMs("2024-01-15T13:30:00", serverTimeMs);

        var result = CareLinkTimestampParser.ParseSgTimestamp("2024-01-15T13:25:00", offsetMs);

        result.Should().Be(new DateTime(2024, 1, 15, 3, 55, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void ParseSgTimestamp_ConvertsToUtc_WithOffset()
    {
        var sgDatetime = "2024-01-15T14:30:00";
        var pumpOffsetMs = TimeSpan.FromHours(1).TotalMilliseconds;
        var result = CareLinkTimestampParser.ParseSgTimestamp(sgDatetime, pumpOffsetMs);
        result.Should().NotBeNull();
        result!.Value.Should().Be(new DateTime(2024, 1, 15, 13, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void ParseSgTimestamp_ReturnsNull_ForInvalidInput()
    {
        CareLinkTimestampParser.ParseSgTimestamp("not-a-date", 0).Should().BeNull();
    }

    private static string ServerNowPlusOffset(long serverTimeMs, int offsetMinutes) =>
        DateTimeOffset.FromUnixTimeMilliseconds(serverTimeMs)
            .AddMinutes(offsetMinutes)
            .ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
}
