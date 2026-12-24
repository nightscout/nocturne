using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

public partial class TandemE2eSyncTests
{
    /// <summary>A sync of one type from a service that sends only the event codes it is asked for.</summary>
    private static async Task<RecordingPublisher> StoredFrom(SyncDataType type, params string[] events)
    {
        var fixture = new Fixture(pumpLogsJson: TandemPumpLogJson.PumpLogs(events, []), honoursEventCodes: true);
        (await fixture.RunAsync(new SyncRequest { DataTypes = [type] })).Success.Should().BeTrue();
        fixture.Requests.Should().Contain(request => request.Path.Contains("eventCodes=229"), "the type needs no full log");
        return fixture.Publisher;
    }

    [Theory]
    [InlineData(256)] // Dexcom G6
    [InlineData(399)] // Dexcom G7
    [InlineData(372)] // Libre 2
    [InlineData(480)] // Libre 3
    public async Task A_sync_stores_the_readings_of_every_sensor_the_pump_works_with(int eventCode)
    {
        var stored = await StoredFrom(SyncDataType.Glucose, Logs.Event(eventCode, 1, "2026-05-14T10:00:00",
            """{"glucoseValueStatus": 0, "currentGlucoseDisplayValue": 123, "rate": -15}"""));

        var reading = stored.SensorGlucoses.Should().ContainSingle().Subject;
        reading.Mgdl.Should().Be(123);
        reading.TrendRate.Should().Be(-1.5);
    }

    [Theory]
    [InlineData(11, DeviceEventType.PumpSuspend)]
    [InlineData(12, DeviceEventType.PumpResume)]
    [InlineData(212, DeviceEventType.SensorStart)]
    [InlineData(213, DeviceEventType.SensorStart)]
    [InlineData(394, DeviceEventType.SensorStart)]
    [InlineData(404, DeviceEventType.SensorStart)]
    [InlineData(406, DeviceEventType.SensorStart)]
    [InlineData(477, DeviceEventType.SensorStart)]
    [InlineData(214, DeviceEventType.SensorStop)]
    [InlineData(405, DeviceEventType.SensorStop)]
    [InlineData(447, DeviceEventType.SensorStop)]
    [InlineData(486, DeviceEventType.SensorStop)]
    public async Task A_sync_stores_a_suspension_a_resume_and_the_start_and_stop_of_every_sensor(int eventCode, DeviceEventType type) =>
        (await StoredFrom(SyncDataType.DeviceEvents, Logs.Event(eventCode, 1, "2026-05-14T10:00:00", "{}")))
            .DeviceEvents.Should().ContainSingle().Which.EventType.Should().Be(type);

    [Fact]
    public async Task An_event_of_an_unknown_code_does_not_stop_the_sync_of_a_pump_in_a_later_sequence_group()
    {
        var logs = new TandemPumpLogJson("e2e-device-assignment-id", sequenceGroup: 7);
        var fixture = new Fixture(pumpLogsJson: PumpLogsOf(
            logs.Event(9999, 1, "2026-05-14T10:00:00", "{}"), logs.Basal(2, "2026-05-14T11:00:00")));

        (await fixture.RunAsync()).Success.Should().BeTrue();

        PositionOf(fixture).Should().Be(new TandemPosition(7, 2, Utc(2026, 5, 14, 15, 0, 0)));
    }

    [Theory]
    [InlineData(6, """{"malfId": 9}""", SystemEventType.Hazard, "9")]
    [InlineData(171, """{"dalertId": 3}""", SystemEventType.Warning, "3")]
    [InlineData(369, """{"dalertId": 3}""", SystemEventType.Warning, "3")]
    [InlineData(460, """{"dalertId": 3}""", SystemEventType.Warning, "3")]
    public async Task A_sync_stores_a_malfunction_and_a_cgm_alert_with_its_code(
        int eventCode, string properties, SystemEventType type, string code)
    {
        var stored = (await StoredFrom(SyncDataType.DeviceEvents, Logs.Event(eventCode, 1, "2026-05-14T10:00:00", properties)))
            .SystemEvents.Should().ContainSingle().Subject;

        stored.EventType.Should().Be(type);
        stored.Code.Should().Be(code);
    }

    [Fact]
    public async Task A_sync_stores_both_parts_of_an_extended_bolus() =>
        (await StoredFrom(SyncDataType.Boluses,
            Logs.Event(20, 1, "2026-05-14T10:00:00", """{"bolusId": 7, "completionStatus": 3, "insulinDelivered": 2, "insulinRequested": 2}"""),
            Logs.Event(21, 2, "2026-05-14T12:00:00", """{"bolusId": 7, "completionStatus": 3, "insulinDelivered": 4, "insulinRequested": 4}""")))
            .Boluses.Should().ContainSingle().Which.Insulin.Should().Be(6);

    [Theory]
    [InlineData(false, new[] { 0, 0.7 })]
    [InlineData(true, new[] { 0.7 })]
    public async Task A_sync_leaves_a_zero_basal_out_only_when_the_setting_says_so(bool ignoreZero, double[] rates)
    {
        var fixture = new Fixture(
            pumpLogsJson: TandemPumpLogJson.PumpLogs(
                [
                    Logs.Event(279, 1, "2026-05-14T10:00:00", """{"commandedRateSource": 0, "commandedRate": 0}"""),
                    Logs.Event(279, 2, "2026-05-14T11:00:00", """{"commandedRateSource": 1, "commandedRate": 700}"""),
                ], []),
            ignoreZeroUnitBasal: ignoreZero);

        await fixture.RunAsync();

        fixture.Publisher.TempBasals.Select(span => span.Rate!.Value).Should().Equal(rates);
    }

    /// <summary>
    /// The pump ran three hours ahead until it was set right at 08:05, so its basal of 08:00 carries 11:00, later than
    /// now in the zone.
    /// </summary>
    [Fact]
    public async Task An_event_logged_with_the_clock_ahead_and_then_set_right_is_stored_at_its_real_time()
    {
        var fixture = new Fixture(
            pumpLogsJson: TandemPumpLogJson.PumpLogs(
                [Logs.Basal(1, "2026-05-15T11:00:00"), Logs.Basal(3, "2026-05-15T08:10:00")],
                [Logs.Event(13, 2, "2026-05-15T11:05:00", """{"timePrior": 39900000, "timeAfter": 29100000}""")]),
            clock: new FakeTimeProvider(new DateTimeOffset(2026, 5, 15, 12, 30, 0, TimeSpan.Zero)));

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.TempBasals.Select(span => span.StartTimestamp)
            .Should().Equal(Utc(2026, 5, 15, 12, 0, 0), Utc(2026, 5, 15, 12, 10, 0));
    }

    [Theory]
    [InlineData("US", "https://source.tandemdiabetes.com")]
    [InlineData("EU", "https://source.eu.tandemdiabetes.com")]
    public async Task An_account_is_read_from_the_service_of_its_region(string region, string server)
    {
        var fixture = new Fixture(region: region);

        await fixture.RunAsync();

        fixture.Requests.Select(request => request.Server).Distinct().Should().Equal(server);
    }

    [Fact]
    public async Task A_serial_the_account_does_not_have_fails_the_sync_and_reads_no_other_pump()
    {
        var fixture = new Fixture(pumpSerialNumber: "7654321");

        var result = await fixture.RunAsync();

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("7654321").And.Contain("1111111");
        fixture.Requests.Should().NotContain(request => request.Path.Contains("/pump-logs/"));
        fixture.Publisher.PublishedAnything.Should().BeFalse();
    }

    /// <summary>The pump's newest event is on 18 May, and nothing closes the newest span of 15 May but that event.</summary>
    [Theory]
    [InlineData(16, false)]
    [InlineData(18, true)]
    public async Task A_history_read_closes_the_newest_span_only_when_it_reached_the_pumps_newest_event(int lastDay, bool closed)
    {
        var fixture = new Fixture(pumpLogsJson: TandemPumpLogJson.PumpLogs(
            [Logs.Basal(1, "2026-05-15T10:00:00"), Logs.Basal(2, "2026-05-15T11:00:00")], []));

        var history = await fixture.ReadHistoryAsync([(new DateOnly(2026, 5, 14), new DateOnly(2026, 5, lastDay))], _ => { });

        DateTime?[] ends = [Utc(2026, 5, 15, 15, 0, 0), Utc(2026, 5, 18, 14, 19, 55)];
        history!.Records.Basals!.Value.Spans.Select(span => span.EndTimestamp).Should().Equal(ends.Take(closed ? 2 : 1));
    }

    /// <summary>A status stored before clock changes were read, and without an id, is found by its time in the zone.</summary>
    [Fact]
    public async Task A_history_read_gives_a_daily_status_its_time_in_the_zone_beside_the_one_its_clock_gives()
    {
        var fixture = new Fixture(pumpLogsJson: TandemPumpLogJson.PumpLogs(
            [Logs.DailyBasal(1, "2026-05-15T02:00:00"), Logs.Basal(3, "2026-05-15T01:10:00")],
            [Logs.Event(13, 2, "2026-05-15T02:05:00", """{"timePrior": 7500000, "timeAfter": 3900000}""")]));

        var history = await fixture.ReadHistoryAsync([(new DateOnly(2026, 5, 14), new DateOnly(2026, 5, 16))], _ => { });

        var daily = history!.DailyStatuses.Should().ContainSingle().Subject;
        daily.ZoneTime.Should().Be(Utc(2026, 5, 15, 6, 0, 0));
        daily.Status.Mills.Should().Be(new DateTimeOffset(Utc(2026, 5, 15, 5, 0, 0)).ToUnixTimeMilliseconds());
    }
}
