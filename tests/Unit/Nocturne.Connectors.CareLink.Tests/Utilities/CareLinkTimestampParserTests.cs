using FluentAssertions;
using Nocturne.Connectors.CareLink.Utilities;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Utilities;

public class CareLinkTimestampParserTests
{
    [Fact]
    public void ParseSgTimestamp_LandsOnTheRightInstant_ForAHalfHourZone()
    {
        var serverTimeMs = new DateTimeOffset(2024, 1, 15, 4, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var offsetMs = CareLinkPumpOffset.Resolve("2024-01-15T13:30:00", serverTimeMs, null)!.Ms;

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
}
