using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Tests.Services.Wrapped;

public class WrappedOtherFactsTests
{
    private static readonly TimeZoneInfo Sydney = Zone("Australia/Sydney");
    private static readonly WrappedWindow Year = new(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31));

    private static TimeZoneInfo Zone(string id) =>
        TimeZoneHelper.TryGetTimeZoneInfoFromId(id, out var zone) ? zone : throw new InvalidOperationException(id);

    /// <summary>Local noon of <paramref name="day"/> in the window, in Unix ms.</summary>
    private static long Noon(int day, TimeZoneInfo zone) =>
        TimeZoneHelper.ConvertTimeToUtc(Year.DateOf(day).ToDateTime(new TimeOnly(12, 0)), zone).ToMills();

    [Theory]
    [InlineData(104_812, 104.8, WrappedLandmark.BigBen, 96)]
    [InlineData(330_000, 330, WrappedLandmark.EiffelTower, 330)]
    [InlineData(4_000, 4, WrappedLandmark.BasketballHoop, 3.05)]
    public void TheTowerReachesTheTallestLandmarkBelowIt(int readings, double metres, WrappedLandmark landmark, double landmarkMetres)
    {
        var tower = WrappedOtherFacts.Tower(readings);

        tower.Should().Be(new WrappedTowerPayload(readings, metres, landmark, landmarkMetres));
    }

    [Fact]
    public void AStackBelowEveryLandmarkHasNoTower() =>
        WrappedOtherFacts.Tower(3_000).Should().BeNull();

    [Fact]
    public void StepsWalkTheLongestRouteOfTheRegionTheyCover()
    {
        var steps = Enumerable.Range(0, 40).Select(d => new WrappedStepSample(Noon(d, Sydney), 20_000));

        var payload = WrappedOtherFacts.Steps(steps, Year, Sydney, region: null)!;

        payload.Total.Should().Be(800_000);
        payload.Km.Should().Be(600);
        payload.Route.Should().Be(WrappedRoute.SydneyToCanberra);
        payload.RouteKm.Should().Be(290);
        payload.Daily.Should().HaveCount(365);
        payload.Daily[0].Should().Be(20_000);
        payload.Daily[40].Should().BeNull();
    }

    [Fact]
    public void TheRegionFormatChoosesTheRoutesOverTheZone()
    {
        var steps = Enumerable.Range(0, 40).Select(d => new WrappedStepSample(Noon(d, Sydney), 20_000));

        WrappedOtherFacts.Steps(steps, Year, Sydney, region: "GB")!.Route.Should().Be(WrappedRoute.LondonToBrighton);
    }

    [Fact]
    public void FewerThanThirtyDaysOfStepsHaveNoSlide()
    {
        var steps = Enumerable.Range(0, 29).Select(d => new WrappedStepSample(Noon(d, Sydney), 50_000));

        WrappedOtherFacts.Steps(steps, Year, Sydney, null).Should().BeNull();
    }

    [Theory]
    [InlineData("en-AU", "AU")]
    [InlineData("en-GB", "GB")]
    [InlineData("fr", null)]
    [InlineData(null, null)]
    public void TheRegionIsTheCountryOfTheFormat(string? format, string? region) =>
        WrappedOtherFacts.RegionOfFormat(format).Should().Be(region);

    [Theory]
    [InlineData("Australia/Sydney", "AU")]
    [InlineData("Europe/London", "GB")]
    [InlineData("America/Chicago", "US")]
    [InlineData("Africa/Nairobi", null)]
    public void TheZoneGivesARegionWithoutAFormat(string zone, string? region) =>
        WrappedOtherFacts.RegionOf(zone).Should().Be(region);

    [Fact]
    public void ATripAwayShowsAsASecondZone()
    {
        var tokyo = Zone("Asia/Tokyo");
        TimezoneTimelineEntry[] timeline =
        [
            new() { EffectiveFrom = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc), Timezone = "Australia/Sydney" },
            new() { EffectiveFrom = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc), Timezone = "Asia/Tokyo" },
            new() { EffectiveFrom = new DateTime(2026, 1, 16, 0, 0, 0, DateTimeKind.Utc), Timezone = "Australia/Sydney" },
        ];

        var payload = WrappedOtherFacts.TimeZones(timeline, Year, Sydney)!;

        payload.Count.Should().Be(2);
        payload.Home.Should().Be("Australia/Sydney");
        payload.Trips.Should().Equal(new WrappedTrip("Asia/Tokyo", 9, 14));
        payload.Zones.Select(z => z.Zone).Should().Equal("Asia/Tokyo", "Australia/Sydney");
        payload.Zones[0].OffsetMinutes.Should().Be((int)tokyo.BaseUtcOffset.TotalMinutes);
    }

    [Theory]
    [InlineData("Australia/NSW")]
    [InlineData("Etc/GMT-11")]
    public void AZoneThatKeepsHomesOffsetIsNoTrip(string alias)
    {
        TimezoneTimelineEntry[] timeline =
        [
            new() { EffectiveFrom = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc), Timezone = "Australia/Sydney" },
            new() { EffectiveFrom = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc), Timezone = alias },
            new() { EffectiveFrom = new DateTime(2026, 1, 16, 0, 0, 0, DateTimeKind.Utc), Timezone = "Australia/Sydney" },
        ];

        WrappedOtherFacts.TimeZones(timeline, Year, Sydney).Should().BeNull();
    }

    [Fact]
    public void OneZoneAllYearHasNoSlide()
    {
        TimezoneTimelineEntry[] timeline =
            [new() { EffectiveFrom = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc), Timezone = "Australia/Sydney" }];

        WrappedOtherFacts.TimeZones(timeline, Year, Sydney).Should().BeNull();
        WrappedOtherFacts.TimeZones([], Year, Sydney).Should().BeNull();
    }

    [Fact]
    public void HeartbeatsAddUpTheMinutesAndShareThemOverTheReadings()
    {
        var tally = new WrappedOtherFacts.HeartbeatTally(Year, Sydney);
        foreach (var day in Enumerable.Range(0, 30))
            tally.Add(new WrappedHeartMinute(Noon(day, Sydney), 60));
        tally.Add(new WrappedHeartMinute(Noon(0, Sydney), 0));

        tally.Days.Should().Be(30);
        tally.Beats.Should().Be(1_800);
        tally.Hours.Should().HaveCount(30);
        WrappedOtherFacts.Heartbeats(36_000_000, 30, 100_000).Should().Be(new WrappedHeartbeatsPayload(36_000_000, 360));
        WrappedOtherFacts.Heartbeats(36_000_000, 29, 100_000).Should().BeNull();
    }

    [Fact]
    public void HeartbeatsAreSharedOverTheReadingsOfTheHoursWithAHeartRate()
    {
        var tally = new WrappedOtherFacts.HeartbeatTally(Year, Sydney);
        tally.Add(new WrappedHeartMinute(Noon(0, Sydney), 60));
        var readings = Enumerable.Range(0, 48).Select(i => Noon(0, Sydney) - 12 * 3_600_000L + i * 1_800_000L).ToList();

        var inHours = WrappedOtherFacts.ReadingsInHours(readings, tally.Hours, Noon(0, Sydney) - Day, Noon(1, Sydney));

        inHours.Should().Be(2, "two of the half-hourly readings fall in the hour of the one minute average");
    }

    private const long Day = 86_400_000;

    [Fact]
    public void CompressionCountsTheWindowsDetectionsThePersonKept()
    {
        var from = Noon(0, Sydney);
        var to = Noon(100, Sydney);
        CompressionLowSuggestion[] suggestions =
        [
            new() { StartMills = from + 1, Status = CompressionLowStatus.Pending },
            new() { StartMills = from + 2, Status = CompressionLowStatus.Accepted },
            new() { StartMills = from + 3, Status = CompressionLowStatus.Dismissed },
            new() { StartMills = to + 1, Status = CompressionLowStatus.Accepted },
        ];

        WrappedOtherFacts.Compression(suggestions, from, to).Should().Be(new WrappedCountPayload(2));
        WrappedOtherFacts.Compression([], from, to).Should().BeNull();
    }

    private static SleepSession Sleep(int day, int startHour, int startMinute, int hours) =>
        new()
        {
            StartTime = TimeZoneHelper.ConvertTimeToUtc(Year.DateOf(day).ToDateTime(new TimeOnly(startHour, startMinute)), Sydney),
            EndTime = TimeZoneHelper.ConvertTimeToUtc(Year.DateOf(day).ToDateTime(new TimeOnly(startHour, startMinute)).AddHours(hours), Sydney),
            Type = SleepSessionType.Overnight,
        };

    [Fact]
    public void TheSleepWindowIsTheMedianBedtimeAndWake()
    {
        var sessions = Enumerable.Range(0, 14).Select(d => Sleep(d, 23, 0, 8));

        WrappedOtherFacts.SleepWindow(sessions, Sydney).Should().Be(new WrappedSleepWindow(23 * 60, 7 * 60));
    }

    [Fact]
    public void ABedtimeAfterMidnightCountsAsLaterNotEarlier()
    {
        var sessions = Enumerable.Range(0, 5).Select(d => Sleep(d, 23, 30, 7))
            .Concat(Enumerable.Range(5, 10).Select(d => Sleep(d, 0, 30, 7)));

        WrappedOtherFacts.SleepWindow(sessions, Sydney)!.AsleepFromMinute.Should().Be(30);
    }

    [Fact]
    public void FewerThanFourteenSleepsHaveNoWindow() =>
        WrappedOtherFacts.SleepWindow(Enumerable.Range(0, 13).Select(d => Sleep(d, 23, 0, 8)), Sydney).Should().BeNull();

    private static TenantMemberRecord Member(
        string? name, string role = "caregiver", string? label = null, bool system = false, int joinedDay = 1) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), name, name?.ToLowerInvariant(), true, system, false, Nocturne.Core.Models.Authorization.SubjectKind.Local, null, false, true,
            [new TenantMemberRoleRecord(Guid.NewGuid(), role, role, [])], null, label, null, false, null, null, null,
            new DateTime(2026, 1, joinedDay, 0, 0, 0, DateTimeKind.Utc), []);

    [Fact]
    public void TheCrewIsEveryoneButTheOwnersAndTheSystem()
    {
        TenantMemberRecord[] members =
        [
            Member("Rhys", RoleSeeds.Owner),
            Member("Sam", joinedDay: 3),
            Member("Alex", label: "Mum", joinedDay: 2),
            Member("Bot", system: true),
        ];

        var crew = WrappedOtherFacts.Crew(members, acknowledgements: null)!;

        crew.People.Select(p => p.Name).Should().Equal("Mum", "Sam");
        crew.Total.Should().Be(2);
        crew.Alerts.Should().Be(0);
        crew.Hero.Should().BeNull();
    }

    [Fact]
    public void TheHeroAcknowledgedTheMostAlerts()
    {
        TenantMemberRecord[] members = [Member("Rhys", RoleSeeds.Owner), Member("Sam"), Member("Alex")];
        var at = new DateTime(2026, 3, 1, 2, 0, 0, DateTimeKind.Utc);
        WrappedAcknowledgement[] acks =
        [
            new(at, at.AddSeconds(30), "Sam"),
            new(at, at.AddSeconds(50), "sam"),
            new(at, at.AddSeconds(70), "Sam"),
            new(at, at.AddSeconds(10), "Alex"),
            new(at, at.AddSeconds(10), "Rhys"),
        ];

        var crew = WrappedOtherFacts.Crew(members, acks)!;

        crew.Alerts.Should().Be(5);
        crew.Hero.Should().Be(new WrappedAlertHero("Sam", 3, 50));
    }

    [Fact]
    public void TheCrewNamesEightAndCountsEveryone()
    {
        var members = Enumerable.Range(1, 12).Select(i => Member($"Person {i}", joinedDay: i)).ToList();

        var crew = WrappedOtherFacts.Crew(members, null)!;

        crew.People.Should().HaveCount(WrappedOtherFacts.MaxCrew);
        crew.People[0].Name.Should().Be("Person 1");
        crew.Total.Should().Be(12);
    }

    [Fact]
    public void AnOwnerAloneHasNoCrew() =>
        WrappedOtherFacts.Crew([Member("Rhys", RoleSeeds.Owner)], null).Should().BeNull();

    [Fact]
    public void TheLineupPutsTheCgmFirstAndLeavesOutDemoDataAndRawDeviceNames()
    {
        WrappedOtherFacts.SourceSeen[] sources =
        [
            new("Trio", "aid-system", SourceDataTypes.DeviceStatus, 50_000),
            new("Omnipod", "pump", SourceDataTypes.Boluses, 2_000),
            new("Dexcom", "cgm", SourceDataTypes.Glucose, 100_000),
            new("Mums Iphone", "unknown", SourceDataTypes.Glucose, 9_000),
            new("Demo Data", "demo", SourceDataTypes.Steps, 1_000_000),
            new("dexcom", "cgm", SourceDataTypes.Glucose, 5),
            new("Nightscout", "uploader", SourceDataTypes.Notes, 300),
        ];

        var lineup = WrappedOtherFacts.Lineup(sources, new DateOnly(2024, 2, 4))!;

        lineup.Devices.Should().Equal(
            new WrappedDevice("Dexcom", WrappedDeviceKind.Cgm),
            new WrappedDevice("Omnipod", WrappedDeviceKind.Pump),
            new WrappedDevice("Trio", WrappedDeviceKind.AidApp),
            new WrappedDevice("Nightscout", WrappedDeviceKind.Other));
        lineup.Since.Should().Be(new DateOnly(2024, 2, 4));
    }

    [Fact]
    public void TheLineupNamesTheYearsSetupNotTheOlderOne()
    {
        WrappedOtherFacts.SourceSeen[] sources =
        [
            new("xDrip+", "cgm", SourceDataTypes.Glucose, 0),
            new("Juggluco", "cgm", SourceDataTypes.Glucose, 80_000),
            new("Libre", "cgm", SourceDataTypes.Glucose, 20_000),
        ];

        WrappedOtherFacts.Lineup(sources, null)!.Devices.Select(d => d.Name).Should().Equal("Juggluco", "Libre");
    }

    [Theory]
    [InlineData(4_999, false)]
    [InlineData(5_000, true)]
    [InlineData(5_001, true)]
    public void ASourceIsInTheLineupFromFivePercentOfItsKindOfRecord(long backupReadings, bool shown)
    {
        WrappedOtherFacts.SourceSeen[] sources =
        [
            new("Dexcom", "cgm", SourceDataTypes.Glucose, 100_000 - backupReadings),
            new("Libre", "cgm", SourceDataTypes.Glucose, backupReadings),
        ];

        var names = WrappedOtherFacts.Lineup(sources, null)!.Devices.Select(d => d.Name);

        if (shown)
            names.Should().Equal("Dexcom", "Libre");
        else
            names.Should().Equal("Dexcom");
    }

    [Fact]
    public void ASourceIsMeasuredAgainstTheKindOfRecordItSentMost()
    {
        WrappedOtherFacts.SourceSeen[] sources =
        [
            new("Dexcom", "cgm", SourceDataTypes.Glucose, 100_000),
            new("Omnipod", "pump", SourceDataTypes.Glucose, 10),
            new("Omnipod", "pump", SourceDataTypes.TempBasals, 2_000),
            new("Trio", "aid-system", SourceDataTypes.TempBasals, 20_000),
            new("Trio", "aid-system", SourceDataTypes.DeviceStatus, 100_000),
            new("Medtronic", "pump", SourceDataTypes.Glucose, 4_000),
            new("Medtronic", "pump", SourceDataTypes.DeviceStatus, 4_000),
        ];

        WrappedOtherFacts.Lineup(sources, null)!.Devices.Select(d => d.Name).Should().Equal(
            ["Dexcom", "Omnipod", "Trio"],
            "a pump needs its share of its main kind of record, not of all records; the pump far under 5% of every kind is left out");
    }

    [Fact]
    public void AFewRecordsOfARareKindDoNotPutASourceInTheLineup()
    {
        WrappedOtherFacts.SourceSeen[] sources =
        [
            new("Dexcom", "cgm", SourceDataTypes.Glucose, 104_712),
            new("Dexcom", "cgm", SourceDataTypes.BGChecks, 11),
            new("xDrip+", "cgm", SourceDataTypes.Glucose, 288),
            new("xDrip+", "cgm", SourceDataTypes.BGChecks, 1),
        ];

        WrappedOtherFacts.Lineup(sources, null)!.Devices.Select(d => d.Name).Should().Equal(
            ["Dexcom"],
            "the phone that filled a day's gap sent 0.3% of the readings, whatever share of the year's BG checks it holds");
    }

    [Fact]
    public void RecordsOfSourcesTheLineupDoesNotShowStillCountTowardsTheKindsTotal()
    {
        WrappedOtherFacts.SourceSeen[] sources =
        [
            new("Nightscout", "connector", SourceDataTypes.Glucose, 60_000, Relay: true),
            new("Mums Iphone", "unknown", SourceDataTypes.Glucose, 30_000),
            new("Demo Data", "demo", SourceDataTypes.Glucose, 6_000),
            new("Libre", "cgm", SourceDataTypes.Glucose, 4_000),
        ];

        WrappedOtherFacts.Lineup(sources, new DateOnly(2024, 2, 4))!.Devices.Should().BeEmpty(
            "the Libre sent 4% of the window's readings, whoever sent the rest");
    }

    [Fact]
    public void ACreditMovesItsCountFromTheRelayToTheDeviceSoAReadingIsCountedOnce()
    {
        WriterBucket[] buckets =
        [
            new(SourceDataTypes.Glucose, null, "glooko-connector", null, 1_000, 10, default, default),
            new(SourceDataTypes.Glucose, null, "dexcom-connector", null, 20, 0, default, default),
        ];
        DuplicateCredit[] credits = [new(SourceDataTypes.Glucose, "glooko-connector", null, "dexcom-connector", null, 900, 5)];

        var moved = WrappedOtherFacts.WithCredits(buckets, credits).ToList();

        long Held(string dataSource) => moved.Where(b => b.DataSource == dataSource).Sum(b => b.Count - b.CountLast24Hours);
        Held("glooko-connector").Should().Be(1_000 - 10 - (900 - 5));
        Held("dexcom-connector").Should().Be(20 + 900 - 5);
        moved.Sum(b => b.Count).Should().Be(buckets.Sum(b => b.Count), "the credit adds what it takes off");
    }

    [Fact]
    public void ADeviceWhoseReadingsAreAllCopiesOfRelayReadingsIsInTheLineupOnceCredited()
    {
        WriterBucket[] buckets =
        [
            new(SourceDataTypes.Glucose, null, "glooko-connector", null, 10_000, 0, default, default),
            new(SourceDataTypes.Glucose, null, "dexcom-connector", null, 100, 0, default, default),
        ];
        DuplicateCredit[] credits = [new(SourceDataTypes.Glucose, "glooko-connector", null, "dexcom-connector", null, 9_900, 0)];

        static IEnumerable<WrappedOtherFacts.SourceSeen> Seen(IEnumerable<WriterBucket> counted) =>
            counted.GroupBy(b => b.DataSource).Select(g => g.Key == "glooko-connector"
                ? new WrappedOtherFacts.SourceSeen("Glooko", "connector", SourceDataTypes.Glucose, g.Sum(b => b.Count), Relay: true)
                : new WrappedOtherFacts.SourceSeen("Dexcom", "cgm", SourceDataTypes.Glucose, g.Sum(b => b.Count)));

        WrappedOtherFacts.Lineup(Seen(buckets), null).Should().BeNull("a hundredth of the readings is under the floor");
        WrappedOtherFacts.Lineup(Seen(WrappedOtherFacts.WithCredits(buckets, credits)), null)!
            .Devices.Select(d => d.Name).Should().Equal("Dexcom");
    }

    [Fact]
    public void StreamsOfOneNameAreMergedBeforeTheirShareIsTaken()
    {
        WrappedOtherFacts.SourceSeen[] sources =
        [
            new("Dexcom", "cgm", SourceDataTypes.Glucose, 94_000),
            new("Libre", "cgm", SourceDataTypes.Glucose, 3_000),
            new("libre", "cgm", SourceDataTypes.Glucose, 3_000),
        ];

        WrappedOtherFacts.Lineup(sources, null)!.Devices.Select(d => d.Name).Should().Equal("Dexcom", "Libre");
    }

    [Fact]
    public void NoSourceAndNoFirstReadingHaveNoLineup() =>
        WrappedOtherFacts.Lineup([], null).Should().BeNull();
}
