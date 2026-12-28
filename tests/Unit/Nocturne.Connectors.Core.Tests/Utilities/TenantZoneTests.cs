using FluentAssertions;
using Moq;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Timezones;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Utilities;

public class TenantZoneTests
{
    private static readonly DateTime JulyWall = new(2026, 7, 15, 14, 30, 0, DateTimeKind.Unspecified);

    private static TimezoneTimeline Timeline(string zone) =>
        new([new TimezoneTimelineEntry { EffectiveFrom = DateTime.MinValue, Timezone = zone }]);

    [Fact]
    public void Resolve_ReadsAWallClockInTheTimelineEntryThatCoversIt()
    {
        var instant = new TenantZone(Timeline("Australia/Sydney"), null).Resolve(JulyWall)!.Value;

        instant.Utc.Should().Be(new DateTime(2026, 7, 15, 4, 30, 0, DateTimeKind.Utc));
        instant.OffsetMinutes.Should().Be(600);
    }

    [Fact]
    public void Resolve_PrefersTheTimelineOverTheProfileZone()
    {
        new TenantZone(Timeline("Australia/Sydney"), "Asia/Kolkata").Resolve(JulyWall)!.Value
            .OffsetMinutes.Should().Be(600);
    }

    [Fact]
    public void Resolve_ReadsAProfileZoneWithBlanksAroundItsId() =>
        new TenantZone(null, " Asia/Kolkata ").Resolve(JulyWall)!.Value.OffsetMinutes.Should().Be(330);

    [Fact]
    public void Resolve_ReadsTheProfileZoneWhereNoTimelineEntryCoversTheTime()
    {
        var entryFromAugust = new TimezoneTimeline(
            [new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2026, 8, 1), Timezone = "Australia/Sydney" }]);

        new TenantZone(entryFromAugust, "Asia/Kolkata").Resolve(JulyWall)!.Value
            .OffsetMinutes.Should().Be(330);
        new TenantZone(new TimezoneTimeline([]), "Asia/Kolkata").Resolve(JulyWall)!.Value
            .OffsetMinutes.Should().Be(330);
    }

    [Fact]
    public void ZoneAt_IsTheZoneOfTheTimelineEntryThatCoversTheTime_ElseTheProfileZone()
    {
        var kolkata = TimeZoneHelper.GetTimeZoneInfoFromId("Asia/Kolkata");
        var entryFromAugust = new TimezoneTimeline(
            [new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2026, 8, 1), Timezone = "Australia/Sydney" }]);

        TenantZone.ZoneAt(entryFromAugust, kolkata, JulyWall).Should().BeSameAs(kolkata);
        TenantZone.ZoneAt(entryFromAugust, kolkata, JulyWall.AddMonths(1))!.BaseUtcOffset.Should().Be(TimeSpan.FromHours(10));
        TenantZone.ZoneAt(null, null, JulyWall).Should().BeNull();
    }

    [Fact]
    public void Resolve_ReadsAWallClockAsUtcWhereTheEntryCoveringItNamesNoZone()
    {
        var kolkata = TimeZoneHelper.GetTimeZoneInfoFromId("Asia/Kolkata");

        TenantZone.ZoneAt(Timeline("Not/AZone"), kolkata, JulyWall).Should().BeSameAs(TimeZoneInfo.Utc);
        new TenantZone(Timeline("Not/AZone"), "Asia/Kolkata").Resolve(JulyWall)!.Value
            .Should().Be(new TimelineInstant(DateTime.SpecifyKind(JulyWall, DateTimeKind.Utc), 0));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Not/AZone")]
    public void Resolve_GivesNothingWhenNeitherTheTimelineNorTheProfileZoneCoversTheTime(string? zoneId)
    {
        new TenantZone(new TimezoneTimeline([]), zoneId).Resolve(JulyWall).Should().BeNull();
        new TenantZone(null, zoneId).Resolve(JulyWall).Should().BeNull();
    }

    [Fact]
    public void InUseAt_NamesTheZoneAndWhetherTheTimelineTheProfileOrNeitherGaveIt()
    {
        new TenantZone(Timeline("Australia/Sydney"), "Asia/Kolkata").InUseAt(JulyWall).Should().BeEquivalentTo(
            new ConnectorTimeZone { Id = "Australia/Sydney", Source = ConnectorTimeZoneSource.TenantTimeline });
        new TenantZone(new TimezoneTimeline([]), "Asia/Kolkata").InUseAt(JulyWall).Should().BeEquivalentTo(
            new ConnectorTimeZone { Id = "Asia/Kolkata", Source = ConnectorTimeZoneSource.TenantZone });
        new TenantZone(null, null).InUseAt(JulyWall).Should().BeEquivalentTo(
            new ConnectorTimeZone { Id = "UTC", Source = ConnectorTimeZoneSource.Utc });
    }

    [Fact]
    public void LeavesTimesUncovered_UnlessTheProfileNamesAZoneOrTheTimelineCoversAllHistory()
    {
        var fromAugust = new TimezoneTimeline(
            [new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2026, 8, 1), Timezone = "Australia/Sydney" }]);

        new TenantZone(null, null).LeavesTimesUncovered.Should().BeTrue();
        new TenantZone(fromAugust, "Not/AZone").LeavesTimesUncovered.Should().BeTrue();
        new TenantZone(fromAugust, "Asia/Kolkata").LeavesTimesUncovered.Should().BeFalse();
        new TenantZone(Timeline("Australia/Sydney"), null).LeavesTimesUncovered.Should().BeFalse();
    }

    [Fact]
    public async Task ReadAsync_TakesTheTimelineAndTheProfileZoneFromTheirServices()
    {
        var timeline = Timeline("Australia/Sydney");
        var timelineService = new Mock<ITimezoneTimelineService>();
        timelineService
            .Setup(t => t.GetResolverAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(timeline);
        var therapySettings = new Mock<ITherapySettingsResolver>();
        therapySettings
            .Setup(t => t.GetTimezoneAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync("Asia/Kolkata");

        var zone = await TenantZone.ReadAsync(timelineService.Object, therapySettings.Object, CancellationToken.None);

        zone.Timeline.Should().BeSameAs(timeline);
        zone.ZoneId.Should().Be("Asia/Kolkata");
    }

    [Fact]
    public async Task ReadAsync_WithNoServices_ReadsNothing()
    {
        var zone = await TenantZone.ReadAsync(null, null, CancellationToken.None);

        zone.Timeline.Should().BeNull();
        zone.ZoneId.Should().BeNull();
    }

    [Theory]
    [InlineData(-3.5, -210)]
    [InlineData(5.51, 331)]
    public void FixedOffset_IsTheHoursInWholeMinutes(double hours, int minutes) =>
        TenantZone.FixedOffset(hours).Should().Be(TimeSpan.FromMinutes(minutes));
}
