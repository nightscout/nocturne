using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// Which zone a sync reads Glooko's wall-clock times in, and how it publishes the CGM readings a
/// zone read for the first time may move. Readings are named by their wall-clock time.
/// </summary>
public class GlookoTenantZoneTests
{
    private const string Sydney = "Australia/Sydney";
    private const string Noon = "2026-07-20T12:00:00";

    private static readonly DateTime Now = new(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime FullWalk = GlookoSyncHarness.DeclaredFullWalkStart(Now);

    private static DateTime Utc(string at) =>
        DateTime.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    [Fact]
    public async Task A_reading_is_stored_at_the_tenants_local_time_on_both_sides_of_a_clock_change()
    {
        var rig = new Rig { ProfileZone = Sydney, Walls = [Noon, "2026-03-10T12:00:00"] };

        (await rig.SyncAsync(FullWalk)).Success.Should().BeTrue();

        rig.StoredAt(Noon).Should().Be(Utc("2026-07-20T02:00"));
        rig.StoredAt("2026-03-10T12:00:00").Should().Be(Utc("2026-03-10T01:00"));
        rig.RecordedZone().Should().BeEquivalentTo(
            new ConnectorTimeZone { Id = Sydney, Source = ConnectorTimeZoneSource.TenantZone });
    }

    [Theory]
    [InlineData(true, true, 5, "2026-07-20T11:00")]
    [InlineData(false, true, 5, "2026-07-20T09:00")]
    [InlineData(false, true, 0, "2026-07-20T09:00")]
    [InlineData(false, false, 5, "2026-07-20T07:00")]
    [InlineData(false, false, 0, "2026-07-20T02:00")]
    public async Task The_zone_history_wins_then_the_measured_clock_then_the_offset_then_the_profile_zone(
        bool history, bool measured, double offset, string expected)
    {
        var rig = new Rig
        {
            ProfileZone = Sydney,
            History = history ? [new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2020, 1, 1), Timezone = "Europe/London" }] : [],
            Measured = measured ? [ThreeHoursAhead] : [],
        };
        rig.Config.TimezoneOffset = offset;

        await rig.SyncAsync();

        rig.StoredAt(Noon).Should().Be(Utc(expected));
    }

    [Fact]
    public async Task The_zone_in_use_is_the_one_of_the_history_and_not_the_offset()
    {
        var rig = new Rig { History = [new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2020, 1, 1), Timezone = "Europe/London" }] };
        rig.Config.TimezoneOffset = 5;

        await rig.SyncAsync();

        rig.RecordedZone()!.Id.Should().Be("Europe/London");
    }

    [Fact]
    public async Task A_time_before_the_zone_history_begins_is_read_in_the_profile_zone()
    {
        var rig = new Rig
        {
            ProfileZone = Sydney,
            Walls = [Noon, "2026-07-01T12:00:00"],
            History = [new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2026, 7, 10), Timezone = "Europe/London" }],
        };

        await rig.SyncAsync(FullWalk);

        rig.StoredAt(Noon).Should().Be(Utc("2026-07-20T11:00"));
        rig.StoredAt("2026-07-01T12:00:00").Should().Be(Utc("2026-07-01T02:00"));
    }

    [Fact]
    public async Task With_no_zone_the_times_are_read_as_UTC_and_the_run_says_so_once()
    {
        var rig = new Rig();

        (await rig.SyncAsync()).Success.Should().BeTrue();

        rig.StoredAt(Noon).Should().Be(Utc("2026-07-20T12:00"));
        rig.Logger.Warnings.Should().ContainSingle(w => w.Contains("No time zone covers"));
        rig.RecordedZone().Should().BeEquivalentTo(new ConnectorTimeZone { Id = "UTC", Source = ConnectorTimeZoneSource.Utc });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_zone_that_cannot_be_read_stores_nothing_and_the_next_run_stores_the_reading(bool history)
    {
        var rig = new Rig { ProfileZone = Sydney, HistoryFails = history, ProfileZoneFails = !history };

        (await rig.SyncAsync()).Success.Should().BeFalse();
        rig.Published.Should().BeEmpty();

        rig.HistoryFails = rig.ProfileZoneFails = false;
        (await rig.SyncAsync()).Success.Should().BeTrue();

        rig.StoredAt(Noon).Should().Be(Utc("2026-07-20T02:00"));
    }

    /// <summary>The account profile names the zone the history starts from, so only a run that has no other zone needs it.</summary>
    [Theory]
    [InlineData(false, 0, null)]
    [InlineData(true, 0, "2026-07-20T11:00")]
    [InlineData(false, 5, "2026-07-20T07:00")]
    public async Task An_account_profile_that_cannot_be_read_fails_only_a_run_with_no_history_and_no_offset(
        bool history, double offset, string? expected)
    {
        var rig = new Rig
        {
            ProfileZone = Sydney,
            History = history ? [new TimezoneTimelineEntry { EffectiveFrom = DateTime.MinValue, Timezone = "Europe/London" }] : [],
            Refuses = request => request.RequestUri!.AbsolutePath == GlookoConstants.V3UsersPath
                ? HttpStatusCode.InternalServerError
                : null,
        };
        rig.UseV3();
        rig.Config.TimezoneOffset = offset;

        (await rig.SyncAsync()).Success.Should().Be(expected is not null);

        if (expected is null)
            rig.Published.Should().BeEmpty();
        else
            rig.Published.SelectMany(p => p.Readings).Should().ContainSingle().Which.Timestamp.Should().Be(Utc(expected));
    }

    /// <summary>Glooko answers the account profile this way however often it is asked.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(null)]
    public async Task An_account_profile_Glooko_refuses_for_good_needs_a_zone_in_the_profile_settings(HttpStatusCode? refusal)
    {
        var rig = new Rig
        {
            AccountProfile = refusal is null ? "{\"currentUser\":5}" : AnAccountProfile,
            Refuses = request => request.RequestUri!.AbsolutePath == GlookoConstants.V3UsersPath ? refusal : null,
        };
        rig.UseV3();

        var refused = await rig.SyncAsync();
        refused.Success.Should().BeFalse();
        refused.Errors.Should().ContainSingle().Which.Should().Contain("Set the time zone");
        refused.Reason.Should().Be(ConnectorSyncReason.GlookoTimeZoneUnknown);
        rig.Published.Should().BeEmpty();

        rig.ProfileZone = Sydney;
        var signIns = rig.Tokens.AcquireCount;
        (await rig.SyncAsync()).Success.Should().BeTrue();

        rig.StoredReading().Timestamp.Should().Be(Utc("2026-07-20T02:00"));
        rig.Tokens.AcquireCount.Should().Be(signIns, "a zone is known, so the refusal costs no sign-in");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, Sydney, "2026-07-20T02:00")]
    [InlineData(HttpStatusCode.Forbidden, null, "2026-07-20T12:00")]
    public async Task A_session_the_account_profile_refuses_is_signed_in_again(
        HttpStatusCode refusal, string? profileZone, string expected)
    {
        var rig = new Rig
        {
            ProfileZone = profileZone,
            Refuses = request => request.RequestUri!.AbsolutePath == GlookoConstants.V3UsersPath
                                 && request.Headers.TryGetValues("Cookie", out var cookies)
                                 && cookies.Contains(StaticGlookoTokenProvider.CookieFor(1))
                ? refusal
                : null,
        };
        rig.UseV3();

        (await rig.SyncAsync()).Success.Should().BeTrue();

        rig.Tokens.AcquireCount.Should().Be(2);
        rig.StoredReading().Timestamp.Should().Be(Utc(expected));
    }

    /// <summary>Auckland is two hours ahead of Sydney in July. A cursor reset clears the connector's other state.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_profile_zone_reads_new_times_and_moves_no_stored_reading(bool cursorReset)
    {
        const string march = "2026-03-10T12:00:00";
        const string later = "2026-07-22T12:00:00";
        var rig = new Rig { ProfileZone = Sydney, Walls = [Noon, march] };
        (await rig.SyncAsync(FullWalk)).Success.Should().BeTrue();

        rig.ProfileZone = "Pacific/Auckland";
        rig.Clock.SetUtcNow(new DateTimeOffset(Now.AddDays(1)));
        (await rig.SyncAsync(FullWalk)).Success.Should().BeTrue();
        if (cursorReset)
            await rig.State.ClearAsync("glooko", ConnectorStateSlots.Vendor);

        rig.Walls = [Noon, march, later];
        rig.Clock.SetUtcNow(new DateTimeOffset(Now.AddDays(2)));
        (await rig.SyncAsync(FullWalk)).Success.Should().BeTrue();

        rig.StoredAt(Noon).Should().Be(Utc("2026-07-20T02:00"));
        rig.StoredAt(march).Should().Be(Utc("2026-03-10T01:00"));
        rig.StoredAt(later).Should().Be(Utc("2026-07-22T00:00"));
        rig.RecordedZone()!.Id.Should().Be("Pacific/Auckland");
    }

    [Fact]
    public async Task A_zone_history_that_starts_late_leaves_the_times_before_it_in_the_first_profile_zone()
    {
        const string before = "2026-07-01T12:00:00";
        var rig = new Rig
        {
            ProfileZone = Sydney,
            Walls = [Noon, before],
            History = [new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2026, 7, 10), Timezone = "Europe/London" }],
        };
        await rig.SyncAsync(FullWalk);

        rig.ProfileZone = "Pacific/Auckland";
        rig.Clock.SetUtcNow(new DateTimeOffset(Now.AddDays(1)));
        (await rig.SyncAsync(FullWalk)).Success.Should().BeTrue();

        rig.StoredAt(Noon).Should().Be(Utc("2026-07-20T11:00"));
        rig.StoredAt(before).Should().Be(Utc("2026-07-01T02:00"));
    }

    /// <summary>
    /// New York is 14 hours behind Sydney in July. A time the clock shows a second time after the move is read as
    /// the first one, so the stored reading at noon keeps its time.
    /// </summary>
    [Fact]
    public async Task A_move_west_reads_the_repeated_hours_in_the_zone_before_it()
    {
        const string afterTheRepeat = "2026-07-20T20:30:00";
        var rig = new Rig { ProfileZone = Sydney };
        await rig.SyncAsync(FullWalk);

        rig.ProfileZone = "America/New_York";
        await rig.SyncAsync(FullWalk);
        rig.Walls = [Noon, afterTheRepeat];
        rig.Clock.SetUtcNow(new DateTimeOffset(Now.AddDays(1)));
        (await rig.SyncAsync(FullWalk)).Success.Should().BeTrue();

        rig.StoredAt(Noon).Should().Be(Utc("2026-07-20T02:00"));
        rig.StoredAt(afterTheRepeat).Should().Be(Utc("2026-07-21T00:30"));
    }

    /// <summary>Two equal figures of 30 can both be mmol/L.</summary>
    [Fact]
    public async Task Readings_whose_glucose_unit_is_unknown_are_left_out_and_the_run_says_so()
    {
        var rig = new Rig { ProfileZone = Sydney, AccountProfile = "{\"currentUser\":{}}", Glucose = 30 };
        rig.UseV3();

        var result = await rig.SyncAsync();

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.GlookoGlucoseUnitUnknown);
        rig.Published.SelectMany(p => p.Readings).Should().BeEmpty();
    }

    [Fact]
    public async Task The_glucose_unit_comes_from_the_preferences_when_the_account_names_none()
    {
        var rig = new Rig
        {
            ProfileZone = Sydney,
            AccountProfile = "{\"currentUser\":{\"preference\":{\"meterUnits\":\"mgdl\"}}}",
            Glucose = 30,
        };
        rig.UseV3();

        (await rig.SyncAsync()).Success.Should().BeTrue();

        rig.StoredReading().Mgdl.Should().Be(30);
    }

    /// <summary>A cached session outlives the choice of patient in Glooko, so each run asks again.</summary>
    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(true, 0, false)]
    [InlineData(false, 5, false)]
    [InlineData(true, 0, true)]
    public async Task A_run_whose_signed_in_user_is_not_the_current_patient_stores_nothing_and_says_so(
        bool history, double offset, bool ssv2)
    {
        var rig = new Rig
        {
            ProfileZone = Sydney,
            History = history ? [new TimezoneTimelineEntry { EffectiveFrom = DateTime.MinValue, Timezone = "Europe/London" }] : [],
            AccountProfile = """
                {"currentUser":{"glookoCode":"parent-1","meterUnits":"mgdl","timezone":"Europe/London"},
                 "currentPatient":{"glookoCode":"child-2","meterUnits":"mmoll","timezone":"Australia/Sydney"}}
                """,
        };
        rig.UseV3();
        if (ssv2)
            rig.UseSsv2(new GlookoSsv2Cursor(Rig.NextCursor, "stored"));
        rig.Config.TimezoneOffset = offset;

        var stopped = await rig.SyncAsync();

        stopped.Success.Should().BeFalse();
        stopped.Reason.Should().Be(ConnectorSyncReason.GlookoOtherPatient);
        rig.Published.Should().BeEmpty();
        rig.SeededZones.Should().BeEmpty();
        rig.DataRequests.Should().BeEmpty();

        rig.AccountProfile = """
            {"currentUser":{"glookoCode":"parent-1","meterUnits":"mgdl"},
             "currentPatient":{"glookoCode":"parent-1","meterUnits":"mgdl"}}
            """;
        (await rig.SyncAsync()).Success.Should().BeTrue();
        rig.StoredReading();
    }

    /// <summary>The sign-in takes the Glooko code from the patient when no user is named, so the unit is theirs too.</summary>
    [Fact]
    public async Task An_account_profile_that_names_only_a_patient_gives_their_unit_and_zone()
    {
        var rig = new Rig
        {
            ProfileZone = Sydney,
            AccountProfile = "{\"currentPatient\":{\"meterUnits\":\"mgdl\",\"timezone\":\"Europe/London\"}}",
            Glucose = 30,
        };
        rig.UseV3();

        (await rig.SyncAsync()).Success.Should().BeTrue();

        rig.StoredReading().Mgdl.Should().Be(30);
        rig.SeededZones.Should().Equal("Europe/London");
    }

    [Theory]
    [InlineData("5")]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("[{\"Zone\":\"No/Where\",\"SeenAt\":\"2026-07-20T10:00:00Z\"}]")]
    public async Task A_list_of_profile_zones_that_cannot_be_read_stores_nothing_until_a_purge_drops_it(string stored)
    {
        var rig = new Rig { ProfileZone = Sydney };
        rig.State.Vendor[ConnectorVendorStateKeys.ProfileZones] = JsonNode.Parse(stored)!;

        var refused = await rig.SyncAsync();
        refused.Success.Should().BeFalse();
        refused.Errors.Should().ContainSingle().Which.Should().Contain("delete the Glooko data and allow the re-import");
        refused.Reason.Should().Be(ConnectorSyncReason.GlookoTimeZonesUnreadable);
        rig.Published.Should().BeEmpty();
        rig.State.Vendor[ConnectorVendorStateKeys.ProfileZones].ToJsonString()
            .Should().Be(JsonNode.Parse(stored)!.ToJsonString());

        await rig.State.ClearAsync("glooko", ConnectorStateSlots.Vendor);
        (await rig.SyncAsync()).Success.Should().BeTrue();
        rig.StoredAt(Noon).Should().Be(Utc("2026-07-20T02:00"));
    }

    /// <summary>
    /// The clock probe, which reads the same feed, is refused, so every request for readings is the sync's own.
    /// </summary>
    [Fact]
    public async Task The_first_cursor_run_in_a_zone_reads_the_last_48_hours_again_and_the_next_does_not()
    {
        var rig = new Rig { ProfileZone = Sydney, Refuses = RefusesTheProbe };
        rig.UseSsv2(new GlookoSsv2Cursor("2026-07-20T09:00:00.000Z", "stored"));

        (await rig.SyncAsync()).Success.Should().BeTrue();
        (await rig.SyncAsync()).Success.Should().BeTrue();

        rig.EgvCursors.Should().Equal(IsoTimestamp.Format(Now.AddHours(-48)), Rig.NextCursor);
        rig.StoredAt(Noon).Should().Be(Utc("2026-07-20T02:00"));
    }

    [Fact]
    public async Task A_cursor_further_back_than_48_hours_stays_where_it_is()
    {
        const string cursor = "2026-07-10T09:00:00.000Z";
        var rig = new Rig { ProfileZone = Sydney, Refuses = RefusesTheProbe };
        rig.UseSsv2(new GlookoSsv2Cursor(cursor, "stored"));

        (await rig.SyncAsync()).Success.Should().BeTrue();

        rig.EgvCursors.Should().Equal(cursor);
    }

    [Theory]
    [InlineData(true, "2026-07-20T09:00")]
    [InlineData(false, "2026-07-20T02:00")]
    public async Task A_clock_probe_that_fails_reads_the_times_with_the_clock_already_measured_when_the_tenant_allows_it(
        bool allowed, string expected)
    {
        var rig = new Rig { ProfileZone = Sydney, Stored = [ThreeHoursAhead], Refuses = RefusesTheProbe };
        rig.Config.AutoClockCorrection = allowed;

        (await rig.SyncAsync()).Success.Should().BeTrue();

        rig.StoredAt(Noon).Should().Be(Utc(expected));
    }

    [Fact]
    public async Task A_clock_probe_that_fails_with_no_readable_measured_clock_stores_nothing()
    {
        var rig = new Rig { ProfileZone = Sydney, Stored = null, Refuses = RefusesTheProbe };

        (await rig.SyncAsync()).Success.Should().BeFalse();

        rig.Published.Should().BeEmpty();
    }

    /// <summary>
    /// The reading at 15:00 the day before is under a day old as its raw time and over a day old at the time it is
    /// stored at.
    /// </summary>
    [Fact]
    public async Task Until_a_full_walk_succeeds_in_the_zone_only_the_last_day_is_published_live()
    {
        string[] older = ["2026-07-19T15:00:00", "2026-07-10T12:00:00"];
        var rig = new Rig { ProfileZone = Sydney, Walls = [Noon, .. older] };

        await rig.SyncAsync(Now.AddDays(-14));
        rig.OriginsOf(Noon).Should().Equal(WriteOrigin.Live);
        rig.State.Vendor.Should().NotContainKey(GlookoConstants.GlucoseWalkZonesKey, "the run was not a full walk");

        rig.Published.Clear();
        await rig.SyncAsync(FullWalk);
        rig.OriginsOf(Noon).Should().OnlyContain(o => o == WriteOrigin.Live);
        rig.OriginsOf(older).Should().NotBeEmpty().And.OnlyContain(o => o == WriteOrigin.Backfill);

        rig.Published.Clear();
        await rig.SyncAsync(FullWalk);
        rig.OriginsOf([Noon, .. older]).Should().NotBeEmpty().And.OnlyContain(o => o == WriteOrigin.Live);
    }

    [Fact]
    public async Task A_full_walk_that_stops_between_the_two_parts_publishes_them_again()
    {
        const string older = "2026-07-10T12:00:00";
        var rig = new Rig { ProfileZone = Sydney, Walls = [Noon, older], RefusedOrigin = WriteOrigin.Backfill };

        (await rig.SyncAsync(FullWalk)).Success.Should().BeFalse();
        rig.OriginsOf(Noon).Should().NotBeEmpty("the recent part is written first");
        rig.State.Vendor.Should().NotContainKey(GlookoConstants.GlucoseWalkZonesKey);

        rig.RefusedOrigin = null;
        rig.Published.Clear();
        (await rig.SyncAsync(FullWalk)).Success.Should().BeTrue();

        rig.OriginsOf(Noon).Should().NotBeEmpty().And.OnlyContain(o => o == WriteOrigin.Live);
        rig.OriginsOf(older).Should().NotBeEmpty().And.OnlyContain(o => o == WriteOrigin.Backfill);
    }

    [Fact]
    public async Task A_first_sync_publishes_its_recent_readings_as_a_backfill_too()
    {
        var rig = new Rig { ProfileZone = Sydney, LatestStored = null };

        await rig.SyncAsync();

        rig.OriginsOf(Noon).Should().NotBeEmpty().And.OnlyContain(o => o == WriteOrigin.Backfill);
    }

    private const string AnAccountProfile = "{\"currentUser\":{\"meterUnits\":\"mgdl\"}}";

    private static readonly DeviceClockSegment ThreeHoursAhead = new() { FromUtc = Now.AddDays(-30), OffsetMinutes = 180 };

    private static HttpStatusCode? RefusesTheProbe(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath == GlookoConstants.V2UsersPath ? HttpStatusCode.InternalServerError : null;

    private sealed record Publish(IReadOnlyList<SensorGlucose> Readings, WriteOrigin Origin);

    private sealed class Rig
    {
        /// <summary>The cursor Glooko's page of readings ends at.</summary>
        public const string NextCursor = "2026-07-20T09:30:00.000Z";

        private readonly GlookoConnectorService _service;

        public Rig()
        {
            var timeline = new Mock<ITimezoneTimelineService>();
            timeline.Setup(t => t.GetTimelineAsync(It.IsAny<CancellationToken>()))
                .Returns(() => HistoryFails
                    ? Task.FromException<IReadOnlyList<TimezoneTimelineEntry>>(new TimeoutException())
                    : Task.FromResult(History));
            timeline.Setup(t => t.EnsureOriginAsync(Capture.In(SeededZones), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);

            var profile = new Mock<ITherapySettingsResolver>();
            profile.Setup(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Returns(() => ProfileZoneFails
                    ? Task.FromException<string?>(new TimeoutException())
                    : Task.FromResult(ProfileZone));

            var clock = new Mock<IDeviceClockService>();
            clock.Setup(c => c.GetObservationsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new DeviceClockObservation()]);
            clock.Setup(c => c.RecordObservationsAsync(
                    It.IsAny<string>(), It.IsAny<IReadOnlyList<DeviceClockObservation>>(),
                    It.IsAny<double?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Measured);
            clock.Setup(c => c.GetSegmentsAsync(It.IsAny<string>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
                .Returns(() => Stored is null
                    ? Task.FromException<IReadOnlyList<DeviceClockSegment>>(new TimeoutException())
                    : Task.FromResult(Stored));

            var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
            publisher.SetupGet(p => p.IsAvailable).Returns(true);
            publisher.SetupGet(p => p.State).Returns(State);
            publisher.Setup(p => p.Glucose.GetLatestEntryTimestampAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => LatestStored);
            publisher.Setup(p => p.Glucose.PublishSensorGlucoseAsync(
                    It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                    It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<SensorGlucose> readings, string _, WriteOrigin origin, CancellationToken _) =>
                {
                    if (origin == RefusedOrigin)
                        return false;
                    Published.Add(new Publish([.. readings], origin));
                    return true;
                });
            publisher.Setup(p => p.Treatments.RedateTempBasalsAsync(
                    It.IsAny<IEnumerable<TempBasal>>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>(),
                        It.IsAny<IReadOnlyDictionary<string, DateTime>?>()))
                .ReturnsAsync(true);
            publisher.Setup(p => p.Treatments.RedateBolusesAsync(
                    It.IsAny<IEnumerable<Bolus>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            publisher.Setup(p => p.Treatments.RedateBasalInjectionsAsync(
                    It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

            _service = new GlookoConnectorService(
                new HttpClient(new FakeHttpHandler(Answer)),
                new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
                Logger,
                Mock.Of<IRetryDelayStrategy>(),
                Tokens,
                Clock,
                publisher.Object,
                timezoneTimelineService: timeline.Object,
                deviceClockService: clock.Object,
                endpointPause: TimeSpan.Zero,
                therapySettings: profile.Object);
        }

        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(Now));
        public IReadOnlyList<string> Walls { get; set; } = [Noon];
        public string? ProfileZone { get; set; }

        /// <summary>What Glooko answers for the account profile.</summary>
        public string AccountProfile { get; set; } = AnAccountProfile;

        /// <summary>The zones a run offered as the start of the zone history.</summary>
        public List<string> SeededZones { get; } = [];

        /// <summary>The path of each request for something other than the account profile.</summary>
        public List<string> DataRequests { get; } = [];

        /// <summary>Each reading of the V3 graph, in both of its figures.</summary>
        public double Glucose { get; init; } = 120;

        /// <summary>The cursor of each request for a page of readings.</summary>
        public List<string> EgvCursors { get; } = [];

        public bool ProfileZoneFails { get; set; }
        public IReadOnlyList<TimezoneTimelineEntry> History { get; init; } = [];
        public bool HistoryFails { get; set; }
        public IReadOnlyList<DeviceClockSegment> Measured { get; init; } = [];

        /// <summary>The device clock measured by an earlier run, or null when it cannot be read.</summary>
        public IReadOnlyList<DeviceClockSegment>? Stored { get; init; } = [];

        public DateTime? LatestStored { get; init; } = Now.AddHours(-1);
        public WriteOrigin? RefusedOrigin { get; set; }
        public Func<HttpRequestMessage, HttpStatusCode?> Refuses { get; init; } = _ => null;

        public InMemoryConnectorStateStore State { get; } = new();
        public ListLogger<GlookoConnectorService> Logger { get; } = new();
        public StaticGlookoTokenProvider Tokens { get; } = new(new FakeTimeProvider(new DateTimeOffset(Now)));
        public List<Publish> Published { get; } = [];

        public GlookoConnectorConfiguration Config { get; } = new()
        {
            ConnectSource = ConnectSource.Glooko,
            Email = "user@example.com",
            Password = "secret",
            Server = GlookoConstants.RegionEU,
            UseV3Api = false,
            SyncGlucose = true,
            AutoClockCorrection = true,
        };

        public void UseV3()
        {
            Config.UseV3Api = true;
            Config.V3IncludeCgmBackfill = true;
        }

        /// <summary>Reads by cursor, resuming the readings feed from <paramref name="cursor"/>, with glucose alone switched on.</summary>
        public void UseSsv2(GlookoSsv2Cursor cursor)
        {
            foreach (var toggle in typeof(GlookoConnectorConfiguration).GetProperties().Where(p =>
                         p.PropertyType == typeof(bool) && p.Name.StartsWith("Sync", StringComparison.Ordinal)
                         && p.Name != nameof(GlookoConnectorConfiguration.SyncGlucose)))
                toggle.SetValue(Config, false);
            Config.UseSsv2Sync = true;
            State.Vendor[GlookoConstants.Ssv2EgvsPath] = JsonSerializer.SerializeToNode(cursor)!;
        }

        public Task<SyncResult> SyncAsync(DateTime? from = null) =>
            _service.SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Glucose], From = from ?? Now.AddDays(-1) },
                Config, CancellationToken.None);

        public DateTime StoredAt(string wall) =>
            Published.SelectMany(p => p.Readings).Where(r => Is(r, wall)).Select(r => r.Timestamp).Distinct()
                .Should().ContainSingle().Which;

        public SensorGlucose StoredReading() =>
            Published.SelectMany(p => p.Readings).Should().ContainSingle().Which;

        public IEnumerable<WriteOrigin> OriginsOf(params string[] walls) =>
            Published.Where(p => p.Readings.Any(r => walls.Any(wall => Is(r, wall)))).Select(p => p.Origin);

        public ConnectorTimeZone? RecordedZone() =>
            State.Vendor[ConnectorTimeZone.VendorStateKey].Deserialize<ConnectorTimeZone>();

        private static bool Is(SensorGlucose reading, string wall) =>
            reading.SyncIdentifier!.EndsWith(wall, StringComparison.Ordinal);

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            if (request.RequestUri!.AbsolutePath is not GlookoConstants.V3UsersPath and var path)
                DataRequests.Add(path);
            if (Refuses(request) is { } status)
                return FakeHttpHandler.Status(status);

            return request.RequestUri!.AbsolutePath switch
            {
                GlookoConstants.V3UsersPath => FakeHttpHandler.Json(AccountProfile),
                GlookoConstants.V2UsersPath => FakeHttpHandler.Json("""{"users":[],"lastPage":true}"""),
                GlookoConstants.Ssv2EgvsPath => EgvPage(request),
                GlookoConstants.CgmReadingsPath => FakeHttpHandler.Json(JsonSerializer.Serialize(new
                {
                    readings = Asked(request).Select(wall => new { guid = wall, display_time = wall + "Z", bg_value = 12000 }),
                })),
                GlookoConstants.V3GraphDataPath => FakeHttpHandler.Json(JsonSerializer.Serialize(new
                {
                    series = new Dictionary<string, object>
                    {
                        ["cgmNormal"] = Asked(request).Select(wall =>
                            new { x = new DateTimeOffset(Utc(wall)).ToUnixTimeSeconds(), y = Glucose, value = (long)(Glucose * 100) }),
                        ["scheduledBasal"] = Array.Empty<object>(),
                        ["temporaryBasal"] = Array.Empty<object>(),
                        ["suspendBasal"] = Array.Empty<object>(),
                        ["lgsPlgs"] = Array.Empty<object>(),
                    },
                })),
                _ => FakeHttpHandler.Json("""{"lastPage":true}"""),
            };
        }

        private HttpResponseMessage EgvPage(HttpRequestMessage request)
        {
            EgvCursors.Add(Query(request)["lastUpdatedAt"].First());
            return FakeHttpHandler.Json(JsonSerializer.Serialize(new
            {
                egvs = Walls.Select(wall => new { guid = wall, displayTime = wall + "Z", glucoseValue = 12000 }),
                lastPage = true,
                lastUpdatedAt = NextCursor,
                lastGuid = "next",
            }));
        }

        private static ILookup<string, string> Query(HttpRequestMessage request) =>
            request.RequestUri!.Query.TrimStart('?').Split('&')
                .Select(pair => pair.Split('=', 2)).ToLookup(pair => pair[0], pair => Uri.UnescapeDataString(pair[^1]));

        private IEnumerable<string> Asked(HttpRequestMessage request)
        {
            var query = Query(request);
            var (from, to) = (Utc(query["startDate"].First()), Utc(query["endDate"].First()));
            return Walls.Where(wall => Utc(wall) >= from && Utc(wall) <= to);
        }
    }
}
