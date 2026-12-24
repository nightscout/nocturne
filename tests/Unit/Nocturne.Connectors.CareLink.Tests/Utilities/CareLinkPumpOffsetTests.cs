using System.Globalization;
using FluentAssertions;
using Nocturne.Connectors.CareLink.Utilities;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Timezones;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Utilities;

public class CareLinkPumpOffsetTests
{
    private static readonly long ServerTimeMs =
        new DateTimeOffset(2024, 1, 15, 13, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    [Fact]
    public void Resolve_ReturnsCorrectOffset_WhenPumpIsAheadOfServer()
    {
        var pumpTimeString = "2024-01-15T14:30:00";
        var offsetMs = CareLinkPumpOffset.Resolve(pumpTimeString, ServerTimeMs, null)!.Ms;
        offsetMs.Should().Be(TimeSpan.FromHours(1).TotalMilliseconds);
    }

    [Fact]
    public void Resolve_ReturnsNegativeOffset_WhenPumpIsBehindServer()
    {
        var pumpTimeString = "2024-01-15T08:30:00";
        var offsetMs = CareLinkPumpOffset.Resolve(pumpTimeString, ServerTimeMs, null)!.Ms;
        offsetMs.Should().Be(TimeSpan.FromHours(-5).TotalMilliseconds);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(330)]
    [InlineData(570)]
    [InlineData(345)]
    [InlineData(-210)]
    public void Resolve_ReturnsTheZoneOffset_ForWholeHalfAndThreeQuarterHourZones(
        int zoneOffsetMinutes)
    {
        var pumpTime = ServerNowPlusOffset(ServerTimeMs, zoneOffsetMinutes);

        var offsetMs = CareLinkPumpOffset.Resolve(pumpTime, ServerTimeMs, null)!.Ms;

        offsetMs.Should().Be(TimeSpan.FromMinutes(zoneOffsetMinutes).TotalMilliseconds);
    }

    [Theory]
    [InlineData(330, 4)]
    [InlineData(330, -4)]
    [InlineData(345, 4)]
    [InlineData(-210, -4)]
    [InlineData(60, 3)]
    public void Resolve_AbsorbsAFewMinutesOfClockDrift(int zoneOffsetMinutes, int driftMinutes)
    {
        var pumpTime = ServerNowPlusOffset(ServerTimeMs, zoneOffsetMinutes + driftMinutes);

        var offsetMs = CareLinkPumpOffset.Resolve(pumpTime, ServerTimeMs, null)!.Ms;

        offsetMs.Should().Be(TimeSpan.FromMinutes(zoneOffsetMinutes).TotalMilliseconds);
    }

    [Fact]
    public void Resolve_WithServerTime_ReportsTheRoundingResidualInMinutes()
    {
        var pumpTime = ServerNowPlusOffset(ServerTimeMs, 60 + 4);

        var offset = CareLinkPumpOffset.Resolve(pumpTime, ServerTimeMs, null)!;

        offset.Source.Should().Be(CareLinkPumpOffsetSource.ServerTime);
        offset.ResidualMinutes.Should().Be(4);
    }

    [Fact]
    public void Resolve_WithServerTimeAndADriftOverTheRoundingStep_ReportsTheResidualThatPutsRecordsOff()
    {
        var pumpTime = ServerNowPlusOffset(ServerTimeMs, 60 + 9);

        var offset = CareLinkPumpOffset.Resolve(pumpTime, ServerTimeMs, null)!;

        offset.Ms.Should().Be(TimeSpan.FromMinutes(75).TotalMilliseconds);
        offset.ResidualMinutes.Should().Be(-6);
    }

    [Theory]
    [InlineData("2024-01-15T14:30:00", 660)]
    [InlineData("2024-07-15T14:30:00", 600)]
    public void Resolve_WithNoServerTime_ReadsTheTenantZoneAtThePumpTime(string pumpTime, int expectedOffsetMinutes)
    {
        var offset = CareLinkPumpOffset.Resolve(pumpTime, 0, Timeline("Australia/Sydney"))!;

        offset.Source.Should().Be(CareLinkPumpOffsetSource.TenantZone);
        offset.Ms.Should().Be(TimeSpan.FromMinutes(expectedOffsetMinutes).TotalMilliseconds);
        offset.ResidualMinutes.Should().BeNull();
    }

    [Theory]
    [InlineData("2024-01-15T14:30:00", "2024-01-15T03:30:00")]
    [InlineData("2024-07-15T14:30:00", "2024-07-15T04:30:00")]
    public void Resolve_WithNoServerTime_PlacesRecordsAtTheirTrueInstant(string pumpTime, string expectedUtc)
    {
        var offset = CareLinkPumpOffset.Resolve(pumpTime, 0, Timeline("Australia/Sydney"))!;

        CareLinkTimestampParser.ParseSgTimestamp(pumpTime, offset.Ms)
            .Should().Be(DateTime.Parse(expectedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal));
    }

    [Fact]
    public void Resolve_WithServerTime_KeepsTheMeasuredOffsetOverTheTenantZone()
    {
        var pumpTime = ServerNowPlusOffset(ServerTimeMs, 330);

        var offset = CareLinkPumpOffset.Resolve(pumpTime, ServerTimeMs, Timeline("Australia/Sydney"))!;

        offset.Source.Should().Be(CareLinkPumpOffsetSource.ServerTime);
        offset.Ms.Should().Be(TimeSpan.FromMinutes(330).TotalMilliseconds);
    }

    [Fact]
    public void Resolve_WithNoServerTime_DoesNotReturnThePumpsEpochTimeAsTheOffset()
    {
        var offset = CareLinkPumpOffset.Resolve("2024-01-15T14:30:00", 0, Timeline("Australia/Sydney"))!;

        Math.Abs(offset.Ms).Should().BeLessThan(TimeSpan.FromHours(15).TotalMilliseconds);
    }

    [Fact]
    public void Resolve_WithNoServerTimeAndNoTimeline_GivesNoOffset()
    {
        CareLinkPumpOffset.Resolve("2024-01-15T14:30:00", 0, null).Should().BeNull();
    }

    [Fact]
    public void Resolve_WithNoServerTimeAndAnEmptyTimeline_GivesNoOffset()
    {
        CareLinkPumpOffset.Resolve("2024-01-15T14:30:00", 0, new TenantZone(new TimezoneTimeline([]), null)).Should().BeNull();
    }

    [Theory]
    [InlineData("2024-01-15T14:30:00", 660)]
    [InlineData("2024-07-15T14:30:00", 600)]
    public void Resolve_WithNoServerTimeAndAnEmptyTimeline_ReadsTheProfileZone(string pumpTime, int expectedOffsetMinutes)
    {
        var offset = CareLinkPumpOffset.Resolve(
            pumpTime, 0, new TenantZone(new TimezoneTimeline([]), "Australia/Sydney"))!;

        offset.Source.Should().Be(CareLinkPumpOffsetSource.TenantZone);
        offset.Ms.Should().Be(TimeSpan.FromMinutes(expectedOffsetMinutes).TotalMilliseconds);
    }

    [Fact]
    public void Resolve_WithNoServerTime_PrefersTheTimelineOverTheProfileZone()
    {
        var zone = Timeline("Australia/Sydney") with { ZoneId = "Asia/Kolkata" };

        var offset = CareLinkPumpOffset.Resolve("2024-01-15T14:30:00", 0, zone)!;

        offset.Ms.Should().Be(TimeSpan.FromMinutes(660).TotalMilliseconds);
    }

    [Fact]
    public void Resolve_WithNoServerTimeAndAProfileZoneThatDoesNotResolve_GivesNoOffset()
    {
        CareLinkPumpOffset.Resolve("2024-01-15T14:30:00", 0, new TenantZone(null, "Not/AZone")).Should().BeNull();
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(-1L, false)]
    [InlineData(1L, true)]
    public void HasServerTime_IsTrueOnlyForAPositiveTime(long serverTimeMs, bool expected)
    {
        CareLinkPumpOffset.HasServerTime(serverTimeMs).Should().Be(expected);
    }

    [Fact]
    public void Resolve_WithNoServerTimeAndAnUnreadablePumpTime_GivesNoOffset()
    {
        CareLinkPumpOffset.Resolve("not a time", 0, Timeline("Australia/Sydney")).Should().BeNull();
    }

    [Theory]
    [InlineData(null, "2024-01-15T13:30:00Z", 660)]
    [InlineData("not a time", "2024-07-15T13:30:00Z", 600)]
    public void Resolve_WithAnUnreadablePumpTime_ReadsTheTenantZoneAtTheServerTime(
        string? pumpTime, string serverTime, int expectedOffsetMinutes)
    {
        var serverTimeMs = DateTimeOffset.Parse(serverTime, CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
        foreach (var zone in new[] { Timeline("Australia/Sydney"), new TenantZone(new TimezoneTimeline([]), "Australia/Sydney") })
        {
            var offset = CareLinkPumpOffset.Resolve(pumpTime, serverTimeMs, zone)!;

            offset.Source.Should().Be(CareLinkPumpOffsetSource.TenantZone);
            offset.Ms.Should().Be(TimeSpan.FromMinutes(expectedOffsetMinutes).TotalMilliseconds);
            offset.ResidualMinutes.Should().BeNull();
        }
    }

    /// <summary>The server time is an instant: a zone the tenant moved to is in effect from when clocks there showed it.</summary>
    [Theory]
    [InlineData("2024-01-15T13:29:00Z", 0)]
    [InlineData("2024-01-15T13:31:00Z", 660)]
    public void Resolve_WithAnUnreadablePumpTime_ReadsTheZoneHistoryByInstant(string serverTime, int expectedOffsetMinutes)
    {
        var zone = new TenantZone(new TimezoneTimeline([
            new TimezoneTimelineEntry { EffectiveFrom = DateTime.MinValue, Timezone = "Europe/London" },
            new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2024, 1, 15, 13, 30, 0), Timezone = "Australia/Sydney" },
        ]), null);
        var serverTimeMs = DateTimeOffset.Parse(serverTime, CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();

        CareLinkPumpOffset.Resolve(null, serverTimeMs, zone)!.Ms
            .Should().Be(TimeSpan.FromMinutes(expectedOffsetMinutes).TotalMilliseconds);
    }

    [Fact]
    public void Resolve_WithAnUnreadablePumpTimeAndNoTenantZone_GivesNoOffset()
    {
        CareLinkPumpOffset.Resolve("not a time", ServerTimeMs, null).Should().BeNull();
        CareLinkPumpOffset.Resolve("not a time", ServerTimeMs, new TenantZone(new TimezoneTimeline([]), null)).Should().BeNull();
    }

    private static TenantZone Timeline(string zone) =>
        new(new TimezoneTimeline([new TimezoneTimelineEntry { EffectiveFrom = DateTime.MinValue, Timezone = zone }]), null);

    private static string ServerNowPlusOffset(long serverTimeMs, int offsetMinutes) =>
        DateTimeOffset.FromUnixTimeMilliseconds(serverTimeMs)
            .AddMinutes(offsetMinutes)
            .ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
}
