using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Timezones;
using Xunit;

namespace Nocturne.Connectors.MyFitnessPal.Tests.Services;

/// <summary>A sync reads the diary's local times in the tenant's zone. Every entry is eaten at 12:00 local time.</summary>
public class MyFitnessPalTenantZoneTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 20, 10, 0, 0, TimeSpan.Zero);

    private readonly Mock<ITherapySettingsResolver> _profile = new();

    private MyFitnessPalClockTests.Fixture Fixture(
        IReadOnlyList<(string Id, string Date)> diary,
        ITimezoneTimelineService? timeline = null,
        HttpMessageHandler? source = null) =>
        new(new FakeTimeProvider(Now), diary, source: source, therapySettings: _profile.Object, timezoneTimeline: timeline);

    private void ProfileZoneIs(string? zone) =>
        _profile.Setup(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(zone);

    private static Task<SyncResult> SyncAsync(
        MyFitnessPalClockTests.Fixture fixture, DateTime? from = null, DateTime? to = null) =>
        fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food], From = from, To = to }, fixture.Config, CancellationToken.None);

    private static ConnectorTimeZone? Recorded(MyFitnessPalClockTests.Fixture fixture) =>
        fixture.State.Vendor[ConnectorTimeZone.VendorStateKey].Deserialize<ConnectorTimeZone>();

    private static DateTimeOffset Utc(string at) =>
        DateTimeOffset.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    [Fact]
    public async Task An_entry_is_stored_at_the_tenants_local_time_on_both_sides_of_a_clock_change()
    {
        ProfileZoneIs("Australia/Sydney");
        var fixture = Fixture([("winter", "2026-07-10"), ("summer", "2026-03-10")]);

        await SyncAsync(fixture, from: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        fixture.Imported.ToDictionary(e => e.ExternalEntryId, e => e.ConsumedAt).Should().BeEquivalentTo(
            new Dictionary<string, DateTimeOffset>
            {
                ["winter"] = Utc("2026-07-10T02:00"),
                ["summer"] = Utc("2026-03-10T01:00"),
            });
        Recorded(fixture).Should().BeEquivalentTo(
            new ConnectorTimeZone { Id = "Australia/Sydney", Source = ConnectorTimeZoneSource.TenantZone });
    }

    [Fact]
    public async Task The_zone_history_wins_over_the_profile_zone()
    {
        ProfileZoneIs("Australia/Sydney");
        var timeline = new Mock<ITimezoneTimelineService>();
        timeline.Setup(t => t.GetResolverAsync(It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TimezoneTimeline(
                [new TimezoneTimelineEntry { EffectiveFrom = DateTime.MinValue, Timezone = "Europe/London" }]));
        var fixture = Fixture([("lunch", "2026-07-18")], timeline.Object);

        await SyncAsync(fixture);

        fixture.Imported.Should().ContainSingle().Which.ConsumedAt.Should().Be(Utc("2026-07-18T11:00"));
    }

    [Fact]
    public async Task An_offset_that_is_set_is_read_without_asking_for_the_tenants_zone()
    {
        ProfileZoneIs("Australia/Sydney");
        var fixture = Fixture([("lunch", "2026-07-18")]);
        fixture.Config.TimezoneOffset = 2;

        await SyncAsync(fixture);

        fixture.Imported.Should().ContainSingle().Which.ConsumedAt.Should().Be(Utc("2026-07-18T10:00"));
        _profile.Verify(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        Recorded(fixture).Should().BeEquivalentTo(
            new ConnectorTimeZone { Id = "UTC+02:00", Source = ConnectorTimeZoneSource.ConnectorOffset });
    }

    [Fact]
    public async Task A_zone_that_cannot_be_read_stores_nothing_and_the_next_run_stores_the_entry()
    {
        _profile.SetupSequence(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException())
            .ReturnsAsync("Australia/Sydney");
        var fixture = Fixture([("lunch", "2026-07-18")]);

        await fixture.Invoking(f => SyncAsync(f)).Should().ThrowAsync<TimeoutException>();

        fixture.Imported.Should().BeEmpty();
        fixture.State.Resume.Should().NotContainKey(MyFitnessPalConstants.FullWalkStamp);

        (await SyncAsync(fixture)).Success.Should().BeTrue();

        fixture.Imported.Should().ContainSingle().Which.ConsumedAt.Should().Be(Utc("2026-07-18T02:00"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Not/AZone")]
    public async Task With_no_zone_the_times_are_read_as_UTC_and_the_run_says_so_once(string? zone)
    {
        ProfileZoneIs(zone);
        var fixture = Fixture([("lunch", "2026-07-18"), ("dinner", "2026-07-17")]);

        (await SyncAsync(fixture)).Success.Should().BeTrue();

        fixture.Imported.Select(e => e.ConsumedAt).Should().BeEquivalentTo(
            [Utc("2026-07-18T12:00"), Utc("2026-07-17T12:00")]);
        fixture.Logger.Warnings.Should().ContainSingle(w => w.Contains("No time zone covers"));
        Recorded(fixture).Should().BeEquivalentTo(new ConnectorTimeZone { Id = "UTC", Source = ConnectorTimeZoneSource.Utc });
    }

    /// <summary>Each window lies inside one local day, which is not the UTC day it lies in.</summary>
    [Theory]
    [InlineData("America/Los_Angeles", "2026-07-18T03:00", "2026-07-18T06:00", "2026-07-17")]
    [InlineData("Australia/Sydney", "2026-07-18T15:00", "2026-07-18T18:00", "2026-07-19")]
    public async Task Meal_names_are_asked_for_the_local_days_of_the_window(
        string zone, string from, string to, string localDay)
    {
        ProfileZoneIs(zone);
        (string, string)[] diary = [("a", "2026-07-17"), ("b", "2026-07-18"), ("c", "2026-07-19")];
        var source = new MyFitnessPalClockTests.DiaryHandler(diary);

        await SyncAsync(Fixture(diary, source: source), Utc(from).UtcDateTime, Utc(to).UtcDateTime);

        source.NamedDays.Should().Equal(localDay);
    }
}
