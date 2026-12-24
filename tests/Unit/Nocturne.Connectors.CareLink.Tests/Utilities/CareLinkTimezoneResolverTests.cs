using FluentAssertions;
using Nocturne.Connectors.CareLink.Utilities;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Utilities;

public class CareLinkTimezoneResolverTests
{
    [Theory]
    [InlineData("Australian Western Standard Time", "Australia/Perth")]
    [InlineData("Australian Central Western Standard Time", "Australia/Eucla")]
    public void ResolveIana_MapsCuratedWindowsDisplayName_ToIana(string displayName, string iana) =>
        CareLinkTimezoneResolver.ResolveIana(displayName).Should().Be(iana);

    /// <summary>
    /// The offset of the pump tells a zone with summer time from one without only while summer time is in force.
    /// </summary>
    [Theory]
    [InlineData("Australian Eastern Standard Time", "2026-01-15T00:00:00Z", 10.0, "Australia/Brisbane")]
    [InlineData(" australian eastern standard time ", "2026-01-15T00:00:00Z", 10.0, "Australia/Brisbane")]
    [InlineData("Australian Eastern Standard Time", "2026-01-15T00:00:00Z", 11.0, "Australia/Sydney")]
    [InlineData("Australian Eastern Standard Time", "2026-01-15T00:00:00Z", 8.0, "Australia/Sydney")]
    [InlineData("Australian Eastern Standard Time", "2026-01-15T00:00:00Z", null, "Australia/Sydney")]
    [InlineData("Australian Eastern Standard Time", "2026-07-15T00:00:00Z", 10.0, "Australia/Sydney")]
    [InlineData("Australian Central Standard Time", "2026-01-15T00:00:00Z", 9.5, "Australia/Darwin")]
    [InlineData("Australian Central Standard Time", "2026-01-15T00:00:00Z", 10.5, "Australia/Adelaide")]
    [InlineData("Australian Central Standard Time", "2026-07-15T00:00:00Z", 9.5, "Australia/Adelaide")]
    [InlineData("Mountain Standard Time", "2026-07-15T00:00:00Z", -7.0, "America/Phoenix")]
    [InlineData("Mountain Standard Time", "2026-07-15T00:00:00Z", -6.0, "America/Denver")]
    [InlineData("Mountain Standard Time", "2026-01-15T00:00:00Z", -7.0, "America/Denver")]
    [InlineData("Australia/Sydney", "2026-01-15T00:00:00Z", 10.0, "Australia/Sydney")]
    public void ResolveIana_TellsZonesOfOneNameApart_ByThePumpOffsetInSummer(
        string name, string at, double? offsetHours, string expected) =>
        CareLinkTimezoneResolver.ResolveIana(
                name,
                offsetHours is { } hours ? TimeSpan.FromHours(hours).TotalMilliseconds : null,
                DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds())
            .Should().Be(expected);

    [Fact]
    public void ResolveIana_ResolvesGenuineIanaZone()
    {
        CareLinkTimezoneResolver.ResolveIana("Australia/Perth")
            .Should().Be("Australia/Perth");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Totally Made Up Zone Name")]
    public void ResolveIana_ReturnsNull_ForBlankOrUnknown(string? input)
    {
        CareLinkTimezoneResolver.ResolveIana(input).Should().BeNull();
    }

    [Fact]
    public void ResolveIana_ReturnsNull_ForUtc_NeverSeedsUtc()
    {
        CareLinkTimezoneResolver.ResolveIana("UTC").Should().BeNull();
    }
}
