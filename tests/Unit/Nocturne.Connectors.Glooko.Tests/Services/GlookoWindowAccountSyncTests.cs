using System.Net;
using System.Text.Json;
using FluentAssertions;
using Moq;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.V4;
using Xunit;
using static Nocturne.Connectors.Glooko.Tests.Services.GlookoAccount;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>What a windowed V2 sync stores of an account, and the zone and clock a sync of any route takes.</summary>
public class GlookoWindowAccountSyncTests
{
    private const string Boluses = "/api/v2/pumps/normal_boluses";
    private const string Zone = "Australia/Brisbane";

    private static GlookoAccount Account() => new()
    {
        Config = { UseV3Api = false },
        History = { From(Zone, DateTime.MinValue) },
    };

    /// <summary>The windowed request does not ask Glooko to leave deleted records out.</summary>
    [Fact]
    public async Task Deleted_and_zero_readings_and_meter_values_and_deleted_boluses_are_not_stored()
    {
        var account = Account();
        account.Answers["/api/v2/cgm/readings"] = """
            {"readings":[{"guid":"g1","display_time":"2026-07-20T08:00:00.000Z","bg_value":12000,"trend":"DOUBLEDOWN"},
                         {"guid":"g2","display_time":"2026-07-20T08:05:00.000Z","bg_value":0},
                         {"guid":"g3","display_time":"2026-07-20T08:10:00.000Z","bg_value":4000,"soft_deleted":true}],"lastPage":true}
            """;
        account.Answers["/api/v2/readings"] = """
            {"readings":[{"guid":"r1","timestamp":"2026-07-20T07:00:00.000Z","value":11000},
                         {"guid":"r2","timestamp":"2026-07-20T07:05:00.000Z","value":0},
                         {"guid":"r3","timestamp":"2026-07-20T07:10:00.000Z","value":4000,"softDeleted":true}],"lastPage":true}
            """;
        account.Answers[Boluses] = """
            {"normalBoluses":[{"pumpTimestamp":"2026-07-20T08:00:00.000Z","insulinDelivered":4,"carbsInput":45},
                              {"pumpTimestamp":"2026-07-20T09:00:00.000Z","insulinDelivered":9,"carbsInput":90,"softDeleted":true}],"lastPage":true}
            """;

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Of<SensorGlucose>().Select(g => (g.Timestamp, g.Mgdl, g.Direction)).Should().Equal(
            (Utc("08:00", 600), 120, GlucoseDirection.DoubleDown));
        account.Of<BGCheck>().Select(g => (g.Timestamp, g.Mgdl)).Should().Equal((Utc("07:00", 600), 110));
        account.Of<Bolus>().Select(b => (b.Timestamp, b.Insulin, b.Automatic)).Should().Equal((Utc("08:00", 600), 4, false));
        account.Of<CarbIntake>().Select(c => (c.Timestamp, c.Carbs)).Should().Equal((Utc("08:00", 600), 45));
    }

    private static DeviceClockSegment ThreeHoursAhead => new() { FromUtc = Now.AddDays(-30), OffsetMinutes = 180 };

    [Theory]
    [InlineData(true, 180)]
    [InlineData(false, 600)]
    public async Task A_measured_clock_moves_times_only_for_a_tenant_that_allows_it(bool allowed, int offset)
    {
        var account = new GlookoAccount
        {
            Config = { UseV3Api = false, AutoClockCorrection = allowed },
            History = { From(Zone, DateTime.MinValue) },
            Measured = [ThreeHoursAhead],
            Answers = { [Boluses] = """{"normalBoluses":[{"pumpTimestamp":"2026-07-20T08:00:00.000Z","insulinDelivered":4}],"lastPage":true}""" },
        };

        await account.SyncAsync(SyncDataType.Boluses);

        account.Of<Bolus>().Should().ContainSingle().Which.Timestamp.Should().Be(Utc("08:00", offset));
    }

    [Fact]
    public async Task The_offset_the_phone_reports_is_evidence_measured_against_the_set_offset()
    {
        var account = new GlookoAccount { Config = { UseV3Api = false, TimezoneOffset = 2 } };
        account.Answers["/api/v2/users"] = """
            {"users":[{"guid":"u1","timezone":"Europe/Helsinki","utcOffset":"+03:00","updatedAt":"2026-07-10T09:00:00.000Z","updatedBy":"client"}],"lastPage":true}
            """;

        await account.SyncAsync(SyncDataType.Boluses);

        account.ExpectedOffset.Should().Be(2);
        account.Observations.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Source = DeviceClockObservationSource.Profile,
            ObservedAtUtc = new DateTime(2026, 7, 10, 9, 0, 0, DateTimeKind.Utc),
            OffsetMinutes = 180,
            DeclaredTimezone = "Europe/Helsinki",
        });
        account.State.Vendor[ConnectorTimeZone.VendorStateKey].Deserialize<ConnectorTimeZone>()!.Source.Should()
            .Be(ConnectorTimeZoneSource.ConnectorOffset);
    }

    /// <summary>A bulk upload gives many boluses one update time, so only the guid tells the pages apart.</summary>
    [Fact]
    public async Task The_history_scan_for_clock_evidence_goes_on_after_the_last_record_of_a_page()
    {
        var account = new GlookoAccount { Config = { UseV3Api = false }, ClockEvidenceStored = false, History = { From(Zone, DateTime.MinValue) } };
        account.Answers[Boluses] = """
            {"normalBoluses":[{"pumpTimestamp":"2026-07-01T08:00:00.000Z","insulinDelivered":4}],"lastPage":false,
             "lastUpdatedAt":"2026-07-02T00:00:00.000Z","lastGuid":"last-of-page"}
            """;

        await account.SyncAsync(SyncDataType.Glucose);

        account.Requests.Where(r => r.AbsolutePath == Boluses && r.Query.Contains("lastUpdatedAt=2026-07-02"))
            .Should().NotBeEmpty().And.OnlyContain(r => r.Query.Contains("lastGuid=last-of-page"));
    }

    [Fact]
    public async Task A_rate_limited_account_profile_stops_the_run_and_does_not_tell_the_person_to_set_a_zone()
    {
        var account = new GlookoAccount { Fails = { [Users] = HttpStatusCode.TooManyRequests }, ProfileZone = Zone };

        var result = await account.SyncAsync(SyncDataType.Boluses);

        result.Success.Should().BeFalse();
        result.Reason.Should().NotBe(ConnectorSyncReason.GlookoTimeZoneUnknown);
        account.Requests.Should().NotContain(r => r.AbsolutePath == Graph, "the times would be read in another zone than the account's");
    }

    [Fact]
    public async Task A_profile_zone_is_listed_once_however_often_it_is_seen()
    {
        var account = new GlookoAccount { Config = { UseV3Api = false }, ProfileZone = Zone };

        await account.SyncAsync(SyncDataType.Boluses);
        await account.SyncAsync(SyncDataType.Boluses);

        account.State.Vendor[ConnectorVendorStateKeys.ProfileZones].Deserialize<List<ConnectorProfileZone>>()
            .Should().ContainSingle().Which.Zone.Should().Be(Zone);
    }

    /// <summary>The rows stored before the history was set are at the hours of the zone the connector listed.</summary>
    [Theory]
    [InlineData("America/New_York", false)]
    [InlineData("Europe/London", true)]
    public async Task Stored_rows_are_moved_unless_the_history_starts_in_the_zone_they_were_read_in(string listed, bool moves)
    {
        var account = new GlookoAccount
        {
            Config = { UseV3Api = false },
            History = { From("America/New_York", DateTime.MinValue), From("Europe/London", new DateTime(2026, 7, 10)) },
            Answers = { [Boluses] = """{"normalBoluses":[{"pumpTimestamp":"2026-07-20T08:00:00.000Z","insulinDelivered":4}],"lastPage":true}""" },
        };
        var zones = JsonSerializer.SerializeToNode(new[] { new ConnectorProfileZone(listed, Now.AddDays(-90)) })!;
        account.State.Vendor[ConnectorVendorStateKeys.ProfileZones] = zones;
        account.State.Vendor[GlookoConstants.RecordWalkZonesKey] = zones.DeepClone();

        await account.SyncAsync(SyncDataType.Boluses);

        account.Moved.OfType<Bolus>().Any().Should().Be(moves);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_full_walk_counts_for_the_stored_readings_only_when_it_read_them(bool backfill)
    {
        var account = new GlookoAccount { Config = { V3IncludeCgmBackfill = backfill }, ProfileZone = Zone };
        account.Answers[Users] = """{"currentUser":{"meterUnits":"mgdl"},"currentPatient":{"meterUnits":"mgdl"}}""";
        account.Answers[Graph] = """{"series":{"scheduledBasal":[],"temporaryBasal":[],"suspendBasal":[],"lgsPlgs":[]}}""";

        (await account.SyncAsync(new SyncRequest { From = GlookoSyncHarness.DeclaredFullWalkStart(Now) })).Success.Should().BeTrue();

        account.State.Vendor.ContainsKey(GlookoConstants.GlucoseWalkZonesKey).Should().Be(backfill);
    }
}
