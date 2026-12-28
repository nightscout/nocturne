using FluentAssertions;
using Nocturne.Core.Models.Timezones;
using Xunit;

namespace Nocturne.Core.Models.Tests.Timezones;

[Trait("Category", "Unit")]
public class TimezoneTimelineTests
{
    private static TimezoneTimelineEntry Entry(string zone, DateTime effectiveFromLocal) =>
        new() { Id = Guid.NewGuid(), Timezone = zone, EffectiveFrom = DateTime.SpecifyKind(effectiveFromLocal, DateTimeKind.Unspecified) };

    private static TimezoneTimelineEntry Origin(string zone) => Entry(zone, DateTime.MinValue);

    private static DateTime FakeUtc(int y, int mo, int d, int h, int mi = 0) =>
        new(y, mo, d, h, mi, 0, DateTimeKind.Utc);

    private static DateTime Utc(int y, int mo, int d, int h, int mi = 0) =>
        new(y, mo, d, h, mi, 0, DateTimeKind.Utc);

    // ── Daylight saving handled per-date (the core fix) ──────────────────────

    [Fact]
    public void Sydney_SameWallClock_ConvertsWithDstOffsetForTheDate()
    {
        var timeline = new TimezoneTimeline([Origin("Australia/Sydney")]);

        // Jan = AEDT (UTC+11); Jun = AEST (UTC+10). One static offset cannot do both.
        timeline.ToUtc(FakeUtc(2026, 1, 10, 0, 0)).Should().Be(Utc(2026, 1, 9, 13, 0));
        timeline.ToUtc(FakeUtc(2026, 6, 6, 0, 0)).Should().Be(Utc(2026, 6, 5, 14, 0));
    }

    [Fact]
    public void Toronto_AcrossSpringForward_UsesEstThenEdt()
    {
        var timeline = new TimezoneTimeline([Origin("America/Toronto")]);

        // The user's original report: 7am Mar 5 (EST -5) and 7am Mar 9 (EDT -4).
        timeline.ToUtc(FakeUtc(2026, 3, 5, 7, 0)).Should().Be(Utc(2026, 3, 5, 12, 0));
        timeline.ToUtc(FakeUtc(2026, 3, 9, 7, 0)).Should().Be(Utc(2026, 3, 9, 11, 0));
    }

    [Fact]
    public void ResultIsAlwaysUtcKind()
    {
        var timeline = new TimezoneTimeline([Origin("America/Toronto")]);
        timeline.ToUtc(FakeUtc(2026, 3, 9, 7, 0)).Kind.Should().Be(DateTimeKind.Utc);
    }

    [Theory]
    [InlineData("America/New_York", 1, 0, 6, 0)]
    [InlineData("America/New_York", 1, 59, 6, 59)]
    [InlineData("America/New_York", 0, 59, null, null)]
    [InlineData("America/New_York", 2, 0, null, null)]
    [InlineData("UTC", 1, 0, null, null)]
    public void SecondShowing_IsTheLaterInstantOfATimeTheClocksShowedTwice(string zone, int hour, int minute, int? utcHour, int? utcMinute)
    {
        var second = new TimezoneTimeline([Origin(zone)]).SecondShowing(FakeUtc(2026, 11, 1, hour, minute));

        second.Should().Be(utcHour is { } h ? Utc(2026, 11, 1, h, utcMinute!.Value) : null);
        (second?.Kind ?? DateTimeKind.Utc).Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public void SecondShowing_IsReadInTheZoneOfItsTime()
    {
        var timeline = new TimezoneTimeline([Origin("America/New_York"), Entry("America/Chicago", new DateTime(2026, 10, 1))]);

        timeline.SecondShowing(FakeUtc(2026, 11, 1, 1)).Should().Be(Utc(2026, 11, 1, 7));
        timeline.SecondShowing(FakeUtc(2025, 11, 2, 1)).Should().Be(Utc(2025, 11, 2, 6));
    }

    [Fact]
    public void SecondShowing_IsNothingWithoutAZoneOrOnADeviceClock()
    {
        new TimezoneTimeline([], -4).SecondShowing(FakeUtc(2026, 11, 1, 1)).Should().BeNull();
        var onADeviceClock = new TimezoneTimeline(
            [Origin("America/New_York")],
            deviceClockSegments: [new DeviceClockSegment { FromUtc = Utc(2026, 10, 1, 0), ToUtc = Utc(2026, 12, 1, 0), OffsetMinutes = -240 }]);
        onADeviceClock.SecondShowing(FakeUtc(2026, 11, 1, 1)).Should().BeNull();
        onADeviceClock.SecondShowingInZone(FakeUtc(2026, 11, 1, 1)).Should().Be(Utc(2026, 11, 1, 6));
        new TimezoneTimeline([], -4).SecondShowingInZone(FakeUtc(2026, 11, 1, 1)).Should().BeNull();
    }

    // ── Travel (the Spain trip) ──────────────────────────────────────────────

    [Fact]
    public void SpainTrip_ReadingsInTripWindowUseTravelZone_OutsideUseHome()
    {
        // Home Sydney; trip to Madrid Mar 7-15 (CET UTC+1 in March); back to Sydney on return.
        var timeline = new TimezoneTimeline(
        [
            Origin("Australia/Sydney"),
            Entry("Europe/Madrid", new DateTime(2026, 3, 7)),
            Entry("Australia/Sydney", new DateTime(2026, 3, 15)),
        ]);

        // Mid-trip reading: 08:00 Madrid CET -> 07:00Z
        timeline.ToUtc(FakeUtc(2026, 3, 10, 8, 0)).Should().Be(Utc(2026, 3, 10, 7, 0));
        // Before the trip: 08:00 Sydney AEDT (+11) -> previous day 21:00Z
        timeline.ToUtc(FakeUtc(2026, 3, 5, 8, 0)).Should().Be(Utc(2026, 3, 4, 21, 0));
        // After return: 08:00 Sydney AEDT (+11) -> previous day 21:00Z
        timeline.ToUtc(FakeUtc(2026, 3, 20, 8, 0)).Should().Be(Utc(2026, 3, 19, 21, 0));
    }

    [Fact]
    public void Move_OpenEndedRelocation_AppliesFromTheMoveDateForward()
    {
        var timeline = new TimezoneTimeline(
        [
            Origin("Australia/Sydney"),
            Entry("America/Toronto", new DateTime(2026, 6, 1)),
        ]);

        // Before the move: Sydney AEST (+10)
        timeline.ToUtc(FakeUtc(2026, 5, 20, 12, 0)).Should().Be(Utc(2026, 5, 20, 2, 0));
        // After the move: Toronto EDT (-4)
        timeline.ToUtc(FakeUtc(2026, 6, 10, 12, 0)).Should().Be(Utc(2026, 6, 10, 16, 0));
    }

    [Fact]
    public void ZoneAt_PicksTheCoveringEntry()
    {
        var timeline = new TimezoneTimeline(
        [
            Origin("Australia/Sydney"),
            Entry("Europe/Madrid", new DateTime(2026, 3, 7)),
            Entry("Australia/Sydney", new DateTime(2026, 3, 15)),
        ]);

        timeline.ZoneAt(FakeUtc(2026, 3, 10, 8)).Should().Be("Europe/Madrid");
        timeline.ZoneAt(FakeUtc(2026, 3, 5, 8)).Should().Be("Australia/Sydney");
    }

    // ── DST edge hours never throw and never drop a reading ──────────────────

    [Fact]
    public void SpringForwardGap_NonExistentLocalTime_MapsToTheEndOfTheGap()
    {
        var timeline = new TimezoneTimeline([Origin("America/Toronto")]);

        // 02:30 on 2026-03-08 never existed (clocks jumped 02:00 -> 03:00). The first instant after the gap is 03:00 EDT (-4) = 07:00Z.
        var act = () => timeline.ToUtc(FakeUtc(2026, 3, 8, 2, 30));
        act.Should().NotThrow();
        timeline.ToUtc(FakeUtc(2026, 3, 8, 2, 30)).Should().Be(Utc(2026, 3, 8, 7, 0));
    }

    [Fact]
    public void FallBackAmbiguousHour_TakesTheFirstOccurrence()
    {
        var timeline = new TimezoneTimeline([Origin("America/Toronto")]);

        // 01:30 on 2026-11-01 occurs twice; first occurrence (EDT -4) = 05:30Z.
        var result = timeline.ToUtc(FakeUtc(2026, 11, 1, 1, 30));
        result.Kind.Should().Be(DateTimeKind.Utc);
        result.Should().Be(Utc(2026, 11, 1, 5, 30));
    }

    // ── Empty-timeline fallback (no regression for un-seeded tenants) ────────

    [Fact]
    public void EmptyTimeline_WithLegacyOffset_AppliesTheOffset()
    {
        var timeline = new TimezoneTimeline([], fallbackOffsetHours: -5);

        // Legacy behaviour: corrected = wall - offset = 07:00 - (-5) = 12:00Z.
        timeline.ToUtc(FakeUtc(2026, 3, 5, 7, 0)).Should().Be(Utc(2026, 3, 5, 12, 0));
    }

    [Fact]
    public void EmptyTimeline_NoOffset_TreatsValueAsUtc()
    {
        var timeline = new TimezoneTimeline([]);
        timeline.ToUtc(FakeUtc(2026, 3, 5, 7, 0)).Should().Be(Utc(2026, 3, 5, 7, 0));
    }

    [Fact]
    public void TimestampBeforeEarliestEntry_FallsBackNotThrows()
    {
        // Earliest entry starts 2026-06-01; a reading before it has no covering entry.
        var timeline = new TimezoneTimeline([Entry("America/Toronto", new DateTime(2026, 6, 1))], fallbackOffsetHours: 0);
        timeline.ToUtc(FakeUtc(2026, 1, 1, 7, 0)).Should().Be(Utc(2026, 1, 1, 7, 0));
    }

    // ── ToLocal (UTC → wearer wall-clock) ────────────────────────────────────

    [Fact]
    public void ToLocal_ConvertsUtcToZoneWallClock_WithDstForTheDate()
    {
        var timeline = new TimezoneTimeline([Origin("Australia/Sydney")]);

        // Jan = AEDT (UTC+11); Jun = AEST (UTC+10).
        timeline.ToLocal(Utc(2026, 1, 9, 13, 0)).Should().Be(new DateTime(2026, 1, 10, 0, 0, 0));
        timeline.ToLocal(Utc(2026, 6, 5, 14, 0)).Should().Be(new DateTime(2026, 6, 6, 0, 0, 0));
    }

    [Fact]
    public void ToLocal_EmptyTimeline_NoOffset_ReturnsUtcUnchanged()
    {
        var timeline = new TimezoneTimeline([]);
        timeline.ToLocal(Utc(2026, 3, 5, 7, 0)).Should().Be(Utc(2026, 3, 5, 7, 0));
    }

    [Fact]
    public void ToLocal_NoCoveringEntry_UsesFallbackOffset()
    {
        var timeline = new TimezoneTimeline([Entry("America/Toronto", new DateTime(2026, 6, 1))], fallbackOffsetHours: 10);
        timeline.ToLocal(Utc(2026, 1, 1, 21, 0)).Should().Be(new DateTime(2026, 1, 2, 7, 0, 0));
    }

    [Fact]
    public void AMoveWestOfUtc_StartsWhenTheClocksOfThePlaceLeftShowItsTime()
    {
        var timeline = new TimezoneTimeline(
        [
            Origin("America/New_York"),
            Entry("America/Los_Angeles", new DateTime(2026, 6, 10, 18, 0, 0)),
        ]);

        // 18:00 EDT is 22:00Z.
        timeline.OffsetMinutesAtUtc(Utc(2026, 6, 10, 21, 59)).Should().Be(-240);
        timeline.OffsetMinutesAtUtc(Utc(2026, 6, 10, 22, 0)).Should().Be(-420);
        timeline.ToLocal(Utc(2026, 6, 10, 21, 59)).Should().Be(new DateTime(2026, 6, 10, 17, 59, 0));
        timeline.ToLocal(Utc(2026, 6, 10, 22, 0)).Should().Be(new DateTime(2026, 6, 10, 15, 0, 0));
    }

    [Fact]
    public void AMoveEastOfUtc_StartsWhenTheClocksOfThePlaceLeftShowItsTime()
    {
        var timeline = new TimezoneTimeline(
        [
            Origin("Australia/Sydney"),
            Entry("Asia/Tokyo", new DateTime(2026, 6, 10, 18, 0, 0)),
        ]);

        // 18:00 AEST is 08:00Z.
        timeline.OffsetMinutesAtUtc(Utc(2026, 6, 10, 7, 59)).Should().Be(600);
        timeline.OffsetMinutesAtUtc(Utc(2026, 6, 10, 8, 0)).Should().Be(540);
        timeline.ToLocal(Utc(2026, 6, 10, 7, 59)).Should().Be(new DateTime(2026, 6, 10, 17, 59, 0));
        timeline.ToLocal(Utc(2026, 6, 10, 8, 0)).Should().Be(new DateTime(2026, 6, 10, 17, 0, 0));
    }

    [Fact]
    public void AMoveAtATimeThePlaceLeftSkips_StartsWhereItsClocksJumpPastIt()
    {
        var timeline = new TimezoneTimeline(
        [
            Origin("America/New_York"),
            Entry("America/Los_Angeles", new DateTime(2026, 3, 8, 2, 30, 0)),
        ]);

        // New York skips 02:00 to 03:00 EST; its clocks reach 02:30 at 03:00 EDT, 07:00Z.
        timeline.OffsetMinutesAtUtc(Utc(2026, 3, 8, 6, 59)).Should().Be(-300);
        timeline.OffsetMinutesAtUtc(Utc(2026, 3, 8, 7, 0)).Should().Be(-480);
    }

    [Fact]
    public void AMoveAtATimeThePlaceLeftShowsTwice_StartsAtItsFirstShowing()
    {
        var timeline = new TimezoneTimeline(
        [
            Origin("America/New_York"),
            Entry("America/Los_Angeles", new DateTime(2026, 11, 1, 1, 30, 0)),
        ]);

        // New York shows 01:30 at 05:30Z (EDT) and again at 06:30Z (EST).
        timeline.OffsetMinutesAtUtc(Utc(2026, 11, 1, 5, 29)).Should().Be(-240);
        timeline.OffsetMinutesAtUtc(Utc(2026, 11, 1, 5, 30)).Should().Be(-420);
    }

    [Fact]
    public void TheEarliestEntry_StartsAtItsTimeReadWithTheFallbackOffset()
    {
        var timeline = new TimezoneTimeline([Entry("America/Toronto", new DateTime(2026, 6, 1))], fallbackOffsetHours: 10);

        // 00:00 at UTC+10 is 14:00Z the day before.
        timeline.OffsetMinutesAtUtc(Utc(2026, 5, 31, 13, 59)).Should().Be(600);
        timeline.OffsetMinutesAtUtc(Utc(2026, 5, 31, 14, 0)).Should().Be(-240);
    }

    [Fact]
    public void TheEarliestEntry_StartsAtItsTimeReadInTheZoneGivenForBeforeIt()
    {
        var timeline = new TimezoneTimeline(
        [
            Entry("Asia/Tokyo", new DateTime(2026, 6, 10, 18, 0, 0)),
            Entry("America/New_York", new DateTime(2026, 6, 20, 12, 0, 0)),
        ]);
        var sydney = TimeZoneHelper.GetTimeZoneInfoFromId("Australia/Sydney");

        // 18:00 AEST is 08:00Z; 12:00 in Tokyo is 03:00Z.
        timeline.OffsetMinutesAtUtc(Utc(2026, 6, 10, 7, 59), sydney).Should().BeNull();
        timeline.OffsetMinutesAtUtc(Utc(2026, 6, 10, 8, 0), sydney).Should().Be(540);
        timeline.OffsetMinutesAtUtc(Utc(2026, 6, 20, 2, 59), sydney).Should().Be(540);
        timeline.OffsetMinutesAtUtc(Utc(2026, 6, 20, 3, 0), sydney).Should().Be(-240);
        timeline.OffsetMinutesAtUtc(Utc(2026, 6, 10, 17, 59), null).Should().BeNull();
        timeline.OffsetMinutesAtUtc(Utc(2026, 6, 10, 18, 0), null).Should().Be(540);
    }

    [Fact]
    public void AnEntryThatWouldStartBeforeTheFirstInstant_StartsAtIt()
    {
        var withFallback = new TimezoneTimeline([Entry("UTC", new DateTime(1, 1, 1, 5, 0, 0))], fallbackOffsetHours: 10);
        var afterSydney = new TimezoneTimeline([Origin("Australia/Sydney"), Entry("UTC", new DateTime(1, 1, 1, 5, 0, 0))]);

        var first = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        withFallback.OffsetMinutesAtUtc(first).Should().Be(0);
        afterSydney.OffsetMinutesAtUtc(first).Should().Be(0);
    }

    [Fact]
    public void AnEntryThatWouldStartAfterTheLastInstant_StartsAtIt()
    {
        var timeline = new TimezoneTimeline([Origin("America/New_York"), Entry("Asia/Tokyo", new DateTime(9999, 12, 31, 22, 0, 0))]);

        timeline.OffsetMinutesAtUtc(Utc(9999, 12, 31, 23, 0)).Should().Be(-300);
        timeline.OffsetMinutesAtUtc(DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)).Should().Be(540);
    }

    [Fact]
    public void Resolve_TwoHoursBeforeAMove_IsTheOffsetOfTheZoneTheTimeWasReadIn()
    {
        var timeline = new TimezoneTimeline(
        [
            Origin("America/New_York"),
            Entry("America/Los_Angeles", new DateTime(2026, 1, 15)),
        ]);
        var wall = FakeUtc(2026, 1, 14, 22);

        // Read at EST, so 03:00Z on the 15th.
        timeline.ToUtc(wall).Should().Be(Utc(2026, 1, 15, 3));
        timeline.Resolve(wall).OffsetMinutes.Should().Be(-300);
        timeline.Resolve(FakeUtc(2026, 1, 15, 2)).OffsetMinutes.Should().Be(-480);
    }

    [Theory]
    [InlineData(2026, 3, 8, 1, 59, -300)] // before the spring-forward: EST
    [InlineData(2026, 3, 8, 3, 0, -240)]  // after it: EDT
    [InlineData(2026, 11, 1, 1, 30, -240)] // occurs twice: the first occurrence, EDT
    [InlineData(2026, 11, 1, 2, 30, -300)] // after the fall-back: EST
    [InlineData(2026, 7, 1, 12, 0, -240)]
    public void Resolve_FollowsDaylightSavingForTheDate(
        int year, int month, int day, int hour, int minute, int expected)
    {
        var timeline = new TimezoneTimeline([Origin("America/New_York")]);

        timeline.Resolve(FakeUtc(year, month, day, hour, minute)).OffsetMinutes.Should().Be(expected);
    }

    [Fact]
    public void Resolve_SpringForwardGap_IsTheOffsetOfTheInstantToUtcReturns()
    {
        var timeline = new TimezoneTimeline([Origin("America/Toronto")]);
        var wall = FakeUtc(2026, 3, 8, 2, 30);

        timeline.ToUtc(wall).Should().Be(Utc(2026, 3, 8, 7));
        timeline.Resolve(wall).OffsetMinutes.Should().Be(-240);
    }

    [Theory]
    [InlineData(2026, 1, 14, 22)]
    [InlineData(2026, 1, 15, 2)]
    [InlineData(2026, 1, 10, 12)]
    [InlineData(2026, 3, 8, 1)]
    [InlineData(2026, 11, 1, 1)]
    [InlineData(2026, 11, 1, 5)]
    public void Resolve_AddedToTheUtcToUtcReturns_GivesTheWallClock(int year, int month, int day, int hour)
    {
        var timeline = new TimezoneTimeline(
        [
            Origin("America/New_York"),
            Entry("America/Los_Angeles", new DateTime(2026, 1, 15)),
            Entry("America/New_York", new DateTime(2026, 6, 1)),
        ]);
        var wall = FakeUtc(year, month, day, hour);

        var instant = timeline.Resolve(wall);

        instant.Utc.AddMinutes(instant.OffsetMinutes).Should().Be(wall);
    }

    [Fact]
    public void Resolve_NoCoveringEntry_UsesTheFallbackOffset()
    {
        var timeline = new TimezoneTimeline([Entry("America/Toronto", new DateTime(2026, 6, 1))], fallbackOffsetHours: 5.5);
        var wall = FakeUtc(2026, 1, 1, 7);

        timeline.Resolve(wall).OffsetMinutes.Should().Be(330);
        timeline.Resolve(wall).Utc.AddMinutes(330).Should().Be(wall);
    }

    [Fact]
    public void Resolve_NoCoveringEntryAndNoFallback_IsZero()
    {
        new TimezoneTimeline([Entry("America/Toronto", new DateTime(2026, 6, 1))])
            .Resolve(FakeUtc(2026, 1, 1, 7)).OffsetMinutes.Should().Be(0);
        new TimezoneTimeline([]).Resolve(FakeUtc(2026, 1, 1, 7)).OffsetMinutes.Should().Be(0);
    }
}
