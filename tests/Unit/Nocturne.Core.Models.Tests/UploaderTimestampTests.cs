using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class UploaderTimestampTests
{
    [Fact]
    public void TryParse_ZSuffixedString_IsUtc()
    {
        UploaderTimestamp.TryParse("2026-09-26T10:00:00.000Z", out var parsed).Should().BeTrue();

        parsed.Should().Be(new DateTimeOffset(2026, 9, 26, 10, 0, 0, TimeSpan.Zero));
        parsed.Offset.Should().Be(TimeSpan.Zero);
    }

    [Theory]
    [InlineData("2026-09-26T10:00:00+05:00", 300)]
    [InlineData("2026-09-26T10:00:00-03:30", -210)]
    public void TryParse_ExplicitOffset_IsKept(string value, int offsetMinutes)
    {
        UploaderTimestamp.TryParse(value, out var parsed).Should().BeTrue();

        parsed.Offset.Should().Be(TimeSpan.FromMinutes(offsetMinutes));
        parsed.UtcDateTime.Should()
            .Be(new DateTime(2026, 9, 26, 10, 0, 0, DateTimeKind.Utc).AddMinutes(-offsetMinutes));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a timestamp")]
    public void TryParse_Unparseable_ReturnsFalse(string? value)
    {
        UploaderTimestamp.TryParse(value, out _).Should().BeFalse();
        UploaderTimestamp.ParseUtcDateTime(value).Should().BeNull();
    }

    [Theory]
    [InlineData("Thu Dec 11 2026 10:00:00 GMT+0100 (Central European Standard Time)", 60, "2026-12-11T09:00:00Z")]
    [InlineData("Thu Dec 11 2026 10:00:00 GMT-0500 (Eastern Standard Time)", -300, "2026-12-11T15:00:00Z")]
    [InlineData("Thu Dec 11 2026 10:00:00 GMT+0100", 60, "2026-12-11T09:00:00Z")]
    [InlineData("Thu Dec 11 2026 10:00:00 GMT-0330", -210, "2026-12-11T13:30:00Z")]
    [InlineData("Thu Dec 11 2026 10:00:00 GMT+0000 (Coordinated Universal Time)", 0, "2026-12-11T10:00:00Z")]
    [InlineData("Tue Dec 01 2026 10:00:00 GMT+0100", 60, "2026-12-01T09:00:00Z")]
    public void TryParse_JavaScriptDateToString_ReadsTheInstantAndOffset(
        string value, int offsetMinutes, string utc)
    {
        UploaderTimestamp.TryParse(value, out var parsed).Should().BeTrue();

        parsed.Offset.Should().Be(TimeSpan.FromMinutes(offsetMinutes));
        parsed.UtcDateTime.Should().Be(DateTime.Parse(utc, null, System.Globalization.DateTimeStyles.AdjustToUniversal));
    }

    [Theory]
    [InlineData("2026-12-11T10:00:00+01:00[Europe/Paris]", 60, "2026-12-11T09:00:00Z")]
    [InlineData("2026-12-11T10:00:00Z[UTC]", 0, "2026-12-11T10:00:00Z")]
    [InlineData("2026-12-11T10:00:00.250-05:00[America/New_York]", -300, "2026-12-11T15:00:00.250Z")]
    public void TryParse_IsoWithABracketedZone_ReadsByTheOffset(string value, int offsetMinutes, string utc)
    {
        UploaderTimestamp.TryParse(value, out var parsed).Should().BeTrue();

        parsed.Offset.Should().Be(TimeSpan.FromMinutes(offsetMinutes));
        parsed.UtcDateTime.Should().Be(DateTime.Parse(utc, null, System.Globalization.DateTimeStyles.AdjustToUniversal));
    }

    [Theory]
    [InlineData("Thu Dec 11 2026 10:00:00 GMT+9900")]
    [InlineData("Thu Dec 32 2026 10:00:00 GMT+0100")]
    [InlineData("Thu Foo 11 2026 10:00:00 GMT+0100")]
    [InlineData("garbage[Europe/Paris]")]
    [InlineData("2026-12-11T10:00:00[Europe/Paris]")]
    [InlineData("2026-12-11 10:00:00[Europe/Paris]")]
    [InlineData("[Europe/Paris]")]
    public void TryParse_MalformedDateToStringOrBracket_ReturnsFalse(string value)
    {
        UploaderTimestamp.TryParse(value, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("2026-12-11T10:00:00Z", TimestampZone.Utc)]
    [InlineData("2026-12-11T10:00:00", TimestampZone.None)]
    [InlineData("2026-12-11 10:00:00", TimestampZone.None)]
    [InlineData("2026-12-11T10:00:00+00:00", TimestampZone.Offset)]
    [InlineData("2026-12-11T10:00:00-05:00", TimestampZone.Offset)]
    [InlineData("Thu Dec 11 2026 10:00:00 GMT-0500 (Eastern Standard Time)", TimestampZone.Offset)]
    [InlineData("Thu Dec 11 2026 10:00:00 GMT+0000", TimestampZone.Offset)]
    [InlineData("2026-12-11T10:00:00-05:00[America/Toronto]", TimestampZone.Offset)]
    [InlineData("2026-12-11T10:00:00Z[UTC]", TimestampZone.Utc)]
    public void TryParse_NamesTheZoneTheStringCarried(string value, TimestampZone expected)
    {
        UploaderTimestamp.TryParse(value, out _, out var zone).Should().BeTrue();

        zone.Should().Be(expected);
    }
}
