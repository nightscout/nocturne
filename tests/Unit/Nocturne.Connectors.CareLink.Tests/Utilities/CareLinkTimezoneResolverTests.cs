using System.Globalization;
using FluentAssertions;
using Nocturne.Connectors.CareLink.Utilities;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Utilities;

public class CareLinkTimezoneResolverTests
{
    private const string Eastern = "Australian Eastern Standard Time";
    private const string Summer = "2026-01-15T00:00:00Z";
    private const string Winter = "2026-07-15T00:00:00Z";

    private static CareLinkOriginZone? Resolve(
        string? name, string? setup = null, double? offsetHours = null, string at = Summer) =>
        CareLinkTimezoneResolver.Resolve(
            name,
            setup,
            offsetHours is { } hours ? TimeSpan.FromHours(hours).TotalMilliseconds : null,
            DateTimeOffset.Parse(at, CultureInfo.InvariantCulture).ToUnixTimeMilliseconds());

    [Theory]
    [InlineData("Australian Western Standard Time", "Australia/Perth", null)]
    [InlineData("Australian Central Western Standard Time", "Australia/Eucla", null)]
    [InlineData("Australian Central Standard Time", "Australia/Adelaide", "Australia/Darwin")]
    [InlineData(Eastern, "Australia/Sydney", "Australia/Brisbane")]
    [InlineData("Australia/Perth", "Australia/Perth", null)]
    public void Resolve_GivesTheZoneOfTheName_AndTheOtherOneItCanMean(string name, string iana, string? alternative) =>
        Resolve(name).Should().Be(new CareLinkOriginZone(iana, alternative));

    /// <summary>
    /// The offset of the pump tells a zone with summer time from one without only while summer time is in force.
    /// </summary>
    [Theory]
    [InlineData(Eastern, Summer, 10.0, "Australia/Brisbane", null)]
    [InlineData(" australian eastern standard time ", Summer, 10.0, "Australia/Brisbane", null)]
    [InlineData(Eastern, Summer, 11.0, "Australia/Sydney", null)]
    [InlineData(Eastern, Summer, 8.0, "Australia/Sydney", "Australia/Brisbane")]
    [InlineData(Eastern, Winter, 10.0, "Australia/Sydney", "Australia/Brisbane")]
    [InlineData("Australian Central Standard Time", Summer, 9.5, "Australia/Darwin", null)]
    [InlineData("Australian Central Standard Time", Summer, 10.5, "Australia/Adelaide", null)]
    [InlineData("Australian Central Standard Time", Winter, 9.5, "Australia/Adelaide", "Australia/Darwin")]
    [InlineData("Australia/Sydney", Summer, 10.0, "Australia/Sydney", null)]
    public void Resolve_TellsZonesOfOneNameApart_ByThePumpOffsetInSummer(
        string name, string at, double offsetHours, string expected, string? alternative) =>
        Resolve(name, null, offsetHours, at).Should().Be(new CareLinkOriginZone(expected, alternative));

    [Theory]
    [InlineData(Eastern, "Australia/Brisbane", Winter, 10.0, "Australia/Brisbane")]
    [InlineData(Eastern, "Australia/Sydney", Winter, 10.0, "Australia/Sydney")]
    [InlineData(Eastern, "Australia/Sydney", Summer, 10.0, "Australia/Sydney")]
    [InlineData(Eastern, "Australia/Melbourne", Summer, 10.0, "Australia/Melbourne")]
    [InlineData(Eastern, "Australia/Brisbane", Summer, null, "Australia/Brisbane")]
    [InlineData("Mountain Standard Time", "America/Phoenix", Winter, -7.0, "America/Phoenix")]
    [InlineData("Totally Made Up Zone Name", "Europe/Berlin", Winter, 2.0, "Europe/Berlin")]
    public void Resolve_TakesTheZoneOfTheSettings_WhenTheNameCanMeanItOrThePumpFitsIt(
        string name, string setup, string at, double? offsetHours, string expected) =>
        Resolve(name, setup, offsetHours, at).Should().Be(new CareLinkOriginZone(expected));

    /// <summary>A zone of the settings that is UTC or a fixed offset names no place, also when the pump fits it.</summary>
    [Theory]
    [InlineData("Europe/Berlin", 10.0)]
    [InlineData("Not/AZone", 10.0)]
    [InlineData("Etc/GMT-10", 10.0)]
    [InlineData("UTC", 0.0)]
    [InlineData("", 10.0)]
    public void Resolve_PassesOverAZoneOfTheSettingsThatDoesNotFit(string setup, double offsetHours) =>
        Resolve(Eastern, setup, offsetHours, Winter)
            .Should().Be(new CareLinkOriginZone("Australia/Sydney", "Australia/Brisbane"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Totally Made Up Zone Name")]
    [InlineData("UTC")]
    public void Resolve_ReturnsNull_ForANameThatGivesNoZone(string? name)
    {
        Resolve(name).Should().BeNull();
        Resolve(name, "Europe/Berlin", 10.0).Should().BeNull();
    }
}
