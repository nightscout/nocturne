using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Connectors.Tandem.Tests.EventParser;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Mappers;

/// <summary>
/// The stored legacy id of every Tandem record type, as exact strings.
/// Why the keys must not change: <see cref="Nocturne.Connectors.Core.Utilities.ConnectorLegacyIds"/>.
/// </summary>
public class TandemLegacyIdTests
{
    private const long Raw = 504921600L;
    private static readonly TandemTimeResolver Time = new(0);

    private static TandemPumpEvent Ev(string json) =>
        TandemEventDecoder.Decode(JsonSerializer.Deserialize<TandemPumpLogEvent>(json)!);

    [Fact]
    public void Cgm()
    {
        var events = TandemEventDecoder.Decode(TandemEventBuilder.ToBase64(
            new TandemEventBuilder(256, Raw, seqNum: 5).UInt16(4, 142).UInt32(8, (uint)Raw)));

        new TandemCgmMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare).Map(events)
            .Single().LegacyId.Should().Be("tandem_cgm_5");
    }

    [Fact]
    public void BolusCarbAndCalculation()
    {
        var completed = new TandemEventBuilder(20, Raw, seqNum: 100)
            .UInt16(0, 42).UInt16(2, 3).Float32(4, 1.5f).Float32(8, 2.5f).Float32(12, 2.5f);
        var request = new TandemEventBuilder(64, Raw, seqNum: 99)
            .UInt16(2, 42).UInt16(4, 120).UInt16(6, 30).Float32(8, 1.5f).UInt32(12, 10000);

        var result = new TandemBolusMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare)
            .Map(TandemEventDecoder.Decode(TandemEventBuilder.ToBase64(completed, request)));

        result.Boluses.Single().LegacyId.Should().Be("tandem_bolus_42");
        result.CarbIntakes.Single().LegacyId.Should().Be("tandem_carb_42");
        result.BolusCalculations.Single().LegacyId.Should().Be("tandem_boluscalc_42");
    }

    [Fact]
    public void Basal()
    {
        var events = TandemEventDecoder.Decode(TandemEventBuilder.ToBase64(
            new TandemEventBuilder(279, Raw, seqNum: 1).UInt16(6, 1000),
            new TandemEventBuilder(279, Raw + 300, seqNum: 2).UInt16(6, 500)));

        new TandemBasalMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare)
            .Map(events, Time.ToUtc(Raw + 600), ignoreZeroUnitBasal: false).Spans
            .Select(s => s.LegacyId).Should().Equal("tandem_basal_1", "tandem_basal_2");
    }

    [Fact]
    public void DeviceEvent()
    {
        var suspend = Ev("""{"eventCode": 11, "sequenceGroup": 0, "sequenceNumber": 447946, "pumpDateTime": "2026-05-15T23:39:19", "eventProperties": {"preSuspendState": 106, "insulinAmount": 55, "suspendReason": 0, "rpaTimeout": 15}}""");

        new TandemDeviceEventMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare).Map([suspend])
            .Single().LegacyId.Should().Be("tandem_devent_447946");
    }

    [Fact]
    public void SystemEvent()
    {
        var reset = Ev("""{"eventCode": 5, "sequenceGroup": 0, "sequenceNumber": 2353636, "pumpDateTime": "2024-02-26T22:44:48", "eventProperties": {"alarmId": 3, "faultLocatorData": 8230, "param1": 0, "param2": 0}}""");

        new TandemSystemEventMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare).Map([reset])
            .Single().OriginalId.Should().Be("tandem_sysevent_2353636");
    }

    [Fact]
    public void UserMode()
    {
        var start = Ev("""{"eventCode": 229, "sequenceGroup": 0, "sequenceNumber": 456961, "pumpDateTime": "2026-05-18T10:20:04", "eventProperties": {"currentUserMode": 2, "previousUserMode": 0, "requestedAction": 3, "spareA3": 0, "sleepStartedByGui": 0, "activeSleepSchedule": [], "spareB6": 0, "exerciseStoppedByTimer": 0, "exerciseChoice": 0, "exerciseTime": 0, "eatingSoonStoppedByTimer": 0}}""");
        var stop = Ev("""{"eventCode": 229, "sequenceGroup": 0, "sequenceNumber": 456965, "pumpDateTime": "2026-05-18T10:20:15", "eventProperties": {"currentUserMode": 1, "previousUserMode": 2, "requestedAction": 4, "spareA3": 0, "sleepStartedByGui": 0, "activeSleepSchedule": [0], "spareB6": 0, "exerciseStoppedByTimer": 0, "exerciseChoice": 0, "exerciseTime": 0, "eatingSoonStoppedByTimer": 0}}""");
        var mapper = new TandemUserModeMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare);

        mapper.Map([start, stop]).Single().OriginalId.Should().Be("tandem_usermode_456961_456965");
        mapper.Map([start]).Single().OriginalId.Should().Be("tandem_usermode_456961");
    }

    private static TandemPumpEvent InGroup(long group, string json) =>
        Ev(json.Replace("\"sequenceGroup\": 0", $"\"sequenceGroup\": {group}"));

    private static TandemPumpEvent[] Bolus1583(long group) =>
    [
        InGroup(group, """{"eventCode": 64, "sequenceGroup": 0, "sequenceNumber": 442680, "pumpDateTime": "2026-05-14T11:02:20", "eventProperties": {"bolusId": 1583, "bolusType": 3, "correctionBolusIncluded": 1, "carbAmount": 20, "bg": 116, "iob": 0, "carbRatio": 0}}"""),
        InGroup(group, """{"eventCode": 65, "sequenceGroup": 0, "sequenceNumber": 442681, "pumpDateTime": "2026-05-14T11:02:20", "eventProperties": {"bolusId": 1583, "options": 4, "standardPercent": 100, "duration": 0, "spareB6": 0, "isf": 0, "targetBg": 0, "userOverride": 0, "declinedCorrection": 0, "selectedIob": 1}}"""),
        InGroup(group, """{"eventCode": 66, "sequenceGroup": 0, "sequenceNumber": 442682, "pumpDateTime": "2026-05-14T11:02:20", "eventProperties": {"bolusId": 1583, "spareA2": 0, "foodBolusSize": 3.33, "correctionBolusSize": 0.2, "totalBolusSize": 3.53}}"""),
        InGroup(group, """{"eventCode": 20, "sequenceGroup": 0, "sequenceNumber": 442700, "pumpDateTime": "2026-05-14T11:04:18", "eventProperties": {"completionStatus": 3, "bolusId": 1583, "iob": 3.53, "insulinDelivered": 3.53, "insulinRequested": 3.53}}"""),
    ];

    /// <summary>
    /// Group 0 keeps the key every stored record was written under; any other group is named in the
    /// key, so a sequence number that starts again in a new group cannot name a stored record. A pump
    /// that does not own the bare keys leads every key with its serial, except the device status key,
    /// which names the pump by its assignment id already.
    /// </summary>
    [Theory]
    [InlineData(0, null, "447946", "1583")]
    [InlineData(3, null, "3-447946", "3-1583")]
    [InlineData(0, "2222222", "2222222.447946", "2222222.1583")]
    [InlineData(3, "2222222", "2222222.3-447946", "2222222.3-1583")]
    public void The_sequence_group_is_in_every_key_unless_it_is_zero(
        long group, string? serial, string eventKey, string bolusKey)
    {
        var pump = serial is null ? TandemPumpKey.Bare("pump-a") : new TandemPumpKey("pump-a", serial);
        var lead = serial is null ? "" : $"{serial}.";
        var statusKey = group == 0 ? "447946" : $"{group}-447946";
        var cgm = InGroup(group, """{"eventCode": 399, "sequenceGroup": 0, "sequenceNumber": 447946, "pumpDateTime": "2026-05-14T00:01:31", "eventProperties": {"glucoseValueStatus": 0, "cgmDataType": [0], "rate": -6, "algorithmState": 32, "rssi": -78, "currentGlucoseDisplayValue": 167, "egvTimeStamp": 579571288, "egvInfoBitmask": [0], "interval": 0, "reservedD15": 0}}""");
        var basal = InGroup(group, """{"eventCode": 279, "sequenceGroup": 0, "sequenceNumber": 447946, "pumpDateTime": "2026-05-14T00:01:00", "eventProperties": {"commandedRateSource": 3, "reservedA2": 3, "spareA3": 0, "commandedRate": 1279, "profileBasalRate": 1000, "algorithmRate": 1279, "tempRate": 65535}}""");
        var suspend = InGroup(group, """{"eventCode": 11, "sequenceGroup": 0, "sequenceNumber": 447946, "pumpDateTime": "2026-05-15T23:39:19", "eventProperties": {"preSuspendState": 106, "insulinAmount": 55, "suspendReason": 0, "rpaTimeout": 15}}""");
        var reset = InGroup(group, """{"eventCode": 5, "sequenceGroup": 0, "sequenceNumber": 447946, "pumpDateTime": "2024-02-26T22:44:48", "eventProperties": {"alarmId": 3, "faultLocatorData": 8230, "param1": 0, "param2": 0}}""");
        var modeStart = InGroup(group, """{"eventCode": 229, "sequenceGroup": 0, "sequenceNumber": 447946, "pumpDateTime": "2026-05-18T10:20:04", "eventProperties": {"currentUserMode": 2, "previousUserMode": 0, "requestedAction": 3, "spareA3": 0, "sleepStartedByGui": 0, "activeSleepSchedule": [], "spareB6": 0, "exerciseStoppedByTimer": 0, "exerciseChoice": 0, "exerciseTime": 0, "eatingSoonStoppedByTimer": 0}}""");
        var modeStop = InGroup(group, """{"eventCode": 229, "sequenceGroup": 0, "sequenceNumber": 447950, "pumpDateTime": "2026-05-18T10:20:15", "eventProperties": {"currentUserMode": 1, "previousUserMode": 2, "requestedAction": 4, "spareA3": 0, "sleepStartedByGui": 0, "activeSleepSchedule": [0], "spareB6": 0, "exerciseStoppedByTimer": 0, "exerciseChoice": 0, "exerciseTime": 0, "eatingSoonStoppedByTimer": 0}}""");
        var dailyBasal = InGroup(group, """{"eventCode": 81, "sequenceGroup": 0, "sequenceNumber": 447946, "pumpDateTime": "2026-05-18T00:00:00", "eventProperties": {}}""");
        var bolus = new TandemBolusMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), pump).Map(Bolus1583(group));
        var stopKey = lead + (group == 0 ? "447950" : $"{group}-447950");

        new TandemCgmMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), pump).Map([cgm]).Single().LegacyId.Should().Be($"tandem_cgm_{eventKey}");
        new TandemBasalMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), pump).Map([basal], Time.ToUtc(Raw + 600), ignoreZeroUnitBasal: false)
            .Spans.Single().LegacyId.Should().Be($"tandem_basal_{eventKey}");
        new TandemDeviceEventMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), pump).Map([suspend]).Single().LegacyId.Should().Be($"tandem_devent_{eventKey}");
        new TandemSystemEventMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), pump).Map([reset]).Single().OriginalId.Should().Be($"tandem_sysevent_{eventKey}");
        new TandemUserModeMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), pump).Map([modeStart, modeStop]).Single().OriginalId
            .Should().Be($"tandem_usermode_{eventKey}_{stopKey}");
        new TandemDeviceStatusMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), pump).Map([dailyBasal]).Single().Id
            .Should().Be($"tandem_devicestatus_pump-a_{statusKey}");
        bolus.Boluses.Single().LegacyId.Should().Be($"tandem_bolus_{bolusKey}");
        bolus.CarbIntakes.Single().LegacyId.Should().Be($"tandem_carb_{bolusKey}");
        bolus.BolusCalculations.Single().LegacyId.Should().Be($"tandem_boluscalc_{bolusKey}");
    }

    [Fact]
    public void The_same_daily_basal_sequence_on_two_pumps_gives_two_status_ids()
    {
        var dailyBasal = Ev("""{"eventCode": 81, "sequenceGroup": 0, "sequenceNumber": 447946, "pumpDateTime": "2026-05-18T00:00:00", "eventProperties": {}}""");

        new TandemDeviceStatusMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemPumpKey.Bare("pump-a")).Map([dailyBasal]).Single().Id
            .Should().NotBe(new TandemDeviceStatusMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemPumpKey.Bare("pump-b")).Map([dailyBasal]).Single().Id);
    }

    [Fact]
    public void Boluses_of_two_sequence_groups_that_share_a_bolus_id_are_two_boluses()
    {
        var boluses = new TandemBolusMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare).Map([.. Bolus1583(0), .. Bolus1583(4)]).Boluses;

        boluses.Select(b => b.LegacyId).Should().BeEquivalentTo("tandem_bolus_1583", "tandem_bolus_4-1583");
    }
}
