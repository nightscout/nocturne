using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Connectors.Tandem.Services;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

/// <summary>
/// End-to-end tests for the Tandem Source sync flow, ported from <c>tconnectsync</c> v3's
/// <c>tests/sync/tandemsource/test_e2e_process.py</c>. Drives the REAL
/// <see cref="TandemConnectorService"/> pipeline (device selection, windowing, JSON event decode,
/// all mappers) with HTTP mocked only at the transport layer; the pump-logs payload is the same
/// verbatim slice of real captured events used upstream (deviceAssignmentId redacted), and the
/// assertions are the Nocturne equivalents of upstream's golden Nightscout writes.
/// </summary>
public partial class TandemE2eSyncTests
{
    // The upstream fixture's pump lives at UTC-4 (America/New_York in May); every naive
    // pump-local timestamp below shifts by +4h to UTC.
    private const double TimezoneOffsetHours = -4;

    // One real pump for device selection (deviceAssignmentId redacted).
    private static readonly string PumperJson = TandemPumpLogJson.Pumper(
        "e2e-device-assignment-id", "2026-05-18T10:19:55", "2026-05-14T00:01:00", "2026-05-18T10:19:55", modelName: "Tandem Mobi™ System");

    private static readonly TandemPumpLogJson Logs = new("e2e-device-assignment-id");

    // Representative slice of real captured pump-log events (verbatim from the tconnectsync e2e
    // test): 2 basal (279), a full standard bolus (64/65/66/20 + 55/280), 2 CGM (399),
    // cartridge/cannula/tubing (33/61/63), a sleep start/stop pair (229), and a resume alarm
    // (5, which must NOT produce a system event).
    private const string PumpLogsJson = """
        {
        "events": [
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 279, "sequenceGroup": 0, "sequenceNumber": 441311, "pumpDateTime": "2026-05-14T00:01:00", "eventProperties": {"commandedRateSource": 3, "reservedA2": 3, "spareA3": 0, "commandedRate": 1279, "profileBasalRate": 1000, "algorithmRate": 1279, "tempRate": 65535}, "estimatedDateTime": "2026-05-14T00:01:00Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 399, "sequenceGroup": 0, "sequenceNumber": 441314, "pumpDateTime": "2026-05-14T00:01:31", "eventProperties": {"glucoseValueStatus": 0, "cgmDataType": [0], "rate": -6, "algorithmState": 32, "rssi": -78, "currentGlucoseDisplayValue": 167, "egvTimeStamp": 579571288, "egvInfoBitmask": [0, 5, 6, 7, 8, 11, 12], "interval": 0, "reservedD15": 0}, "estimatedDateTime": "2026-05-14T00:01:31Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 279, "sequenceGroup": 0, "sequenceNumber": 441336, "pumpDateTime": "2026-05-14T00:06:00", "eventProperties": {"commandedRateSource": 3, "reservedA2": 3, "spareA3": 0, "commandedRate": 1000, "profileBasalRate": 1000, "algorithmRate": 1000, "tempRate": 65535}, "estimatedDateTime": "2026-05-14T00:06:00Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 399, "sequenceGroup": 0, "sequenceNumber": 441339, "pumpDateTime": "2026-05-14T00:06:31", "eventProperties": {"glucoseValueStatus": 0, "cgmDataType": [0], "rate": -13, "algorithmState": 32, "rssi": -79, "currentGlucoseDisplayValue": 149, "egvTimeStamp": 579571588, "egvInfoBitmask": [0, 5, 6, 7, 8, 11, 12], "interval": 0, "reservedD15": 0}, "estimatedDateTime": "2026-05-14T00:06:31Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 64, "sequenceGroup": 0, "sequenceNumber": 442680, "pumpDateTime": "2026-05-14T11:02:20", "eventProperties": {"bolusId": 1583, "bolusType": 3, "correctionBolusIncluded": 1, "carbAmount": 20, "bg": 116, "iob": 0, "carbRatio": 0}, "estimatedDateTime": "2026-05-14T11:02:20Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 65, "sequenceGroup": 0, "sequenceNumber": 442681, "pumpDateTime": "2026-05-14T11:02:20", "eventProperties": {"bolusId": 1583, "options": 4, "standardPercent": 100, "duration": 0, "spareB6": 0, "isf": 0, "targetBg": 0, "userOverride": 0, "declinedCorrection": 0, "selectedIob": 1}, "estimatedDateTime": "2026-05-14T11:02:20Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 66, "sequenceGroup": 0, "sequenceNumber": 442682, "pumpDateTime": "2026-05-14T11:02:20", "eventProperties": {"bolusId": 1583, "spareA2": 0, "foodBolusSize": 3.33, "correctionBolusSize": 0.2, "totalBolusSize": 3.53}, "estimatedDateTime": "2026-05-14T11:02:20Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 55, "sequenceGroup": 0, "sequenceNumber": 442689, "pumpDateTime": "2026-05-14T11:02:35", "eventProperties": {"bolusId": 1583, "selectedIob": 1, "spareA3": 0, "iob": 0, "bolusSize": 3.53}, "estimatedDateTime": "2026-05-14T11:02:35Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 280, "sequenceGroup": 0, "sequenceNumber": 442690, "pumpDateTime": "2026-05-14T11:02:35", "eventProperties": {"bolusId": 1583, "bolusDeliveryStatus": 1, "bolusType": [0, 3, 4], "bolusSource": 8, "remoteId": 47, "requestedNow": 3530, "requestedLater": 0, "correction": 200, "extendedDurationRequested": 0, "deliveredTotal": 0}, "estimatedDateTime": "2026-05-14T11:02:35Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 280, "sequenceGroup": 0, "sequenceNumber": 442698, "pumpDateTime": "2026-05-14T11:04:18", "eventProperties": {"bolusId": 1583, "bolusDeliveryStatus": 0, "bolusType": [0, 3, 4], "bolusSource": 8, "remoteId": 47, "requestedNow": 3530, "requestedLater": 0, "correction": 200, "extendedDurationRequested": 0, "deliveredTotal": 3530}, "estimatedDateTime": "2026-05-14T11:04:18Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 20, "sequenceGroup": 0, "sequenceNumber": 442700, "pumpDateTime": "2026-05-14T11:04:18", "eventProperties": {"completionStatus": 3, "bolusId": 1583, "iob": 3.53, "insulinDelivered": 3.53, "insulinRequested": 3.53}, "estimatedDateTime": "2026-05-14T11:04:18Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 33, "sequenceGroup": 0, "sequenceNumber": 448073, "pumpDateTime": "2026-05-15T23:50:59", "eventProperties": {"insulinVolume": 180, "v2Volume": 0}, "estimatedDateTime": "2026-05-15T23:50:59Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 63, "sequenceGroup": 0, "sequenceNumber": 448074, "pumpDateTime": "2026-05-15T23:50:59", "eventProperties": {"primeSize": -1, "completionStatus": 3, "position": 547509}, "estimatedDateTime": "2026-05-15T23:50:59Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 5, "sequenceGroup": 0, "sequenceNumber": 448136, "pumpDateTime": "2026-05-16T00:06:00", "eventProperties": {"alarmId": 18, "faultLocatorData": 8311, "param1": 5228339, "param2": 0}, "estimatedDateTime": "2026-05-16T00:06:00Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 61, "sequenceGroup": 0, "sequenceNumber": 448176, "pumpDateTime": "2026-05-16T00:14:09", "eventProperties": {"primeSize": 0.3, "completionStatus": 3, "infusionSetType": 0}, "estimatedDateTime": "2026-05-16T00:14:09Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 229, "sequenceGroup": 0, "sequenceNumber": 456855, "pumpDateTime": "2026-05-18T10:16:00", "eventProperties": {"currentUserMode": 1, "previousUserMode": 0, "requestedAction": 1, "spareA3": 0, "sleepStartedByGui": 1, "activeSleepSchedule": [0], "spareB6": 0, "exerciseStoppedByTimer": 0, "exerciseChoice": 0, "exerciseTime": 0, "eatingSoonStoppedByTimer": 0}, "estimatedDateTime": "2026-05-18T10:16:00Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 229, "sequenceGroup": 0, "sequenceNumber": 456952, "pumpDateTime": "2026-05-18T10:19:55", "eventProperties": {"currentUserMode": 0, "previousUserMode": 1, "requestedAction": 2, "spareA3": 0, "sleepStartedByGui": 1, "activeSleepSchedule": [0], "spareB6": 0, "exerciseStoppedByTimer": 0, "exerciseChoice": 0, "exerciseTime": 0, "eatingSoonStoppedByTimer": 0}, "estimatedDateTime": "2026-05-18T10:19:55Z"}
            ],
        "clockChanges": []
        }
        """;

    private const string EmptyPumpLogsJson = """{"events": [], "clockChanges": []}""";

    // An exercise start inside a window ending 2026-05-15, and — on the day after it — every
    // shape of record the padded day can carry: the delivery and stop events that close the
    // window's own span and exercise, and a closed basal pair, a whole bolus and a complete
    // exercise pair belonging to the day itself.
    private const string NextDayEvents = """
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 5, "sequenceGroup": 0, "sequenceNumber": 450050, "pumpDateTime": "2026-05-15T09:00:00", "eventProperties": {"alarmId": 3, "faultLocatorData": 8230, "param1": 0, "param2": 0}, "estimatedDateTime": "2026-05-15T09:00:00Z"},
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 229, "sequenceGroup": 0, "sequenceNumber": 450100, "pumpDateTime": "2026-05-15T10:00:00", "eventProperties": {"currentUserMode": 2, "previousUserMode": 0, "requestedAction": 3, "spareA3": 0, "sleepStartedByGui": 0, "activeSleepSchedule": [0], "spareB6": 0, "exerciseStoppedByTimer": 0, "exerciseChoice": 0, "exerciseTime": 0, "eatingSoonStoppedByTimer": 0}, "estimatedDateTime": "2026-05-15T10:00:00Z"},
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 279, "sequenceGroup": 0, "sequenceNumber": 450200, "pumpDateTime": "2026-05-16T09:00:00", "eventProperties": {"commandedRateSource": 1, "reservedA2": 3, "spareA3": 0, "commandedRate": 800, "profileBasalRate": 800, "algorithmRate": 800, "tempRate": 65535}, "estimatedDateTime": "2026-05-16T09:00:00Z"},
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 279, "sequenceGroup": 0, "sequenceNumber": 450210, "pumpDateTime": "2026-05-16T10:00:00", "eventProperties": {"commandedRateSource": 1, "reservedA2": 3, "spareA3": 0, "commandedRate": 900, "profileBasalRate": 900, "algorithmRate": 900, "tempRate": 65535}, "estimatedDateTime": "2026-05-16T10:00:00Z"},
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 64, "sequenceGroup": 0, "sequenceNumber": 450240, "pumpDateTime": "2026-05-16T09:15:00", "eventProperties": {"bolusId": 1600, "bolusType": 3, "correctionBolusIncluded": 0, "carbAmount": 45, "bg": 130, "iob": 0, "carbRatio": 0}, "estimatedDateTime": "2026-05-16T09:15:00Z"},
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 65, "sequenceGroup": 0, "sequenceNumber": 450241, "pumpDateTime": "2026-05-16T09:15:00", "eventProperties": {"bolusId": 1600, "options": 4, "standardPercent": 100, "duration": 0, "spareB6": 0, "isf": 0, "targetBg": 0, "userOverride": 0, "declinedCorrection": 0, "selectedIob": 1}, "estimatedDateTime": "2026-05-16T09:15:00Z"},
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 66, "sequenceGroup": 0, "sequenceNumber": 450242, "pumpDateTime": "2026-05-16T09:15:00", "eventProperties": {"bolusId": 1600, "spareA2": 0, "foodBolusSize": 5.0, "correctionBolusSize": 0.0, "totalBolusSize": 5.0}, "estimatedDateTime": "2026-05-16T09:15:00Z"},
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 20, "sequenceGroup": 0, "sequenceNumber": 450250, "pumpDateTime": "2026-05-16T09:15:00", "eventProperties": {"completionStatus": 3, "bolusId": 1600, "iob": 5.0, "insulinDelivered": 5.0, "insulinRequested": 5.0}, "estimatedDateTime": "2026-05-16T09:15:00Z"},
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 229, "sequenceGroup": 0, "sequenceNumber": 450300, "pumpDateTime": "2026-05-16T09:30:00", "eventProperties": {"currentUserMode": 0, "previousUserMode": 2, "requestedAction": 4, "spareA3": 0, "sleepStartedByGui": 0, "activeSleepSchedule": [0], "spareB6": 0, "exerciseStoppedByTimer": 0, "exerciseChoice": 0, "exerciseTime": 0, "eatingSoonStoppedByTimer": 0}, "estimatedDateTime": "2026-05-16T09:30:00Z"},
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 229, "sequenceGroup": 0, "sequenceNumber": 450400, "pumpDateTime": "2026-05-16T11:00:00", "eventProperties": {"currentUserMode": 2, "previousUserMode": 0, "requestedAction": 3, "spareA3": 0, "sleepStartedByGui": 0, "activeSleepSchedule": [0], "spareB6": 0, "exerciseStoppedByTimer": 0, "exerciseChoice": 0, "exerciseTime": 0, "eatingSoonStoppedByTimer": 0}, "estimatedDateTime": "2026-05-16T11:00:00Z"},
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 229, "sequenceGroup": 0, "sequenceNumber": 450410, "pumpDateTime": "2026-05-16T11:30:00", "eventProperties": {"currentUserMode": 0, "previousUserMode": 2, "requestedAction": 4, "spareA3": 0, "sleepStartedByGui": 0, "activeSleepSchedule": [0], "spareB6": 0, "exerciseStoppedByTimer": 0, "exerciseChoice": 0, "exerciseTime": 0, "eatingSoonStoppedByTimer": 0}, "estimatedDateTime": "2026-05-16T11:30:00Z"},
        """;

    /// <summary>The fixture's events plus <see cref="NextDayEvents"/>.</summary>
    private static string WithNextDayEvents() =>
        PumpLogsJson.Replace("\"events\": [", "\"events\": [\n" + NextDayEvents);

    // One bolus whose request messages land on 2026-05-13 and whose completion lands on 2026-05-14:
    // reassembling it needs both days, and only the completion carries the delivered amount.
    private const string StraddlingBolusJson = """
        {
        "events": [
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 64, "sequenceGroup": 0, "sequenceNumber": 442680, "pumpDateTime": "2026-05-13T23:58:00", "eventProperties": {"bolusId": 1583, "bolusType": 3, "correctionBolusIncluded": 1, "carbAmount": 20, "bg": 116, "iob": 0, "carbRatio": 0}, "estimatedDateTime": "2026-05-13T23:58:00Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 65, "sequenceGroup": 0, "sequenceNumber": 442681, "pumpDateTime": "2026-05-13T23:58:00", "eventProperties": {"bolusId": 1583, "options": 4, "standardPercent": 100, "duration": 0, "spareB6": 0, "isf": 0, "targetBg": 0, "userOverride": 0, "declinedCorrection": 0, "selectedIob": 1}, "estimatedDateTime": "2026-05-13T23:58:00Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 66, "sequenceGroup": 0, "sequenceNumber": 442682, "pumpDateTime": "2026-05-13T23:58:00", "eventProperties": {"bolusId": 1583, "spareA2": 0, "foodBolusSize": 3.33, "correctionBolusSize": 0.2, "totalBolusSize": 3.53}, "estimatedDateTime": "2026-05-13T23:58:00Z"},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 20, "sequenceGroup": 0, "sequenceNumber": 442700, "pumpDateTime": "2026-05-14T00:02:00", "eventProperties": {"completionStatus": 3, "bolusId": 1583, "iob": 3.53, "insulinDelivered": 3.53, "insulinRequested": 3.53}, "estimatedDateTime": "2026-05-14T00:02:00Z"}
            ],
        "clockChanges": []
        }
        """;

    [Fact]
    public async Task Full_sync_publishes_expected_records()
    {
        var fixture = new Fixture();

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        var pub = fixture.Publisher;

        // Temp basals: one 5-minute span per delivery event, the last extending to the pump's
        // maxDateOfEvents (upstream's "long duration" golden entry).
        pub.TempBasals.Should().HaveCount(2);
        var basal1 = pub.TempBasals[0];
        basal1.StartTimestamp.Should().Be(Utc(2026, 5, 14, 4, 1, 0));
        basal1.EndTimestamp.Should().Be(Utc(2026, 5, 14, 4, 6, 0));
        basal1.Rate.Should().Be(1.28);
        basal1.Origin.Should().Be(TempBasalOrigin.Algorithm);
        basal1.PumpRecordId.Should().Be("441311");
        basal1.UtcOffset.Should().Be(-240);
        var basal2 = pub.TempBasals[1];
        basal2.StartTimestamp.Should().Be(Utc(2026, 5, 14, 4, 6, 0));
        basal2.EndTimestamp.Should().Be(Utc(2026, 5, 18, 14, 19, 55));
        basal2.Rate.Should().Be(1.0);
        basal2.PumpRecordId.Should().Be("441336");

        // CGM readings are timestamped by their embedded EGV timestamp.
        pub.SensorGlucoses.Should().HaveCount(2);
        var sgv1 = pub.SensorGlucoses[0];
        sgv1.Mgdl.Should().Be(167);
        sgv1.Timestamp.Should().Be(Utc(2026, 5, 14, 4, 1, 28));
        sgv1.TrendRate.Should().BeApproximately(-0.6, 1e-9);
        sgv1.SyncIdentifier.Should().Be("tandem_cgm_441314");
        var sgv2 = pub.SensorGlucoses[1];
        sgv2.Mgdl.Should().Be(149);
        sgv2.Timestamp.Should().Be(Utc(2026, 5, 14, 4, 6, 28));
        sgv2.SyncIdentifier.Should().Be("tandem_cgm_441339");

        // The multi-message bolus reassembles into one bolus + carbs + calculation, all stamped
        // at the completion time and carrying every contributing sequence number.
        var bolus = pub.Boluses.Should().ContainSingle().Subject;
        bolus.Timestamp.Should().Be(Utc(2026, 5, 14, 15, 4, 18));
        bolus.Insulin.Should().Be(3.53);
        bolus.Programmed.Should().Be(3.53);
        bolus.Delivered.Should().Be(3.53);
        bolus.BolusType.Should().Be(Nocturne.Core.Models.V4.BolusType.Normal);
        bolus.Automatic.Should().BeFalse();
        bolus.SyncIdentifier.Should().Be("tandem_bolus_1583");
        bolus.PumpRecordId.Should().Be("442700,442680,442681,442682");
        bolus.AdditionalProperties.Should().ContainKey("notes").WhoseValue.Should().Be("BLE Standard Bolus");

        var carbs = pub.CarbIntakes.Should().ContainSingle().Subject;
        carbs.Carbs.Should().Be(20);
        carbs.Timestamp.Should().Be(Utc(2026, 5, 14, 15, 4, 18));
        carbs.SyncIdentifier.Should().Be("tandem_carb_1583");
        carbs.CorrelationId.Should().Be(bolus.CorrelationId);

        var calc = pub.BolusCalculations.Should().ContainSingle().Subject;
        calc.BloodGlucoseInput.Should().Be(116);
        calc.CarbInput.Should().Be(20);
        calc.InsulinOnBoard.Should().Be(0);
        calc.InsulinProgrammed.Should().Be(3.53);
        calc.InsulinRecommendation.Should().Be(3.53);
        calc.InsulinRecommendationForCarbs.Should().Be(3.33);

        // Fills: cartridge volume comes from insulinVolume (v2Volume is 0 here), the tubing
        // fill's primeSize of -1 means "not recorded" and is hidden, the cannula prime shows.
        pub.DeviceEvents.Should().HaveCount(3);
        var cartridge = pub.DeviceEvents.Single(e => e.EventType == DeviceEventType.ReservoirChange);
        cartridge.Notes.Should().Be("Cartridge Filled (180u filled)");
        cartridge.Timestamp.Should().Be(Utc(2026, 5, 16, 3, 50, 59));
        cartridge.SyncIdentifier.Should().Be("tandem_devent_448073");
        var tubing = pub.DeviceEvents.Single(e => e.EventType == DeviceEventType.TubePriming);
        tubing.Notes.Should().Be("Tubing Filled");
        var cannula = pub.DeviceEvents.Single(e => e.EventType == DeviceEventType.CannulaChange);
        cannula.Notes.Should().Be("Cannula Filled (0.3u primed)");
        cannula.Timestamp.Should().Be(Utc(2026, 5, 16, 4, 14, 9));

        // The manual sleep start/stop pair produces nothing: sleep user modes no longer
        // map to state spans (sleep lives in the first-party sleep_sessions tables).
        pub.StateSpans.Should().BeEmpty();

        result.ItemsSynced.Should().Contain(new Dictionary<SyncDataType, int>
        {
            [SyncDataType.Glucose] = 2,
            [SyncDataType.Boluses] = 1,
            [SyncDataType.CarbIntake] = 1,
            [SyncDataType.BolusCalculations] = 1,
            [SyncDataType.TempBasals] = 2,
            [SyncDataType.DeviceEvents] = 3,
        });
        // Active but empty: an explicit zero says "checked, found nothing" where a missing key
        // would read as "never checked".
        result.ItemsSynced[SyncDataType.StateSpans].Should().Be(0);
    }

    [Fact]
    public async Task A_connector_with_no_zone_and_no_offset_stamps_records_in_the_tenants_zone()
    {
        var tenant = TenantZone("America/New_York");
        var fixture = new Fixture(timezoneOffset: 0, therapySettings: tenant.Object);

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        var basal = fixture.Publisher.TempBasals[0];
        basal.StartTimestamp.Should().Be(Utc(2026, 5, 14, 4, 1, 0));
        basal.UtcOffset.Should().Be(-240);
    }

    [Fact]
    public async Task The_connector_reports_the_tenants_zone_it_read_the_pump_in()
    {
        var fixture = new Fixture(timezoneOffset: 0, therapySettings: TenantZone("America/New_York").Object);

        await fixture.RunAsync();

        fixture.State.Vendor[ConnectorTimeZone.VendorStateKey]
            .Deserialize<ConnectorTimeZone>()
            .Should().BeEquivalentTo(new ConnectorTimeZone
            {
                Id = "America/New_York",
                Source = ConnectorTimeZoneSource.TenantZone,
            });
    }

    [Fact]
    public async Task An_offset_that_is_set_is_read_without_asking_for_the_tenants_zone()
    {
        var tenant = TenantZone("Asia/Tokyo");
        var fixture = new Fixture(therapySettings: tenant.Object);

        await fixture.RunAsync();

        fixture.Publisher.TempBasals[0].StartTimestamp.Should().Be(Utc(2026, 5, 14, 4, 1, 0));
        tenant.Verify(
            t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.State.Vendor[ConnectorTimeZone.VendorStateKey]
            .Deserialize<ConnectorTimeZone>()
            .Should().BeEquivalentTo(new ConnectorTimeZone
            {
                Id = "UTC-04:00",
                Source = ConnectorTimeZoneSource.ConnectorOffset,
            });
    }

    [Fact]
    public async Task A_connector_with_nothing_to_go_by_reads_the_pump_as_utc_and_warns_once()
    {
        var logger = new Mock<ILogger<TandemConnectorService>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var fixture = new Fixture(timezoneOffset: 0, therapySettings: TenantZone(null).Object, logger: logger.Object);

        await fixture.RunAsync();

        fixture.Publisher.TempBasals[0].StartTimestamp.Should().Be(Utc(2026, 5, 14, 0, 1, 0));
        fixture.State.Vendor[ConnectorTimeZone.VendorStateKey]
            .Deserialize<ConnectorTimeZone>()
            .Should().BeEquivalentTo(new ConnectorTimeZone { Id = "UTC", Source = ConnectorTimeZoneSource.Utc });
        logger.Verify(
            l => l.Log(
                LogLevel.Warning, It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => $"{state}".Contains("reading them as UTC")),
                null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    private static Mock<ITimezoneTimelineService> Timeline(params (DateTime From, string Zone)[] entries)
    {
        var timeline = new Mock<ITimezoneTimelineService>();
        timeline
            .Setup(t => t.GetResolverAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TimezoneTimeline(
                entries.Select(e => new TimezoneTimelineEntry { EffectiveFrom = e.From, Timezone = e.Zone })));
        return timeline;
    }

    [Fact]
    public async Task A_move_in_the_tenants_zone_history_stamps_records_before_and_after_it_at_their_own_offsets()
    {
        var timeline = Timeline(
            (DateTime.MinValue, "America/New_York"),
            (new DateTime(2026, 5, 15, 12, 0, 0), "America/Los_Angeles"));
        var fixture = new Fixture(
            timezoneOffset: 0,
            therapySettings: TenantZone("Asia/Tokyo").Object,
            timezoneTimeline: timeline.Object);

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        var pub = fixture.Publisher;
        pub.TempBasals[0].StartTimestamp.Should().Be(Utc(2026, 5, 14, 4, 1, 0));
        pub.TempBasals[0].UtcOffset.Should().Be(-240);
        pub.Boluses.Single().Timestamp.Should().Be(Utc(2026, 5, 14, 15, 4, 18));
        pub.DeviceEvents.Single(e => e.EventType == DeviceEventType.CannulaChange)
            .Timestamp.Should().Be(Utc(2026, 5, 16, 7, 14, 9));
        pub.TempBasals[1].EndTimestamp.Should().Be(Utc(2026, 5, 18, 17, 19, 55));
        fixture.State.Vendor[ConnectorTimeZone.VendorStateKey]
            .Deserialize<ConnectorTimeZone>()
            .Should().BeEquivalentTo(new ConnectorTimeZone
            {
                Id = "America/Los_Angeles",
                Source = ConnectorTimeZoneSource.TenantTimeline,
            });
    }

    [Fact]
    public async Task A_zone_history_that_covers_every_time_needs_no_tenant_zone_and_does_not_warn()
    {
        var logger = new Mock<ILogger<TandemConnectorService>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var fixture = new Fixture(
            timezoneOffset: 0,
            therapySettings: TenantZone(null).Object,
            timezoneTimeline: Timeline((DateTime.MinValue, "America/New_York")).Object,
            logger: logger.Object);

        await fixture.RunAsync();

        fixture.Publisher.TempBasals[0].StartTimestamp.Should().Be(Utc(2026, 5, 14, 4, 1, 0));
        logger.Verify(
            l => l.Log(
                LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
                null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    [Fact]
    public async Task An_empty_zone_history_falls_back_to_the_tenants_zone_setting()
    {
        var fixture = new Fixture(
            timezoneOffset: 0,
            therapySettings: TenantZone("America/New_York").Object,
            timezoneTimeline: Timeline().Object);

        await fixture.RunAsync();

        fixture.Publisher.TempBasals[0].StartTimestamp.Should().Be(Utc(2026, 5, 14, 4, 1, 0));
        fixture.State.Vendor[ConnectorTimeZone.VendorStateKey]
            .Deserialize<ConnectorTimeZone>()!.Source.Should().Be(ConnectorTimeZoneSource.TenantZone);
    }

    [Fact]
    public async Task A_setting_on_the_connector_is_read_without_asking_for_the_zone_history()
    {
        var timeline = Timeline((DateTime.MinValue, "Asia/Tokyo"));
        var fixture = new Fixture(timezoneTimeline: timeline.Object);

        await fixture.RunAsync();

        timeline.Verify(t => t.GetResolverAsync(It.IsAny<double?>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.Publisher.TempBasals[0].StartTimestamp.Should().Be(Utc(2026, 5, 14, 4, 1, 0));
    }

    [Fact]
    public async Task The_zone_is_written_only_when_it_differs_from_the_one_stored()
    {
        var fixture = new Fixture(timezoneOffset: 0, therapySettings: TenantZone("America/New_York").Object);

        await fixture.RunAsync();
        await fixture.RunAsync();

        fixture.ZoneWrites.Should().Be(1);
    }

    [Fact]
    public async Task A_changed_zone_is_written_again()
    {
        var fixture = new Fixture(timezoneOffset: 0, therapySettings: TenantZone("America/New_York").Object);
        await fixture.RunAsync();
        fixture.State.Vendor[ConnectorTimeZone.VendorStateKey] =
            JsonSerializer.SerializeToNode(new ConnectorTimeZone
            {
                Id = "America/Chicago",
                Source = ConnectorTimeZoneSource.TenantZone,
            })!;

        await fixture.RunAsync();

        fixture.ZoneWrites.Should().Be(2);
        fixture.State.Vendor[ConnectorTimeZone.VendorStateKey]
            .Deserialize<ConnectorTimeZone>()!.Id.Should().Be("America/New_York");
    }

    /// <summary>
    /// A purge that allows re-import clears the vendor state, the zone in use with it, and the next
    /// run writes the zone again.
    /// </summary>
    [Fact]
    public async Task A_purge_allowing_reimport_clears_the_zone_and_the_next_run_writes_it_again()
    {
        var fixture = new Fixture(timezoneOffset: 0, therapySettings: TenantZone("America/New_York").Object);
        await fixture.RunAsync();

        await fixture.State.ClearAsync("tconnectsync-connector", ConnectorStateSlots.Vendor);
        fixture.State.Vendor.Should().NotContainKey(ConnectorTimeZone.VendorStateKey);
        await fixture.RunAsync();

        fixture.ZoneWrites.Should().Be(2);
        fixture.State.Vendor[ConnectorTimeZone.VendorStateKey]
            .Deserialize<ConnectorTimeZone>()
            .Should().BeEquivalentTo(new ConnectorTimeZone
            {
                Id = "America/New_York",
                Source = ConnectorTimeZoneSource.TenantZone,
            });
    }

    private static Mock<ITherapySettingsResolver> TenantZone(string? zoneId)
    {
        var tenant = new Mock<ITherapySettingsResolver>();
        tenant
            .Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(zoneId);
        return tenant;
    }

    [Fact]
    public async Task Requests_carry_bearer_token_and_source_origin()
    {
        var fixture = new Fixture();

        await fixture.RunAsync();

        var pumpLogs = fixture.Requests.Should()
            .ContainSingle(r => r.Path.Contains("/api/reports/bff/pump-logs/e2e-device-assignment-id")).Subject;
        pumpLogs.Path.Should().Contain("pumperId=pumper-1")
            .And.Contain("startDate=2026-05-14T00%3A00%3A00Z")
            .And.Contain("endDate=2026-05-18T23%3A59%3A59Z")
            .And.Contain("eventCodes=");
        pumpLogs.Authorization.Should().Be("Bearer fake-token");
        // The WAF requires same-origin Origin/Referer or it returns 403.
        pumpLogs.Origin.Should().Be("https://source.tandemdiabetes.com");
        pumpLogs.Referer.Should().Be("https://source.tandemdiabetes.com/");

        fixture.Requests.Should().Contain(r => r.Path == "/api/reports/bff/pumper/pumper-1");
    }

    [Fact]
    public async Task Resume_alarm_produces_no_system_event()
    {
        // The slice contains a resume alarm (code 5, alarmId 18 = RESUME_PUMP_ALARM); it must
        // not produce any published record.
        var fixture = new Fixture();

        await fixture.RunAsync();

        fixture.Publisher.SystemEvents.Should().BeEmpty();
    }

    /// <summary>
    /// A narrowed request re-pulls one type; every other type the tenant has switched on stays
    /// untouched, however much of it the window carries.
    /// </summary>
    [Fact]
    public async Task A_sync_stores_only_the_types_that_are_switched_on()
    {
        var fixture = new Fixture(only: [SyncDataType.Glucose]);

        var result = await fixture.RunAsync();

        // ItemsSynced carries a key per type the run looked at, so every other type must be absent.
        result.ItemsSynced.Keys.Should().Equal(SyncDataType.Glucose);
        fixture.Publisher.SensorGlucoses.Should().HaveCount(2);
        fixture.Publisher.Boluses.Should().BeEmpty();
        fixture.Publisher.TempBasals.Should().BeEmpty();
        fixture.Publisher.DeviceEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task Empty_window_publishes_nothing()
    {
        var fixture = new Fixture(pumpLogsJson: EmptyPumpLogsJson);

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        fixture.Publisher.PublishedAnything.Should().BeFalse();
    }

    [Fact]
    public async Task Caught_up_sync_fetches_no_events()
    {
        // When the catch-up watermarks are already past the pump's newest event, the window is
        // empty and no pump-logs request is made (the Nocturne analog of upstream's dedup test —
        // server-side upserts handle per-record dedup, the window handles catch-up).
        var fixture = new Fixture(
            latestEntry: Utc(2026, 5, 19, 0, 0, 0),
            latestTreatment: Utc(2026, 5, 19, 0, 0, 0));

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        fixture.Requests.Should().NotContain(r => r.Path.Contains("/pump-logs/"));
        fixture.Publisher.PublishedAnything.Should().BeFalse();
    }

    /// <summary>
    /// The pump's range starts days before the stored watermarks here, so the first run starts at
    /// the watermarks rather than at the pump's first event, and the second run's start can only
    /// come from what the first run published.
    /// </summary>
    [Fact]
    public async Task Scheduled_sync_twice_asks_the_second_time_only_from_where_the_first_run_ended()
    {
        var fixture = new Fixture(
            pumperJson: PumperJson.Replace("\"start\": \"2026-05-14T00:01:00\"", "\"start\": \"2026-05-10T00:00:00\""),
            watermarksFollowPublishes: true);

        (await fixture.RunScheduledAsync()).Success.Should().BeTrue();
        var firstRun = fixture.Requests.Count(r => r.Path.Contains("/pump-logs/"));
        (await fixture.RunScheduledAsync()).Success.Should().BeTrue();

        firstRun.Should().BePositive();
        var pumpLogs = fixture.Requests.Where(r => r.Path.Contains("/pump-logs/")).ToList();
        pumpLogs[0].Path.Should().Contain("startDate=2026-05-12T00%3A00%3A00Z",
            "the first run resumes from the stored watermarks, which sit before the newest published record");
        var expected = PositionOf(fixture)!.At.AddMinutes(-5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        expected.Should().Be("2026-05-18");
        pumpLogs[firstRun].Path.Should().Contain($"startDate={expected}T00%3A00%3A00Z");
    }

    /// <summary>
    /// The clamp notice tells a caller that the pump could not serve the bound it chose. A scheduled
    /// run chose none: its resume point falling before the pump's first event is no news.
    /// </summary>
    [Fact]
    public async Task Clamp_notice_is_given_for_a_callers_bound_and_not_for_a_scheduled_resume_point()
    {
        var scheduled = new Fixture(
            latestEntry: Utc(2026, 1, 1, 0, 0, 0),
            latestTreatment: Utc(2026, 1, 1, 0, 0, 0));
        var requested = new Fixture();

        var scheduledResult = await scheduled.RunScheduledAsync();
        var requestedResult = await requested.RunAsync(new SyncRequest { From = Utc(2026, 1, 1, 0, 0, 0) });

        scheduled.Requests.Should().ContainSingle(r => r.Path.Contains("/pump-logs/"))
            .Which.Path.Should().Contain("startDate=2026-05-14T00%3A00%3A00Z", "the resume point was clamped");
        scheduledResult.Success.Should().BeTrue();
        scheduledResult.Message.Should().BeEmpty();
        requestedResult.Success.Should().BeTrue();
        requestedResult.Message.Should().Contain("The pump holds no data before 2026-05-14 04:01 UTC");
    }

    [Fact]
    public async Task Windows_over_28_days_are_paged_and_deduplicated()
    {
        // Widen the available range so the sync spans two pump-logs windows; the fake serves the
        // SAME events for both, and the (sequenceGroup, sequenceNumber) dedup must collapse them.
        var fixture = new Fixture(
            pumperJson: PumperJson.Replace("2026-05-14T00:01:00", "2026-04-01T00:00:00"),
            latestEntry: Utc(2026, 4, 10, 0, 0, 0),
            latestTreatment: Utc(2026, 4, 10, 0, 0, 0),
            servesEveryWindow: true);

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        fixture.Requests.Count(r => r.Path.Contains("/pump-logs/")).Should().Be(2);
        fixture.Publisher.SensorGlucoses.Should().HaveCount(2);
        fixture.Publisher.Boluses.Should().HaveCount(1);
        fixture.Publisher.TempBasals.Should().HaveCount(2);
    }

    [Fact]
    public async Task Second_sync_of_the_same_window_stores_no_new_row()
    {
        var store = new StoringConnectorPublisher();
        var fixture = new Fixture(publisher: store);
        var window = new SyncRequest { From = Utc(2026, 5, 14, 0, 0, 0), To = Utc(2026, 5, 18, 23, 59, 59) };

        (await fixture.RunAsync(window)).Success.Should().BeTrue();
        var stored = store.Stored.Keys.ToList();
        var offered = store.Offered;
        (await fixture.RunAsync(window)).Success.Should().BeTrue();

        stored.Select(k => k.Type).Distinct().Should().Contain(
            [nameof(SensorGlucose), nameof(Bolus), nameof(CarbIntake), nameof(TempBasal), nameof(DeviceEvent)]);
        store.Offered.Should().BeEquivalentTo(offered.ToDictionary(o => o.Key, o => o.Value * 2));
        store.Unkeyed.Should().BeEmpty();
        store.Stored.Keys.Should().BeEquivalentTo(stored);
    }

    private const string OtherPumpAssignmentId = "e2e-replacement-assignment-id";

    private static string ReplacementPumper(string? serial = "2222222") =>
        PumperJson.Replace("e2e-device-assignment-id", OtherPumpAssignmentId)
            .Replace("\"serialNumber\": \"1111111\"", serial is null ? "\"serialNumber\": null" : $"\"serialNumber\": \"{serial}\"");

    private static string LogsOf(string assignmentId) =>
        WithNextDayEvents().Replace("e2e-device-assignment-id", assignmentId);

    private static readonly SyncRequest WholeWindow = new() { From = Utc(2026, 5, 14, 0, 0, 0), To = Utc(2026, 5, 19, 0, 0, 0) };

    private static Dictionary<string, List<string>> KeysByType(StoringConnectorPublisher store) =>
        store.Stored.Keys.GroupBy(k => k.Type).ToDictionary(g => g.Key, g => g.Select(k => k.Key).ToList());

    [Fact]
    public async Task A_replacement_pump_with_the_same_sequence_numbers_adds_its_records_beside_the_old_pumps()
    {
        var store = new StoringConnectorPublisher();
        var first = new Fixture(pumpLogsJson: LogsOf("e2e-device-assignment-id"), publisher: store);
        var second = new Fixture(ReplacementPumper(), LogsOf(OtherPumpAssignmentId), publisher: store);

        (await first.RunAsync(WholeWindow)).Success.Should().BeTrue();
        var firstKeys = KeysByType(store);
        (await second.RunAsync(WholeWindow)).Success.Should().BeTrue();
        var allKeys = KeysByType(store);

        firstKeys.Keys.Should().Contain(
            [nameof(SensorGlucose), nameof(Bolus), nameof(CarbIntake), nameof(BolusCalculation), nameof(TempBasal),
             nameof(DeviceEvent), nameof(StateSpan), nameof(SystemEvent)]);
        allKeys.Keys.Should().BeEquivalentTo(firstKeys.Keys);
        foreach (var (type, keys) in firstKeys)
        {
            allKeys[type].Should().HaveCount(keys.Count * 2, type);
            allKeys[type].Should().OnlyHaveUniqueItems(type);
            allKeys[type].Should().Contain(keys, type);
        }
    }

    [Fact]
    public async Task The_pump_followed_first_keeps_the_keys_every_stored_record_has()
    {
        var store = new StoringConnectorPublisher();
        var fixture = new Fixture(pumpLogsJson: LogsOf("e2e-device-assignment-id"), publisher: store);

        (await fixture.RunAsync(WholeWindow)).Success.Should().BeTrue();

        var keys = KeysByType(store);
        keys[nameof(SensorGlucose)].Should().BeEquivalentTo("tandem_cgm_441314", "tandem_cgm_441339");
        keys[nameof(Bolus)].Should().BeEquivalentTo("tandem_bolus_1583", "tandem_bolus_1600");
        keys[nameof(TempBasal)].Should().Contain("tandem_basal_441311");
        keys[nameof(DeviceEvent)].Should().Contain("tandem_devent_448073");
        keys[nameof(StateSpan)].Should().BeEquivalentTo("tandem_usermode_450100", "tandem_usermode_450400");
    }

    [Fact]
    public async Task The_bare_key_pump_is_recorded_once_and_a_later_pump_writes_serial_keys()
    {
        var store = new StoringConnectorPublisher();
        var state = (InMemoryConnectorStateStore)store.State;
        var first = new Fixture(pumpLogsJson: LogsOf("e2e-device-assignment-id"), publisher: store);
        var second = new Fixture(ReplacementPumper(), LogsOf(OtherPumpAssignmentId), publisher: store);

        (await first.RunAsync(WholeWindow)).Success.Should().BeTrue();
        state.Vendor[BareKeyOwner.StateKey].GetValue<string>().Should().Be("e2e-device-assignment-id");
        (await second.RunAsync(WholeWindow)).Success.Should().BeTrue();

        state.Vendor[BareKeyOwner.StateKey].GetValue<string>().Should().Be("e2e-device-assignment-id");
        var keys = KeysByType(store);
        keys[nameof(SensorGlucose)].Should().BeEquivalentTo(
            "tandem_cgm_441314", "tandem_cgm_441339", "tandem_cgm_2222222.441314", "tandem_cgm_2222222.441339");
        keys[nameof(StateSpan)].Should().Contain("tandem_usermode_2222222.450100");
    }

    [Fact]
    public async Task The_old_pump_run_again_after_a_replacement_stores_no_new_row()
    {
        var store = new StoringConnectorPublisher();
        var first = new Fixture(pumpLogsJson: LogsOf("e2e-device-assignment-id"), publisher: store);
        var second = new Fixture(ReplacementPumper(), LogsOf(OtherPumpAssignmentId), publisher: store);

        await first.RunAsync(WholeWindow);
        await second.RunAsync(WholeWindow);
        var stored = store.Stored.Keys.ToList();
        await first.RunAsync(WholeWindow);
        await second.RunAsync(WholeWindow);

        store.Stored.Keys.Should().BeEquivalentTo(stored);
    }

    [Fact]
    public async Task A_state_store_that_cannot_say_who_owns_the_bare_keys_fails_the_run_and_publishes_nothing()
    {
        var fixture = new Fixture(
            stateOnRead: _ => throw new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException()),
            ownerStateFaults: true);

        var result = await fixture.RunAsync();

        result.Success.Should().BeFalse();
        fixture.Publisher.PublishedAnything.Should().BeFalse();
    }

    [Theory]
    [InlineData("42")]
    [InlineData("{\"id\":\"e2e-device-assignment-id\"}")]
    [InlineData("[\"e2e-device-assignment-id\"]")]
    public async Task A_stored_owner_that_is_not_a_string_fails_the_run_and_publishes_nothing_and_is_not_replaced(string stored)
    {
        var store = new StoringConnectorPublisher();
        var state = (InMemoryConnectorStateStore)store.State;
        state.Vendor[BareKeyOwner.StateKey] = JsonNode.Parse(stored)!;
        var fixture = new Fixture(publisher: store);

        var result = await fixture.RunAsync(WholeWindow);

        result.Success.Should().BeFalse();
        store.StoredCount.Should().Be(0);
        state.Vendor[BareKeyOwner.StateKey].ToJsonString().Should().Be(stored);
        result.Errors.Should().Contain(e => e.Contains("is not a string"));
    }

    [Fact]
    public async Task A_state_store_that_cannot_record_the_bare_key_pump_fails_the_run_and_publishes_nothing()
    {
        var fixture = new Fixture(
            stateOnWrite: _ => throw new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException()),
            ownerStateFaults: true);

        var result = await fixture.RunAsync();

        result.Success.Should().BeFalse();
        fixture.Publisher.PublishedAnything.Should().BeFalse();
    }

    [Fact]
    public async Task A_replacement_pump_the_account_lists_without_a_serial_is_keyed_by_its_assignment_id()
    {
        var store = new StoringConnectorPublisher();
        var first = new Fixture(pumpLogsJson: LogsOf("e2e-device-assignment-id"), publisher: store);
        var second = new Fixture(ReplacementPumper(serial: null), LogsOf(OtherPumpAssignmentId), publisher: store);

        await first.RunAsync(WholeWindow);
        await second.RunAsync(WholeWindow);

        KeysByType(store)[nameof(SensorGlucose)].Should().Contain($"tandem_cgm_{OtherPumpAssignmentId}.441314");
    }

    [Fact]
    public async Task A_history_read_names_records_as_a_sync_does_and_records_no_state()
    {
        var store = new StoringConnectorPublisher();
        var state = (InMemoryConnectorStateStore)store.State;
        var pumpDates = new[] { (new DateOnly(2026, 5, 14), new DateOnly(2026, 5, 15)) };
        var first = new Fixture(pumpLogsJson: LogsWithDailyBasalOf("e2e-device-assignment-id"), publisher: store);
        var second = new Fixture(ReplacementPumper(), LogsWithDailyBasalOf(OtherPumpAssignmentId), publisher: store);

        var unowned = await first.ReadHistoryAsync(pumpDates, _ => { });
        state.Vendor.Should().BeEmpty();
        await first.RunAsync(WholeWindow);
        var owner = await first.ReadHistoryAsync(pumpDates, _ => { });
        var other = await second.ReadHistoryAsync(pumpDates, _ => { });

        unowned!.Records.SensorGlucose!.Select(r => r.LegacyId).Should().Contain("tandem_cgm_441314");
        owner!.Records.SensorGlucose!.Select(r => r.LegacyId).Should().Contain("tandem_cgm_441314");
        other!.Records.SensorGlucose!.Select(r => r.LegacyId).Should().Contain("tandem_cgm_2222222.441314");
        owner.DailyStatuses.Should().NotBeEmpty().And.OnlyContain(d => d.IdWithoutPump != null && d.IdWithoutPump.StartsWith("tandem_devicestatus_"));
        other.DailyStatuses.Should().NotBeEmpty().And.OnlyContain(d => d.IdWithoutPump == null);
    }

    /// <summary>
    /// A reset keeps the vendor state, the published-profile fingerprints and the zone in use, so the
    /// run after it offers every record of the window again, stores none of them twice and does not
    /// publish the unchanged profile again.
    /// </summary>
    [Fact]
    public async Task A_reset_run_offers_the_window_again_and_keeps_the_published_profile()
    {
        var store = new StoringConnectorPublisher();
        var fixture = new Fixture(PumperWithSettings(basalRate: 1000), publisher: store);
        var from = Utc(2026, 5, 14, 0, 0, 0);
        var to = Utc(2026, 5, 18, 23, 59, 59);

        (await fixture.RunAsync(new SyncRequest { From = from, To = to })).Success.Should().BeTrue();
        var stored = store.Stored.Keys.ToList();
        var offered = store.Offered;
        var vendor = ((InMemoryConnectorStateStore)store.State).Vendor.ToDictionary(v => v.Key, v => v.Value.ToJsonString());
        (await fixture.RunAsync(SyncRequest.Reset(from, to, null))).Success.Should().BeTrue();

        vendor.Keys.Where(key => key.StartsWith("profile:")).Should().ContainSingle();
        vendor.Keys.Should().Contain(ConnectorTimeZone.VendorStateKey);
        ((InMemoryConnectorStateStore)store.State).Vendor
            .ToDictionary(v => v.Key, v => v.Value.ToJsonString())
            .Should().Equal(vendor);
        store.Offered.Should().BeEquivalentTo(offered.ToDictionary(
            o => o.Key, o => o.Key == nameof(Profile) ? o.Value : o.Value * 2));
        store.Stored.Keys.Should().BeEquivalentTo(stored);
    }

    /// <summary>
    /// A pump that reports no newest-event time is read up to the clock, so the fetch ends on the
    /// clock's day rather than on the day the pump last wrote.
    /// </summary>
    [Fact]
    public async Task Pump_reporting_no_newest_event_is_read_up_to_the_clock()
    {
        var fixture = new Fixture(
            pumperJson: PumperJson.Replace("\"maxDateOfEvents\": \"2026-05-18T10:19:55\", ", ""),
            clock: new FakeTimeProvider(new DateTimeOffset(2026, 5, 16, 12, 0, 0, TimeSpan.Zero)));

        await fixture.RunAsync();

        fixture.Requests.Should()
            .ContainSingle(r => r.Path.Contains("/pump-logs/")).Subject
            .Path.Should().Contain("endDate=2026-05-16T23%3A59%3A59Z");
    }

    private const string PositionKey = "position:e2e-device-assignment-id";

    /// <summary>A daily basal event (device status) the pump wrote on 2026-05-15.</summary>
    private const string DailyBasalEvent = """
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 81, "sequenceGroup": 0, "sequenceNumber": 447000, "pumpDateTime": "2026-05-15T00:00:00", "eventProperties": {}, "estimatedDateTime": "2026-05-15T00:00:00Z"},
        """;

    private static string LogsWithDailyBasalOf(string assignmentId) =>
        WithNextDayEvents().Replace("\"events\": [", "\"events\": [\n" + DailyBasalEvent)
            .Replace("e2e-device-assignment-id", assignmentId);

    private static Mock<ILogger<TandemConnectorService>> LoggerAtEveryLevel()
    {
        var logger = new Mock<ILogger<TandemConnectorService>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        return logger;
    }

    private static void VerifyLogged(
        Mock<ILogger<TandemConnectorService>> logger, LogLevel level, string text, Times? times = null) =>
        logger.Verify(
            l => l.Log(
                level, It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => $"{state}".Contains(text)),
                It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times ?? Times.Once());

    /// <summary>
    /// Records stored from a pump clock that ran a month ahead do not move the start: the run starts
    /// from the newest stored record dated before now.
    /// </summary>
    [Fact]
    public async Task Stored_records_dated_ahead_of_now_do_not_move_the_start()
    {
        var fixture = new Fixture(
            latestEntry: Utc(2026, 5, 16, 0, 0, 0),
            latestTreatment: Utc(2026, 5, 16, 0, 0, 0),
            misdated: Utc(2026, 6, 20, 0, 0, 0),
            clock: new FakeTimeProvider(new DateTimeOffset(2026, 5, 18, 12, 0, 0, TimeSpan.Zero)));

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Requests.Should().ContainSingle(r => r.Path.Contains("/pump-logs/"))
            .Which.Path.Should().Contain("startDate=2026-05-15T00%3A00%3A00Z");
    }

    /// <summary>
    /// A pump whose newest event is after now is read only up to now, and the events it stamped
    /// after now and the tolerance are counted in one warning and not published.
    /// </summary>
    [Fact]
    public async Task Pump_events_dated_ahead_of_now_are_counted_and_not_published()
    {
        var logger = LoggerAtEveryLevel();
        var fixture = new Fixture(
            clock: new FakeTimeProvider(new DateTimeOffset(2026, 5, 16, 4, 0, 0, TimeSpan.Zero)),
            logger: logger.Object);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Requests.Should().ContainSingle(r => r.Path.Contains("/pump-logs/"))
            .Which.Path.Should().Contain("endDate=2026-05-16T23%3A59%3A59Z");
        fixture.Publisher.DeviceEvents.Select(e => e.LegacyId)
            .Should().BeEquivalentTo("tandem_devent_448073", "tandem_devent_448074");
        VerifyLogged(logger, LogLevel.Warning, "2 pump events are dated after 2026-05-16 04:05 UTC");
    }

    [Fact]
    public async Task A_pump_event_dated_at_the_tolerance_is_published()
    {
        var fixture = new Fixture(clock: new FakeTimeProvider(new DateTimeOffset(2026, 5, 16, 3, 45, 59, TimeSpan.Zero)));

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.DeviceEvents.Select(e => e.LegacyId)
            .Should().BeEquivalentTo("tandem_devent_448073", "tandem_devent_448074");
    }

    [Fact]
    public async Task A_repeat_run_publishes_the_pump_status_under_the_same_id()
    {
        var fixture = new Fixture(pumpLogsJson: PumpLogsJson.Replace("\"events\": [", "\"events\": [\n" + DailyBasalEvent));

        (await fixture.RunAsync()).Success.Should().BeTrue();
        fixture.State.Vendor.Remove("read-through:e2e-device-assignment-id");
        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.DeviceStatuses.Select(s => s.Id)
            .Should().Equal(
                "tandem_devicestatus_e2e-device-assignment-id_447000",
                "tandem_devicestatus_e2e-device-assignment-id_447000");
    }

    [Fact]
    public async Task A_run_keeps_the_highest_sequence_it_published_as_the_pumps_position()
    {
        var fixture = new Fixture(clock: new FakeTimeProvider(new DateTimeOffset(2026, 5, 16, 4, 0, 0, TimeSpan.Zero)));

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 448074, Utc(2026, 5, 16, 3, 50, 59)));
    }

    [Fact]
    public async Task A_stored_position_below_the_watermarks_is_where_the_run_starts()
    {
        var fixture = new Fixture(latestEntry: Utc(2026, 5, 17, 0, 0, 0), latestTreatment: Utc(2026, 5, 17, 0, 0, 0));
        fixture.State.Vendor[PositionKey] =
            JsonSerializer.SerializeToNode(new TandemPosition(0, 448074, Utc(2026, 5, 15, 12, 0, 0)))!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Requests.First(r => r.Path.Contains("/pump-logs/"))
            .Path.Should().Contain("startDate=2026-05-15T00%3A00%3A00Z");
    }

    /// <summary>The position moves only forward in the pump's sequence: by group first, then by number.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task A_run_moves_the_position_only_past_the_stored_one(long eventGroup, bool moves)
    {
        var fixture = new Fixture(pumpLogsJson: PumpLogsJson.Replace("\"sequenceGroup\": 0", $"\"sequenceGroup\": {eventGroup}"));
        var stored = new TandemPosition(0, 999999, Utc(2026, 5, 18, 0, 0, 0));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(stored)!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>().Should().Be(
            moves ? new TandemPosition(1, 456952, Utc(2026, 5, 18, 14, 19, 55)) : stored);
    }

    [Fact]
    public async Task A_run_whose_publish_failed_holds_its_start_and_no_event()
    {
        var fixture = new Fixture(PumperWithSettings(basalRate: 1000));
        fixture.Publisher.FailGlucoseBefore = DateTime.MaxValue;

        (await fixture.RunAsync()).Success.Should().BeFalse();

        fixture.Publisher.TempBasals.Should().NotBeEmpty();
        PositionOf(fixture).Should().Be(new TandemPosition(0, 0, Utc(2026, 5, 14, 4, 1, 0)));
    }

    /// <summary>
    /// A pump whose history begins after now gives a run nothing to fetch, and the run says so as a
    /// warning rather than as a quiet success.
    /// </summary>
    [Fact]
    public async Task A_run_that_starts_after_now_warns_that_it_has_nothing_to_sync()
    {
        var logger = LoggerAtEveryLevel();
        var fixture = new Fixture(
            clock: new FakeTimeProvider(new DateTimeOffset(2026, 5, 10, 0, 0, 0, TimeSpan.Zero)),
            logger: logger.Object);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Requests.Should().NotContain(r => r.Path.Contains("/pump-logs/"));
        VerifyLogged(logger, LogLevel.Warning, "after now");
    }

    [Fact]
    public async Task A_run_that_starts_at_now_does_not_warn()
    {
        var logger = LoggerAtEveryLevel();
        var fixture = new Fixture(
            clock: new FakeTimeProvider(new DateTimeOffset(2026, 5, 14, 4, 1, 0, TimeSpan.Zero)),
            logger: logger.Object);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Requests.Should().NotContain(r => r.Path.Contains("/pump-logs/"));
        VerifyLogged(logger, LogLevel.Warning, "after now", Times.Never());
        VerifyLogged(logger, LogLevel.Information, "Nothing to sync for device");
    }

    [Fact]
    public async Task A_run_with_nothing_to_sync_before_now_does_not_warn()
    {
        var logger = LoggerAtEveryLevel();
        var fixture = new Fixture(
            latestEntry: Utc(2026, 5, 19, 0, 0, 0),
            latestTreatment: Utc(2026, 5, 19, 0, 0, 0),
            logger: logger.Object);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        logger.Verify(
            l => l.Log(
                LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    /// <summary>
    /// A bounded re-import asks the pump for a day either side of the window it was given, so the
    /// events that complete a record at each edge are in hand; the day-granular endpoint means that
    /// is one more chunk-day at each end, capped at the pump's newest event.
    /// </summary>
    [Fact]
    public async Task Explicit_request_window_fetches_a_day_either_side()
    {
        var fixture = new Fixture();

        await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 5, 16, 0, 0, 0),
            To = Utc(2026, 5, 17, 0, 0, 0),
            DataTypes = [SyncDataType.Glucose],
        });

        var pumpLogs = fixture.Requests.Should()
            .ContainSingle(r => r.Path.Contains("/pump-logs/")).Subject;
        pumpLogs.Path.Should().Contain("startDate=2026-05-15T00%3A00%3A00Z")
            .And.Contain("endDate=2026-05-18T23%3A59%3A59Z");

        // The fixture's CGM readings are below even the padded window, and the pump serves only
        // what is inside the window asked for — so the bound is what decides this, not the payload.
        fixture.Publisher.SensorGlucoses.Should().BeEmpty();
    }

    /// <summary>
    /// The event that closes the window's last span sits in the day fetched past it, so the span is
    /// published with its true end — while the padded day's own span, which nothing closes, is not
    /// published at all: it belongs to the next window along.
    /// </summary>
    [Fact]
    public async Task Span_closed_in_the_padded_day_is_published_with_its_true_end()
    {
        // The pump's range opens before the window, so nothing here is clamped and the run has
        // nothing to report.
        var fixture = new Fixture(
            pumperJson: PumperJson.Replace("2026-05-14T00:01:00", "2026-05-12T00:00:00"),
            pumpLogsJson: WithNextDayEvents());

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 5, 14, 0, 0, 0),
            To = Utc(2026, 5, 15, 0, 0, 0),
            DataTypes = [SyncDataType.TempBasals],
        });

        fixture.Publisher.TempBasals.Should().HaveCount(2);
        fixture.Publisher.TempBasals[^1].StartTimestamp.Should().Be(Utc(2026, 5, 14, 4, 6, 0));
        fixture.Publisher.TempBasals[^1].EndTimestamp.Should().Be(Utc(2026, 5, 16, 13, 0, 0));
        result.Message.Should().BeEmpty("every span inside the window was closed");
    }

    /// <summary>
    /// An exercise span is paired from its start and stop events, and a stop in the day fetched past
    /// the window closes it.
    /// </summary>
    [Fact]
    public async Task Exercise_span_stopped_in_the_padded_day_is_published_closed()
    {
        var fixture = new Fixture(pumpLogsJson: WithNextDayEvents());

        await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 5, 14, 0, 0, 0),
            To = Utc(2026, 5, 15, 0, 0, 0),
            DataTypes = [SyncDataType.StateSpans],
        });

        var span = fixture.Publisher.StateSpans.Should().ContainSingle().Subject;
        span.StartTimestamp.Should().Be(Utc(2026, 5, 15, 14, 0, 0));
        span.EndTimestamp.Should().Be(Utc(2026, 5, 16, 13, 30, 0));
        span.OriginalId.Should().Be("tandem_usermode_450100");
    }

    /// <summary>
    /// The days fetched either side of the window are there to complete its edge records, not to
    /// widen what it returns: a record of the padded day's own belongs to the window that covers
    /// it, and a caller that asked for one window is not handed three. Every record type whose
    /// correctness depends on an event across the edge is bounded, so each is pinned here — the
    /// padded day carries one of each, complete and publishable but for the bound.
    /// </summary>
    [Fact]
    public async Task Records_of_the_padded_day_are_left_to_the_window_that_covers_them()
    {
        var fixture = new Fixture(
            pumperJson: PumperJson.Replace("2026-05-14T00:01:00", "2026-05-12T00:00:00"),
            pumpLogsJson: WithNextDayEvents());

        await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 5, 14, 0, 0, 0),
            To = Utc(2026, 5, 15, 0, 0, 0),
            DataTypes =
            [
                SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.BolusCalculations,
                SyncDataType.TempBasals, SyncDataType.StateSpans,
            ],
        });

        var publisher = fixture.Publisher;
        publisher.Boluses.Should().ContainSingle()
            .Which.SyncIdentifier.Should().Be("tandem_bolus_1583");
        publisher.CarbIntakes.Should().ContainSingle().Which.Carbs.Should().Be(20);
        publisher.BolusCalculations.Should().ContainSingle().Which.CarbInput.Should().Be(20);

        // The window's two deliveries, the second closed by the padded day's first; that one's own
        // span, closed by the delivery an hour after it, belongs to the next window.
        publisher.TempBasals.Should().HaveCount(2);
        publisher.TempBasals.Should().OnlyContain(record => record.StartTimestamp < Utc(2026, 5, 16, 0, 0, 0));

        publisher.StateSpans.Should().ContainSingle()
            .Which.StartTimestamp.Should().Be(Utc(2026, 5, 15, 14, 0, 0));
    }

    [Fact]
    public async Task A_recorrection_moves_the_boluses_and_carbs_of_the_padded_day_and_publishes_only_those_of_its_window()
    {
        var fixture = new Fixture(
            pumperJson: PumperJson.Replace("2026-05-14T00:01:00", "2026-05-12T00:00:00"),
            pumpLogsJson: WithNextDayEvents());

        await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 5, 14, 0, 0, 0), Utc(2026, 5, 15, 0, 0, 0)));

        var publisher = fixture.Publisher;
        publisher.Boluses.Should().ContainSingle().Which.SyncIdentifier.Should().Be("tandem_bolus_1583");
        publisher.CarbIntakes.Should().ContainSingle();
        publisher.RedatedBoluses.Should().HaveCountGreaterThan(1).And.Contain(
            bolus => bolus.SyncIdentifier == "tandem_bolus_1583");
        publisher.RedatedCarbIntakes.Should().HaveCountGreaterThan(1);
        publisher.StateSpans.Should().HaveCountGreaterThan(1);
    }

    private static Fixture WithABolusWithNoAmount() => new(
        pumperJson: PumperJson.Replace("2026-05-14T00:01:00", "2026-05-12T00:00:00"),
        pumpLogsJson: StraddlingBolusJson.Replace("\"insulinDelivered\": 3.53, ", ""));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_recorrection_moves_the_stored_row_of_a_bolus_that_now_has_no_amount(bool refused)
    {
        var fixture = WithABolusWithNoAmount();
        fixture.Publisher.FailRedates = refused;

        var result = await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 5, 14, 0, 0, 0), Utc(2026, 5, 15, 0, 0, 0)));

        result.Success.Should().Be(!refused);
        (result.DosesUnreadable, result.DosesRedated).Should().Be((1, refused ? 0 : 1));
        fixture.Publisher.Boluses.Should().BeEmpty("no amount is known to store");
        if (!refused)
            fixture.Publisher.RedatedBoluses.Should().ContainSingle().Which.Should().BeEquivalentTo(
                new { LegacyId = "tandem_bolus_1583", Timestamp = Utc(2026, 5, 14, 4, 2, 0), UtcOffset = -240 });
    }

    [Fact]
    public async Task An_ordinary_sync_does_not_move_the_stored_row_of_a_bolus_that_now_has_no_amount()
    {
        var fixture = WithABolusWithNoAmount();

        var result = await fixture.RunAsync(new SyncRequest { From = Utc(2026, 5, 14, 0, 0, 0), To = Utc(2026, 5, 15, 0, 0, 0) });

        (result.DosesUnreadable, result.DosesRedated).Should().Be((1, 0));
        fixture.Publisher.RedatedBoluses.Should().BeEmpty();
    }

    [Fact]
    public async Task An_ordinary_sync_moves_no_stored_bolus_or_carb_intake()
    {
        var fixture = new Fixture(
            pumperJson: PumperJson.Replace("2026-05-14T00:01:00", "2026-05-12T00:00:00"),
            pumpLogsJson: WithNextDayEvents());

        await fixture.RunAsync(new SyncRequest { From = Utc(2026, 5, 14, 0, 0, 0), To = Utc(2026, 5, 15, 0, 0, 0) });

        fixture.Publisher.RedatedBoluses.Should().BeEmpty();
        fixture.Publisher.RedatedCarbIntakes.Should().BeEmpty();
        fixture.Publisher.StateSpans.Should().ContainSingle();
    }

    private static Fixture WithADailyStatus(SyncDataType[]? only = null) =>
        new(only: only, pumpLogsJson: PumpLogsJson.Replace("\"events\": [", "\"events\": [\n" + DailyBasalEvent));

    [Fact]
    public async Task A_recorrection_hands_every_daily_status_it_fetched_to_the_move_of_stored_snapshots()
    {
        var fixture = WithADailyStatus();

        await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 5, 14, 0, 0, 0), Utc(2026, 5, 15, 0, 0, 0)));

        fixture.Publisher.RedatedPumpSnapshots.Should().NotBeEmpty().And.OnlyContain(
            snapshot => snapshot.LegacyId != null && snapshot.Timestamp != default && snapshot.Clock != null && snapshot.UtcOffset == -240);
        fixture.Publisher.RedatedPumpSnapshots.Select(snapshot => snapshot.LegacyId)
            .Should().Contain(fixture.Publisher.DeviceStatuses.Select(status => status.Id));
    }

    [Fact]
    public async Task An_ordinary_sync_moves_no_stored_snapshot()
    {
        var fixture = WithADailyStatus();

        await fixture.RunAsync(new SyncRequest { From = Utc(2026, 5, 14, 0, 0, 0), To = Utc(2026, 5, 15, 0, 0, 0) });

        fixture.Publisher.RedatedPumpSnapshots.Should().BeEmpty();
        fixture.Publisher.DeviceStatuses.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_recorrection_that_does_not_publish_device_statuses_moves_no_stored_snapshot()
    {
        var fixture = WithADailyStatus(only: [SyncDataType.Glucose]);

        await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 5, 14, 0, 0, 0), Utc(2026, 5, 15, 0, 0, 0)));

        fixture.Publisher.RedatedPumpSnapshots.Should().BeEmpty();
    }

    [Fact]
    public async Task A_recorrection_whose_move_of_stored_snapshots_fails_fails_the_run()
    {
        var fixture = WithADailyStatus();
        fixture.Publisher.FailRedates = true;

        var result = await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 5, 14, 0, 0, 0), Utc(2026, 5, 15, 0, 0, 0)));

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains("DeviceStatus publish failed"));
    }

    /// <summary>
    /// A bolus is reassembled from messages that can straddle the window's lower edge: the request
    /// messages carry the carbs and the calculation, the completion carries the delivery. Fetched
    /// alone, the completion still publishes — as a bare bolus, under the same stable id, over the
    /// complete record a full sync stored.
    /// </summary>
    [Fact]
    public async Task Bolus_straddling_the_lower_edge_is_published_complete()
    {
        var fixture = new Fixture(
            pumperJson: PumperJson.Replace("2026-05-14T00:01:00", "2026-05-12T00:00:00"),
            pumpLogsJson: StraddlingBolusJson);

        await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 5, 14, 0, 0, 0),
            To = Utc(2026, 5, 15, 0, 0, 0),
            DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.BolusCalculations],
        });

        var bolus = fixture.Publisher.Boluses.Should().ContainSingle().Subject;
        bolus.Timestamp.Should().Be(Utc(2026, 5, 14, 4, 2, 0));
        fixture.Publisher.CarbIntakes.Should().ContainSingle().Which.Carbs.Should().Be(20);
        fixture.Publisher.BolusCalculations.Should().ContainSingle()
            .Which.InsulinRecommendationForCarbs.Should().Be(3.33);
    }

    [Theory]
    [InlineData("2026-05-14T00:02:00", SyncDataType.Boluses, 1)]
    [InlineData("2026-05-14T00:02:00", SyncDataType.CarbIntake, 0)]
    [InlineData("2026-05-13T19:00:00", SyncDataType.Boluses, 0)]
    public async Task A_bolus_with_no_delivered_amount_is_counted_by_the_window_and_the_type_it_belongs_to(
        string completedAt, SyncDataType type, int counted)
    {
        var fixture = new Fixture(
            pumperJson: PumperJson.Replace("2026-05-14T00:01:00", "2026-05-12T00:00:00"),
            pumpLogsJson: StraddlingBolusJson
                .Replace("\"insulinDelivered\": 3.53, ", "")
                .Replace("2026-05-14T00:02:00\", \"eventProperties", completedAt + "\", \"eventProperties"),
            only: [type]);

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 5, 14, 0, 0, 0),
            To = Utc(2026, 5, 15, 0, 0, 0),
        });

        result.Success.Should().BeTrue();
        result.DosesUnreadable.Should().Be(counted);
        fixture.Publisher.Boluses.Should().BeEmpty();
    }

    /// <summary>
    /// A range naming no lower bound is the reset-cursor shape, and it asks for everything the pump
    /// still holds — the resume point is what it is resetting, so answering from it resets nothing.
    /// </summary>
    [Theory]
    [MemberData(nameof(NoLowerBound.Shapes), MemberType = typeof(NoLowerBound))]
    public async Task Window_without_a_lower_bound_crawls_from_the_pumps_available_range(string shape)
    {
        var fixture = new Fixture(
            pumperJson: PumperJson.Replace("2026-05-14T00:01:00", "2026-04-01T00:00:00"));

        await fixture.RunAsync(NoLowerBound.Request(shape, Utc(2026, 5, 16, 0, 0, 0), [SyncDataType.Glucose]));

        fixture.Requests.First(r => r.Path.Contains("/pump-logs/")).Path
            .Should().Contain("startDate=2026-04-01T00%3A00%3A00Z");
    }

    /// <summary>
    /// A span the day fetched past the window still does not close — one running longer than that
    /// day — is not published, and the run says so. See
    /// <see cref="Nocturne.Connectors.Tandem.Mappers.TandemBasalSpans.UnclosedFrom"/>.
    /// </summary>
    [Fact]
    public async Task Explicit_upper_bound_publishes_only_spans_whose_end_was_fetched()
    {
        var fixture = new Fixture();

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 5, 14, 0, 0, 0),
            To = Utc(2026, 5, 15, 0, 0, 0),
            DataTypes = [SyncDataType.TempBasals],
        });

        // The window holds two delivery events; only the first is closed by one the fetch reached.
        var basal = fixture.Publisher.TempBasals.Should().ContainSingle().Subject;
        basal.StartTimestamp.Should().Be(Utc(2026, 5, 14, 4, 1, 0));
        basal.EndTimestamp.Should().Be(Utc(2026, 5, 14, 4, 6, 0));

        result.Message.Should().Contain("2026-05-14 04:06",
            "a span the run could not publish is the tenant's to chase, not silently absent");
    }

    /// <summary>
    /// The pump serves nothing before its available range begins, so a repair request reaching
    /// further back than that is clamped to it — and the run says so, rather than reporting a
    /// success that quietly covered a different window than the one asked for.
    /// </summary>
    [Fact]
    public async Task Request_below_the_pumps_available_range_is_clamped_and_reported()
    {
        var fixture = new Fixture();

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 1, 1, 0, 0, 0),
            DataTypes = [SyncDataType.Glucose],
        });

        var pumpLogs = fixture.Requests.Should()
            .ContainSingle(r => r.Path.Contains("/pump-logs/")).Subject;
        pumpLogs.Path.Should().Contain("startDate=2026-05-14T00%3A00%3A00Z");
        result.Message.Should().Contain("2026-05-14 04:01",
            "a window the pump cannot serve is a clamp the tenant has to be told about");
    }

    /// <summary>
    /// An open-ended caller's bound above a data type that fell behind must not narrow the window
    /// past it: the pump is crawled once for every type, so
    /// the earliest resume point across them is what the run owes.
    /// </summary>
    [Fact]
    public async Task Background_bound_does_not_narrow_a_type_that_fell_behind()
    {
        var fixture = new Fixture(
            latestEntry: Utc(2026, 5, 17, 0, 5, 0),
            latestTreatment: Utc(2026, 5, 16, 0, 0, 0));

        await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 5, 17, 0, 0, 0),
            DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses],
        });

        var pumpLogs = fixture.Requests.Should()
            .ContainSingle(r => r.Path.Contains("/pump-logs/")).Subject;
        pumpLogs.Path.Should().Contain("startDate=2026-05-15T00%3A00%3A00Z");
    }

    /// <summary>
    /// The pump's settings carry no time of their own, so each sync maps them to a profile stamped
    /// with the time of that sync. Only settings that differ from the last ones published are
    /// published again; otherwise every sync would store the same profile as a new document.
    /// </summary>
    [Fact]
    public async Task Unchanged_pump_settings_are_published_once()
    {
        var fixture = new Fixture(PumperWithSettings(basalRate: 1000));

        await fixture.RunAsync(ProfilesOnly);
        var result = await fixture.RunAsync(ProfilesOnly);

        fixture.Publisher.Profiles.Should().ContainSingle();
        result.ItemsSynced[SyncDataType.Profiles].Should().Be(0);
    }

    /// <summary>
    /// A purge that allows re-import clears the vendor state with the fingerprints in it, so the next
    /// sync publishes the unchanged settings again in place of the purged profile.
    /// </summary>
    [Fact]
    public async Task Unchanged_pump_settings_are_published_again_after_a_purge_allowing_reimport()
    {
        var fixture = new Fixture(PumperWithSettings(basalRate: 1000));

        await fixture.RunAsync(ProfilesOnly);
        await fixture.Publisher.State.ClearAsync(
            "tconnectsync-connector", ConnectorStateSlots.Resume | ConnectorStateSlots.Vendor);
        var result = await fixture.RunAsync(ProfilesOnly);

        fixture.Publisher.Profiles.Should().HaveCount(2);
        result.ItemsSynced[SyncDataType.Profiles].Should().Be(1);
    }

    /// <summary>
    /// A scheduled run's window starts at the glucose watermark, so one that cannot be read stops the
    /// run before it asks the pump for anything. A requested run reads it only where it sets its own
    /// window, after the pump's settings are published.
    /// </summary>
    [Fact]
    public async Task Glucose_watermark_that_cannot_be_read_fails_where_the_window_needs_it()
    {
        var scheduled = new Fixture(PumperWithSettings(basalRate: 1000), glucoseWatermarkFails: true);
        var requested = new Fixture(PumperWithSettings(basalRate: 1000), glucoseWatermarkFails: true);

        var scheduledResult = await scheduled.RunScheduledAsync();
        var requestedResult = await requested.RunAsync(new SyncRequest { From = Utc(2026, 5, 15, 0, 0, 0) });

        scheduledResult.Success.Should().BeFalse();
        scheduled.Requests.Should().BeEmpty();
        scheduled.Publisher.Profiles.Should().BeEmpty();
        requestedResult.Success.Should().BeFalse();
        requested.Publisher.Profiles.Should().ContainSingle();
        requested.Requests.Should().NotContain(r => r.Path.Contains("/pump-logs/"));
    }

    [Fact]
    public async Task Changed_pump_settings_are_published_including_a_return_to_earlier_ones()
    {
        var fixture = new Fixture(PumperWithSettings(basalRate: 1000));

        await fixture.RunAsync(ProfilesOnly);
        fixture.ServePumper(PumperWithSettings(basalRate: 800));
        await fixture.RunAsync(ProfilesOnly);
        fixture.ServePumper(PumperWithSettings(basalRate: 1000));
        await fixture.RunAsync(ProfilesOnly);

        fixture.Publisher.Profiles.Select(p => p.Store["Weekday"].Basal.Single().Value)
            .Should().Equal(1.0, 0.8, 1.0);
    }

    [Fact]
    public async Task Settings_whose_publish_failed_are_published_by_the_next_sync()
    {
        var fixture = new Fixture(PumperWithSettings(basalRate: 1000));

        fixture.Publisher.FailProfiles = true;
        await fixture.RunAsync(ProfilesOnly);
        fixture.Publisher.FailProfiles = false;
        await fixture.RunAsync(ProfilesOnly);

        fixture.Publisher.Profiles.Should().ContainSingle();
    }

    [Fact]
    public async Task A_source_that_times_out_fails_the_run_rather_than_cancelling_it()
    {
        var fixture = new Fixture(timesOutOn: "/api/reports/bff/pumper/");

        var result = await fixture.RunAsync();

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("timed out");
    }

    [Fact]
    public async Task A_cancelled_run_propagates_the_cancellation_rather_than_failing()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new Fixture(timesOutOn: "/api/reports/bff/pumper/", cancellation: cancellation);

        var run = () => fixture.RunAsync();

        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_state_store_that_times_out_still_lets_the_profile_publish()
    {
        var fixture = new Fixture(
            PumperWithSettings(basalRate: 1000),
            stateOnRead: _ => throw new TaskCanceledException("The store timed out."));

        var result = await fixture.RunAsync(ProfilesOnly);

        result.Success.Should().BeTrue();
        fixture.Publisher.Profiles.Should().ContainSingle();
    }

    [Fact]
    public async Task A_state_store_that_is_down_still_lets_the_profile_publish()
    {
        var fixture = new Fixture(
            PumperWithSettings(basalRate: 1000),
            stateOnRead: _ => throw new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException()));

        var result = await fixture.RunAsync(ProfilesOnly);

        result.Success.Should().BeTrue();
        fixture.Publisher.Profiles.Should().ContainSingle();
    }

    [Fact]
    public async Task A_state_store_that_is_down_lets_the_run_resume_from_stored_records()
    {
        var logger = LoggerAtEveryLevel();
        var fixture = new Fixture(
            stateOnRead: _ => throw new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException()),
            logger: logger.Object);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Requests.Should().Contain(r => r.Path.Contains("/pump-logs/"));
        VerifyLogged(logger, LogLevel.Warning, "Could not read the pump position");
    }

    [Fact]
    public async Task A_state_store_that_is_down_keeps_no_position_and_says_so()
    {
        var logger = LoggerAtEveryLevel();
        var fixture = new Fixture(
            stateOnWrite: _ => throw new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException()),
            logger: logger.Object);

        await fixture.RunAsync();

        fixture.State.Vendor.Should().NotContainKey(PositionKey);
        VerifyLogged(logger, LogLevel.Warning, "Could not record the pump position", Times.AtLeastOnce());
    }

    [Fact]
    public async Task A_defect_reading_the_state_store_fails_the_sync_rather_than_publishing_without_it()
    {
        var fixture = new Fixture(
            PumperWithSettings(basalRate: 1000),
            stateOnRead: _ => throw new InvalidCastException("defect"));

        var result = await fixture.RunAsync(ProfilesOnly);

        result.Success.Should().BeFalse();
        fixture.Publisher.Profiles.Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_store_read_cancelled_by_the_run_propagates()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new Fixture(
            PumperWithSettings(basalRate: 1000),
            cancellation: cancellation,
            stateOnRead: token =>
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            });

        var run = () => fixture.RunAsync(ProfilesOnly);

        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    private static readonly SyncRequest ProfilesOnly = new() { DataTypes = [SyncDataType.Profiles] };

    /// <summary><see cref="PumperJson"/>'s pump carrying one pump profile at <paramref name="basalRate"/> milliunits/hour.</summary>
    private static string PumperWithSettings(int basalRate)
    {
        var pumper = JsonNode.Parse(PumperJson)!;
        pumper["pumps"]![0]!["settings"] = JsonNode.Parse($$"""
            {"details": {
                "profiles": {"activeIdp": 1, "profile": [{"name": "Weekday", "idp": 1, "insulinDuration": 300,
                    "timeDependentSegments": [{"startTime": 0, "basalRate": {{basalRate}}, "isf": 50, "carbRatio": 10000, "targetBg": 110}]}]},
                "cgmSettings": {"highGlucoseAlertMgPerDl": 200, "lowGlucoseAlertMgPerDl": 80} } }
            """);
        return pumper.ToJsonString();
    }

    // The pump ran an hour ahead until it was set back at 02:00 on its clock; the set comes back in
    // clockChanges, apart from the events.
    private const string SetBackJson = """
        {
        "events": [
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 279, "sequenceGroup": 0, "sequenceNumber": 441311, "pumpDateTime": "2026-05-14T01:00:00", "eventProperties": {"commandedRateSource": 3, "commandedRate": 1279, "profileBasalRate": 1000, "algorithmRate": 1279, "tempRate": 65535}},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 279, "sequenceGroup": 0, "sequenceNumber": 441312, "pumpDateTime": "2026-05-14T01:30:00", "eventProperties": {"commandedRateSource": 3, "commandedRate": 1000, "profileBasalRate": 1000, "algorithmRate": 1000, "tempRate": 65535}},
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 279, "sequenceGroup": 0, "sequenceNumber": 441314, "pumpDateTime": "2026-05-14T01:10:00", "eventProperties": {"commandedRateSource": 3, "commandedRate": 900, "profileBasalRate": 1000, "algorithmRate": 900, "tempRate": 65535}}
            ],
        "clockChanges": [
                {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 13, "sequenceGroup": 0, "sequenceNumber": 441313, "pumpDateTime": "2026-05-14T02:00:00", "eventProperties": {"timePrior": 7200000, "timeAfter": 3600000, "rawRtcTime": 0}}
            ]
        }
        """;

    [Fact]
    public async Task A_sync_dates_the_events_before_a_set_back_at_the_offset_the_pump_clock_had()
    {
        var fixture = new Fixture(pumpLogsJson: SetBackJson);

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        fixture.Publisher.TempBasals.Select(b => (b.StartTimestamp, b.EndTimestamp, b.UtcOffset)).Should().Equal(
            (Utc(2026, 5, 14, 4, 0, 0), Utc(2026, 5, 14, 4, 30, 0), -180),
            (Utc(2026, 5, 14, 4, 30, 0), Utc(2026, 5, 14, 5, 10, 0), -180),
            (Utc(2026, 5, 14, 5, 10, 0), Utc(2026, 5, 18, 14, 19, 55), -240));
    }

    [Fact]
    public async Task A_filtered_sync_reads_the_clock_across_the_gaps_the_filter_leaves()
    {
        var log = SetBackJson.Replace(
            """{"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 279, "sequenceGroup": 0, "sequenceNumber": 441312, "pumpDateTime": "2026-05-14T01:30:00", "eventProperties": {"commandedRateSource": 3, "commandedRate": 1000, "profileBasalRate": 1000, "algorithmRate": 1000, "tempRate": 65535}}""",
            """{"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 81, "sequenceGroup": 0, "sequenceNumber": 441312, "pumpDateTime": "2026-05-14T01:30:00", "eventProperties": {"dailyTotalBasal": 10.5, "lastBasalRate": 0.8, "iob": 1.5, "batteryChargePercentMSBRaw": 15, "batteryChargePercentLSBRaw": 0, "batteryLipoMilliVolts": 4000}}""",
            StringComparison.Ordinal);
        log.Should().NotBe(SetBackJson);
        var fixture = new Fixture(pumpLogsJson: log, honoursEventCodes: true, only: [SyncDataType.TempBasals]);

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        fixture.Requests.Where(r => r.Path.Contains("/pump-logs/"))
            .Select(r => r.Path.Contains("eventCodes=229", StringComparison.Ordinal)).Should().Equal(true);
        fixture.Publisher.TempBasals.Select(b => (b.StartTimestamp, b.UtcOffset)).Should().Equal(
            (Utc(2026, 5, 14, 4, 0, 0), -180),
            (Utc(2026, 5, 14, 5, 10, 0), -240));
    }

    private static readonly string[] BolusBeforeASetBack =
    [
        Logs.Event(64, 441301, "2026-05-14T01:20:00", """{"bolusId": 50, "bolusType": 3, "correctionBolusIncluded": 0, "carbAmount": 20, "bg": 120, "iob": 0, "carbRatio": 0}"""),
        Logs.Event(20, 441302, "2026-05-14T01:20:30", """{"completionStatus": 3, "bolusId": 50, "iob": 2, "insulinDelivered": 2, "insulinRequested": 2}"""),
    ];

    private static readonly string SetBackAtTwo =
        Logs.Event(13, 441313, "2026-05-14T02:00:00", """{"timePrior": 7200000, "timeAfter": 3600000}""");

    /// <summary>The pump ran an hour ahead until it was set back at 02:00 on its clock, with a bolus and basal spans on either side.</summary>
    private static Fixture SetBackWithABolus(SyncDataType[]? only = null) => new(only: only, pumpLogsJson: $$"""
        {"events": [{{string.Join(",",
            Logs.Basal(441300, "2026-05-14T01:00:00"), BolusBeforeASetBack[0], BolusBeforeASetBack[1],
            Logs.Basal(441303, "2026-05-14T01:30:00"), Logs.Basal(441314, "2026-05-14T01:10:00"))}}],
         "clockChanges": [{{SetBackAtTwo}}]}
        """);

    [Fact]
    public async Task A_sync_moves_the_stored_records_the_set_moves_and_publishes_the_spans_one_batch_per_clock_stretch()
    {
        var fixture = SetBackWithABolus();

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        fixture.Publisher.RedatedTempBasals.Select(b => (b.StartTimestamp, b.UtcOffset)).Should().Equal(
            (Utc(2026, 5, 14, 4, 0, 0), -180), (Utc(2026, 5, 14, 4, 30, 0), -180));
        fixture.Publisher.RedatedBolusCalculations.Should().ContainSingle()
            .Which.Should().Match<BolusCalculation>(c => c.Timestamp == Utc(2026, 5, 14, 4, 20, 30) && c.UtcOffset == -180);
        fixture.Publisher.TempBasalBatches.Select(batch => batch.Select(b => b.StartTimestamp)).Should().SatisfyRespectively(
            first => first.Should().Equal(Utc(2026, 5, 14, 4, 0, 0), Utc(2026, 5, 14, 4, 30, 0)),
            second => second.Should().Equal(Utc(2026, 5, 14, 5, 10, 0)));
        fixture.Publisher.CorrectedTempBasals.Select(corrected => corrected.Span.LegacyId).Should().Equal(
            ["tandem_basal_441300", "tandem_basal_441303"], "a set of the time of day leaves the log under the dates read");
        fixture.Publisher.TempBasalsKept.Should().HaveCount(2).And.AllSatisfy(kept =>
            kept.Should().BeEquivalentTo(fixture.Publisher.TempBasals.Select(b => b.LegacyId)));
        fixture.Publisher.TempBasalsPositionOf.Should().HaveCount(2).And.AllSatisfy(positionOf =>
            fixture.Publisher.TempBasals.Select(b => positionOf!(b.LegacyId!)!.Value.At.ToString())
                .Should().Equal(fixture.Publisher.TempBasals.Select(b => b.PumpRecordId)));
    }

    [Fact]
    public async Task A_sync_whose_move_of_stored_records_fails_fails_the_run()
    {
        var fixture = SetBackWithABolus();
        fixture.Publisher.FailRedates = true;

        var result = await fixture.RunAsync();

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains("TempBasals publish failed")).And
            .Contain(e => e.Contains("BolusCalculations publish failed"));
    }

    [Fact]
    public async Task A_sync_moves_no_stored_record_of_a_type_it_does_not_publish()
    {
        var fixture = SetBackWithABolus([SyncDataType.Boluses]);

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        fixture.Publisher.Boluses.Should().ContainSingle();
        fixture.Publisher.RedatedBolusCalculations.Should().BeEmpty();
        fixture.Publisher.RedatedTempBasals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_recorrection_moves_every_stored_record_it_fetched()
    {
        var fixture = SetBackWithABolus();

        var result = await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 5, 14, 0, 0, 0), Utc(2026, 5, 15, 0, 0, 0)));

        result.Success.Should().BeTrue();
        fixture.Publisher.RedatedTempBasals.Select(b => b.LegacyId).Should().BeEquivalentTo(
            fixture.Publisher.TempBasals.Select(b => b.LegacyId));
        fixture.Publisher.RedatedBolusCalculations.Should().ContainSingle();
        fixture.Publisher.RedatedBoluses.Should().ContainSingle();
        fixture.Publisher.TempBasalsKeepLengthOf.Should().ContainSingle().Which.Should().BeEmpty("the log holds what ends each");
    }

    [Fact]
    public async Task A_recorrection_moves_the_records_before_its_window_and_keeps_their_spans()
    {
        var fixture = SetBackWithABolus();

        var result = await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 5, 15, 0, 0, 0), Utc(2026, 5, 16, 0, 0, 0)));

        result.Success.Should().BeTrue();
        fixture.Publisher.TempBasals.Should().BeEmpty();
        fixture.Publisher.RedatedTempBasals.Select(b => b.StartTimestamp).Should().BeEquivalentTo(
            [Utc(2026, 5, 14, 4, 0, 0), Utc(2026, 5, 14, 4, 30, 0)]);
        fixture.Publisher.RedatedBolusCalculations.Should().ContainSingle()
            .Which.Timestamp.Should().Be(Utc(2026, 5, 14, 4, 20, 30));
        fixture.Publisher.TempBasalsKeepLengthOf.Should().ContainSingle().Which.Should().BeEmpty("the log holds what ends each");
    }

    [Fact]
    public async Task A_recorrection_moves_the_spans_before_its_window_and_publishes_the_ones_inside_without_reconciling()
    {
        var fixture = new Fixture(pumpLogsJson: $$"""
            {"events": [{{string.Join(",",
                Logs.Basal(441300, "2026-05-14T10:00:00"), Logs.Basal(441301, "2026-05-15T10:00:00"),
                Logs.Basal(441302, "2026-05-15T11:00:00"))}}], "clockChanges": []}
            """);

        var result = await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 5, 15, 0, 0, 0), Utc(2026, 5, 16, 0, 0, 0)));

        result.Success.Should().BeTrue();
        var before = fixture.Publisher.RedatedTempBasals.OrderBy(b => b.StartTimestamp).First();
        fixture.Publisher.TempBasals.Should().NotContain(b => b.LegacyId == before.LegacyId);
        fixture.Publisher.TempBasalsKept.Should().ContainSingle().Which!.Should().NotContain(before.LegacyId!);
        fixture.Publisher.TempBasalsReconciled.Should().Equal(false);
        fixture.Publisher.TempBasalsKeepLengthOf.Should().ContainSingle().Which.Should().BeEmpty("the log holds what ends each");
    }

    [Fact]
    public async Task An_ordinary_sync_keeps_only_the_spans_inside_its_window_when_it_reconciles()
    {
        var fixture = new Fixture(pumpLogsJson: $$"""
            {"events": [{{string.Join(",",
                Logs.Basal(441300, "2026-05-14T10:00:00"), Logs.Basal(441301, "2026-05-15T10:00:00"),
                Logs.Basal(441302, "2026-05-15T11:00:00"))}}], "clockChanges": []}
            """);

        var result = await fixture.RunAsync(new SyncRequest { From = Utc(2026, 5, 15, 0, 0, 0), To = Utc(2026, 5, 16, 0, 0, 0) });

        result.Success.Should().BeTrue();
        fixture.Publisher.TempBasalsKept.Should().ContainSingle().Which!.Should().BeEquivalentTo(
            fixture.Publisher.TempBasals.Select(b => b.LegacyId));
        fixture.Publisher.TempBasalsReconciled.Should().Equal(true);
    }

    [Fact]
    public async Task A_range_holds_the_span_that_starts_at_its_first_instant()
    {
        var fixture = new Fixture(pumpLogsJson: PumpLogsOf(
            Logs.Basal(441300, "2026-05-14T19:59:59"), Logs.Basal(441301, "2026-05-14T20:00:00"), Logs.Basal(441302, "2026-05-16T10:00:00")));

        await fixture.RunAsync(new SyncRequest { From = Utc(2026, 5, 15, 0, 0, 0), To = Utc(2026, 5, 15, 12, 0, 0) });

        fixture.Publisher.TempBasals.Select(span => span.StartTimestamp).Should().Equal(Utc(2026, 5, 15, 0, 0, 0));
    }

    [Fact]
    public async Task An_ordinary_sync_that_moves_stored_spans_keeps_the_length_of_the_newest_alone()
    {
        var fixture = SetBackWithABolus();

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        fixture.Publisher.RedatedTempBasals.Should().NotBeEmpty();
        fixture.Publisher.TempBasalsKeepLengthOf.Should().ContainSingle().Which.Should().Equal("tandem_basal_441314");
    }

    private static Fixture HourlyBasals(string newestEvent = "2026-05-15T12:30:00") => new(
        PumperUpTo(newestEvent),
        TandemPumpLogJson.PumpLogs(
            [Logs.Basal(441300, "2026-05-15T10:00:00"), Logs.Basal(441301, "2026-05-15T11:00:00"), Logs.Basal(441302, "2026-05-15T12:00:00")], []));

    [Fact]
    public async Task A_sync_gives_every_stored_span_its_end_but_the_newest_before_it_publishes()
    {
        var fixture = HourlyBasals();

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        fixture.Publisher.TempBasals.Select(span => span.PumpRecordId).Should().Equal("441300", "441301", "441302");
        fixture.Publisher.CorrectedTempBasals.Select(corrected => (corrected.Span.LegacyId, corrected.Span.EndTimestamp, corrected.Span.Rate, corrected.PublishedBefore))
            .Should().Equal(
                ("tandem_basal_441300", fixture.Publisher.TempBasals[1].StartTimestamp, null, 0),
                ("tandem_basal_441301", fixture.Publisher.TempBasals[2].StartTimestamp, null, 0));
    }

    [Fact]
    public async Task A_sync_that_cannot_give_the_stored_spans_their_ends_publishes_and_fails()
    {
        var fixture = HourlyBasals();
        fixture.Publisher.FailCorrections = true;

        var result = await fixture.RunAsync();

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains("TempBasals publish failed"));
        fixture.Publisher.TempBasals.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_recorrection_gives_the_ends_as_it_moves_the_spans_and_not_a_second_time()
    {
        var fixture = HourlyBasals();

        await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 5, 15, 0, 0, 0), Utc(2026, 5, 16, 0, 0, 0)));

        fixture.Publisher.RedatedTempBasals.Should().HaveCount(3);
        fixture.Publisher.CorrectedTempBasals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_recorrection_keeps_the_length_of_the_span_the_end_of_its_read_closed()
    {
        var fixture = HourlyBasals();

        await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 5, 14, 0, 0, 0), Utc(2026, 5, 16, 0, 0, 0)));

        fixture.Publisher.TempBasalsKeepLengthOf.Should().ContainSingle().Which.Should().Equal("tandem_basal_441302");
    }

    [Fact]
    public async Task A_recorrection_of_a_log_with_no_basal_span_moves_nothing_and_does_not_fail()
    {
        var fixture = new Fixture(pumpLogsJson: $$"""
            {"events": [{{Logs.Cgm(441300, "2026-05-14T01:00:00", "2026-05-14T01:00:00", 120)}}], "clockChanges": []}
            """);

        var result = await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 5, 14, 0, 0, 0), Utc(2026, 5, 15, 0, 0, 0)));

        result.Success.Should().BeTrue();
        fixture.Publisher.RedatedTempBasals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_recorrection_over_a_log_with_no_clock_change_still_moves_the_stored_records()
    {
        var fixture = new Fixture();

        var result = await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 5, 14, 0, 0, 0), Utc(2026, 5, 19, 0, 0, 0)));

        result.Success.Should().BeTrue();
        fixture.Publisher.RedatedTempBasals.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_window_whose_basal_spans_all_lie_in_the_padded_days_counts_the_temp_basals_it_checked_as_none()
    {
        var fixture = new Fixture();

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 5, 15, 0, 0, 0),
            To = Utc(2026, 5, 16, 0, 0, 0),
            DataTypes = [SyncDataType.TempBasals],
        });

        result.Success.Should().BeTrue();
        fixture.Publisher.TempBasals.Should().BeEmpty();
        result.ItemsSynced[SyncDataType.TempBasals].Should().Be(0);
    }

    [Fact]
    public async Task A_sync_with_no_clock_change_publishes_the_spans_in_one_batch_and_moves_nothing_stored()
    {
        var fixture = new Fixture();

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        fixture.Publisher.TempBasals.Should().HaveCountGreaterThan(1);
        fixture.Publisher.TempBasalBatches.Should().ContainSingle().Which.Should().Equal(fixture.Publisher.TempBasals);
        fixture.Publisher.RedatedTempBasals.Should().BeEmpty();
        fixture.Publisher.RedatedBolusCalculations.Should().BeEmpty();
    }

    /// <summary>A pump in New York whose range runs from <paramref name="first"/> to <paramref name="newest"/>, read at <paramref name="now"/>.</summary>
    private static Fixture InNewYork(string first, string newest, DateTimeOffset now, IEnumerable<string> events, string set) =>
        new(
            pumperJson: PumperJson.Replace("2026-05-18T10:19:55", newest, StringComparison.Ordinal)
                .Replace("2026-05-14T00:01:00", first, StringComparison.Ordinal),
            pumpLogsJson: $$"""{"events": [{{string.Join(",", events)}}], "clockChanges": [{{set}}]}""",
            clock: new FakeTimeProvider(now),
            timeZoneId: "America/New_York");

    [Fact]
    public async Task A_sync_reads_a_set_back_the_evening_before_daylight_saving_ends_as_the_zones_change()
    {
        var fixture = InNewYork("2026-10-01T00:00:00", "2026-11-02T13:00:00", new DateTimeOffset(2026, 11, 3, 12, 0, 0, TimeSpan.Zero),
            [
                Logs.Basal(100, "2026-10-10T12:00:00"), Logs.Basal(101, "2026-10-31T21:50:00"), Logs.Basal(103, "2026-10-31T21:05:00"),
                Logs.Basal(104, "2026-11-01T00:59:00"), Logs.Basal(105, "2026-11-01T01:30:00"), Logs.Basal(106, "2026-11-02T12:00:00"),
            ],
            Logs.Event(13, 102, "2026-10-31T22:00:00", """{"timePrior": 79200000, "timeAfter": 75600000}"""));

        var result = await fixture.RunAsync(new SyncRequest { From = Utc(2026, 10, 1, 0, 0, 0) });

        result.Success.Should().BeTrue();
        fixture.Publisher.TempBasals.Select(b => (b.StartTimestamp, b.UtcOffset)).Should().Equal(
            (Utc(2026, 10, 10, 16, 0, 0), -240),
            (Utc(2026, 11, 1, 1, 50, 0), -240),
            (Utc(2026, 11, 1, 2, 5, 0), -300),
            (Utc(2026, 11, 1, 5, 59, 0), -300),
            (Utc(2026, 11, 1, 6, 30, 0), -300),
            (Utc(2026, 11, 2, 17, 0, 0), -300));
    }

    [Fact]
    public async Task A_sync_that_starts_after_a_set_back_the_evening_before_daylight_saving_ends_reads_it_as_the_zones_change()
    {
        var fixture = InNewYork("2025-03-01T00:00:00", "2026-11-01T12:00:00", new DateTimeOffset(2026, 11, 1, 18, 0, 0, TimeSpan.Zero),
            [Logs.Basal(403, "2026-11-01T00:30:00"), Logs.Basal(404, "2026-11-01T01:30:00"), Logs.Basal(405, "2026-11-01T12:00:00")],
            string.Join(",",
                Logs.Event(14, 10, "2008-01-01T00:05:00", """{"datePrior": 0, "dateAfter": 6269}"""),
                Logs.Event(13, 11, "2025-03-01T00:05:30", """{"timePrior": 330000, "timeAfter": 32400000}"""),
                Logs.Event(13, 402, "2026-10-31T22:00:00", """{"timePrior": 79200000, "timeAfter": 75600000}""")));

        var result = await fixture.RunAsync(new SyncRequest { From = Utc(2026, 11, 1, 4, 0, 0) });

        result.Success.Should().BeTrue();
        fixture.Publisher.TempBasals.Select(b => (b.StartTimestamp, b.UtcOffset)).Should().Equal(
            (Utc(2026, 11, 1, 5, 30, 0), -300),
            (Utc(2026, 11, 1, 6, 30, 0), -300),
            (Utc(2026, 11, 1, 17, 0, 0), -300));
    }

    [Fact]
    public async Task A_sync_reads_a_set_forward_the_evening_before_daylight_saving_begins_as_the_zones_change()
    {
        var fixture = InNewYork("2027-02-01T00:00:00", "2027-03-15T13:00:00", new DateTimeOffset(2027, 3, 16, 12, 0, 0, TimeSpan.Zero),
            [
                Logs.Basal(200, "2027-02-20T12:00:00"), Logs.Basal(202, "2027-03-13T23:30:00"), Logs.Basal(203, "2027-03-14T02:30:00"),
                Logs.Basal(204, "2027-03-14T03:30:00"), Logs.Basal(205, "2027-03-15T12:00:00"),
            ],
            Logs.Event(13, 201, "2027-03-13T22:00:00", """{"timePrior": 79200000, "timeAfter": 82800000}"""));

        var result = await fixture.RunAsync(new SyncRequest { From = Utc(2027, 2, 1, 0, 0, 0) });

        result.Success.Should().BeTrue();
        fixture.Publisher.TempBasals.Select(b => (b.StartTimestamp, b.UtcOffset)).Should().Equal(
            (Utc(2027, 2, 20, 17, 0, 0), -300),
            (Utc(2027, 3, 14, 3, 30, 0), -240),
            (Utc(2027, 3, 14, 6, 30, 0), -240),
            (Utc(2027, 3, 14, 7, 30, 0), -240),
            (Utc(2027, 3, 15, 16, 0, 0), -240));
    }

    private static Fixture SixtyFourDaysAhead()
    {
        var events = string.Join(",", Logs.Basal(236029, "2026-10-25T08:00:00"), Logs.Basal(251197, "2026-10-28T21:51:00"),
            Logs.Basal(251230, "2026-12-31T21:56:00"), Logs.Basal(265374, "2027-01-04T19:48:00"),
            Logs.Basal(265409, "2026-11-01T19:05:00"), Logs.Basal(391622, "2026-12-04T06:00:00"));
        var sets = string.Join(",",
            Logs.Event(14, 251212, "2026-10-28T21:53:10", """{"datePrior": 6875, "dateAfter": 6939}"""),
            Logs.Event(13, 251213, "2026-12-31T21:53:28", """{"timePrior": 78808075, "timeAfter": 78660000}"""),
            Logs.Event(14, 265385, "2027-01-04T19:52:00", """{"datePrior": 6943, "dateAfter": 6879}"""),
            Logs.Event(13, 265386, "2026-11-01T19:52:00", """{"timePrior": 71520000, "timeAfter": 68105073}"""));
        return new Fixture(pumpLogsJson: $$"""{"events": [{{events}}], "clockChanges": [{{sets}}]}""", timeZoneId: "America/New_York");
    }

    [Fact]
    public async Task A_history_read_also_reads_the_pump_dates_a_stretch_was_logged_under_with_its_date_set_wrong()
    {
        var fixture = SixtyFourDaysAhead();
        var windows = new List<TandemWindowRead>();

        var history = await fixture.ReadHistoryAsync([(new DateOnly(2026, 10, 25), new DateOnly(2026, 12, 4))], windows.Add);

        history!.PumpDates.Should().Equal(
            (new DateOnly(2026, 10, 25), new DateOnly(2026, 12, 4)), (new DateOnly(2026, 12, 30), new DateOnly(2027, 1, 5)));
        windows.Should().Contain(new TandemWindowRead(new DateOnly(2026, 12, 30), new DateOnly(2027, 1, 5), 2));
        windows.Sum(window => window.Events).Should().Be(6);
        var block = history.Events.Single(e => e.SeqNum == 251230);
        history.Clock.ToUtc(block).Should().Be(new DateTime(2026, 10, 29, 1, 59, 5, 73, DateTimeKind.Utc));
        fixture.Requests.Should().OnlyContain(request =>
            request.Authorization == "Bearer fake-token"
            && (request.Path == "/api/reports/bff/pumper/pumper-1"
                || request.Path.StartsWith("/api/reports/bff/pump-logs/e2e-device-assignment-id?pumperId=pumper-1&")));
    }

    [Fact]
    public async Task A_history_read_also_reads_the_earlier_pump_dates_of_a_stretch_logged_with_its_date_set_back()
    {
        var fixture = new Fixture(pumpLogsJson: TandemPumpLogJson.PumpLogs(
            [Logs.Basal(101, "2026-11-10T08:00:00"), Logs.Basal(103, "2026-10-12T08:00:00"), Logs.Basal(105, "2026-11-13T13:00:00")],
            [
                Logs.Event(14, 102, "2026-11-10T12:00:00", """{"datePrior": 6888, "dateAfter": 6858}"""),
                Logs.Event(14, 104, "2026-10-14T12:00:00", """{"datePrior": 6861, "dateAfter": 6891}"""),
            ]));

        var history = await fixture.ReadHistoryAsync([(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30))], _ => { });

        var block = history!.Events.Should().ContainSingle(e => e.SeqNum == 103).Subject;
        history.Clock.ToUtc(block).Should().Be(Utc(2026, 11, 11, 12, 0, 0));
    }

    [Fact]
    public async Task A_history_read_holds_each_event_once_when_a_wrong_date_overlaps_the_dates_asked_for()
    {
        var fixture = new Fixture(pumpLogsJson: TandemPumpLogJson.PumpLogs(
            [
                Logs.Basal(101, "2026-11-10T08:00:00"), Logs.Basal(103, "2026-11-13T13:00:00"),
                Logs.Basal(105, "2026-11-12T13:00:00"), Logs.Basal(106, "2026-11-12T14:00:00"),
            ],
            [
                Logs.Event(14, 102, "2026-11-10T12:00:00", """{"datePrior": 6888, "dateAfter": 6891}"""),
                Logs.Event(14, 104, "2026-11-15T12:00:00", """{"datePrior": 6893, "dateAfter": 6890}"""),
            ]));

        var history = await fixture.ReadHistoryAsync([(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 12))], _ => { });

        history!.Events.Select(e => e.SeqNum).Should().BeEquivalentTo([101u, 103u, 105u, 106u]);
    }

    [Fact]
    public async Task Pump_dates_already_asked_for_are_not_read_again_for_a_stretch_logged_under_them()
    {
        var fixture = SixtyFourDaysAhead();
        var windows = new List<TandemWindowRead>();
        (DateOnly, DateOnly)[] asked =
            [(new DateOnly(2026, 10, 25), new DateOnly(2026, 12, 4)), (new DateOnly(2026, 12, 30), new DateOnly(2027, 1, 5))];

        var history = await fixture.ReadHistoryAsync(asked, windows.Add);

        history!.PumpDates.Should().Equal(asked);
        windows.Where(window => window.From == new DateOnly(2026, 12, 30)).Should().ContainSingle();
        history.Events.Should().ContainSingle(e => e.SeqNum == 251230);
    }

    private static DateTime Utc(int y, int mo, int d, int h, int mi, int s) =>
        new(y, mo, d, h, mi, s, DateTimeKind.Utc);

    private sealed record CapturedRequest(string Path, string? Authorization, string? Origin, string? Referer, string? Server);

    /// <param name="leavesUnanswered">The part of a pump-logs request that is not answered.</param>
    /// <param name="unansweredWith">The status such a request is refused with, or <c>null</c> when it gets an empty body.</param>
    /// <param name="servesEveryWindow">
    ///     Whether the pump-logs payload is served whole however narrow the requested window is.
    ///     The real endpoint returns only the events inside it, so a test that asserts on what a
    ///     window published needs the default; the paging test wants the same events served twice.
    /// </param>
    /// <param name="responses">The body served for each path fragment.</param>
    /// <param name="requests">Where each request is recorded.</param>
    /// <param name="timesOutOn">A path fragment whose request times out.</param>
    /// <param name="cancelsOnTimeout">Cancelled when that request times out.</param>
    /// <param name="honoursEventCodes">
    ///     Whether a pump-logs request that names <c>eventCodes</c> gets only those events, as an endpoint
    ///     that honours the filter would serve them.
    /// </param>
    private sealed class CapturingHandler(
        Dictionary<string, string> responses, List<CapturedRequest> requests,
        bool servesEveryWindow = false,
        string? timesOutOn = null,
        CancellationTokenSource? cancelsOnTimeout = null,
        bool honoursEventCodes = false,
        string? leavesUnanswered = null,
        HttpStatusCode? unansweredWith = null,
        Action? beforeAnswer = null)
        : HttpMessageHandler
    {
        public bool AnswersEveryWindow { get; set; }

        /// <summary>Answers a request in place of the bodies, or throws, or leaves it to them with <c>null</c>.</summary>
        public Func<string, HttpResponseMessage?>? Answers { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            var pathAndQuery = request.RequestUri?.PathAndQuery ?? string.Empty;
            requests.Add(new CapturedRequest(
                pathAndQuery,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("Origin", out var origin) ? origin.First() : null,
                request.Headers.TryGetValues("Referer", out var referer) ? referer.First() : null,
                request.RequestUri?.GetLeftPart(UriPartial.Authority)));

            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (Answers?.Invoke(pathAndQuery) is { } answer)
                return answer;
            if (timesOutOn is not null && path.Contains(timesOutOn, StringComparison.OrdinalIgnoreCase))
            {
                cancelsOnTimeout?.Cancel();
                throw new TaskCanceledException("The request timed out.");
            }

            foreach (var (key, json) in responses)
                if (path.Contains(key, StringComparison.OrdinalIgnoreCase))
                {
                    if (leavesUnanswered is not null && !AnswersEveryWindow && key.Contains("pump-logs", StringComparison.Ordinal)
                        && pathAndQuery.Contains(leavesUnanswered, StringComparison.Ordinal))
                    {
                        if (beforeAnswer is null)
                            return new HttpResponseMessage(unansweredWith ?? HttpStatusCode.OK)
                            {
                                Content = new StringContent(
                                    unansweredWith is null or HttpStatusCode.OK ? "null" : """{"message": "refused"}""", Encoding.UTF8, "application/json"),
                            };

                        beforeAnswer();
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var body = key.Contains("pump-logs", StringComparison.Ordinal) && !servesEveryWindow
                        ? WithinWindow(json, pathAndQuery)
                        : json;
                    if (honoursEventCodes && key.Contains("pump-logs", StringComparison.Ordinal))
                        body = OfCodes(body, pathAndQuery);

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json"),
                    };
                }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        /// <summary>
        /// The payload's events that fall inside the query's window, compared on the pump's own
        /// naive clock — the basis both the events' pumpDateTime and the query's dates are written on.
        /// </summary>
        private static string WithinWindow(string json, string pathAndQuery)
        {
            var from = QueryDate(pathAndQuery, "startDate");
            var to = QueryDate(pathAndQuery, "endDate");
            if (from is null || to is null)
                return json;

            var payload = JsonNode.Parse(json)!;
            var kept = new JsonArray();
            foreach (var node in payload["events"]!.AsArray().ToList())
            {
                var at = DateTime.Parse(
                    node!["pumpDateTime"]!.GetValue<string>(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                if (at >= from && at <= to)
                    kept.Add(node.DeepClone());
            }

            payload["events"] = kept;
            return payload.ToJsonString();
        }

        /// <summary>The payload's events whose code the query's <c>eventCodes</c> names, or all of them when it names none.</summary>
        private static string OfCodes(string json, string pathAndQuery)
        {
            var codes = QueryValue(pathAndQuery, "eventCodes")?
                .Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet();
            if (codes is not { Count: > 0 })
                return json;

            var payload = JsonNode.Parse(json)!;
            payload["events"] = new JsonArray([.. payload["events"]!.AsArray()
                .Where(node => codes.Contains(node!["eventCode"]!.GetValue<int>()))
                .Select(node => node!.DeepClone())]);
            return payload.ToJsonString();
        }

        private static DateTime? QueryDate(string pathAndQuery, string key)
        {
            var value = QueryValue(pathAndQuery, key);

            return DateTime.TryParse(
                value, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed
                : null;
        }

        private static string? QueryValue(string pathAndQuery, string key) =>
            pathAndQuery
                .Split('?', 2).Last()
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(pair => pair.Split('=', 2))
                .Where(pair => pair.Length == 2 && pair[0] == key)
                .Select(pair => Uri.UnescapeDataString(pair[1]))
                .FirstOrDefault();
    }

    [Fact]
    public async Task ASessionThatNamesNoPumperSaysTandemCouldNotBeSignedInTo()
    {
        var result = await new Fixture(namesPumper: false).RunAsync();

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    /// <summary>Skips the real OIDC dance, mirroring upstream's <c>_fake_login</c>.</summary>
    private sealed class FakeTandemAuthTokenProvider(bool namesPumper) : TandemAuthTokenProvider(
        new HttpClient(),
        new ConnectorTokenCache(TimeProvider.System),
        new ConnectorServerResolver<TandemConnectorConfiguration>(null, null, null),
        ResolvedTenant.Accessor(),
        NullLogger<TandemAuthTokenProvider>.Instance,
        Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System)
    {
        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)>
            AcquireTokenAsync(TandemConnectorConfiguration config, CancellationToken cancellationToken) =>
            Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>((
                "fake-token",
                DateTime.UtcNow.AddHours(1),
                namesPumper
                    ? new Dictionary<string, string> { [PumperIdKey] = "pumper-1", [AccountIdKey] = "account-1" }
                    : new Dictionary<string, string>()));
    }

    /// <summary>Records every published record; the Nocturne analog of upstream's FakeNightscout.</summary>
    private sealed class RecordingPublisher(DateTime? latestEntry, DateTime? latestTreatment)
        : IConnectorPublisher, IGlucosePublisher, ITreatmentPublisher, IDevicePublisher, IMetadataPublisher
    {
        public List<SensorGlucose> SensorGlucoses { get; } = [];
        public List<Bolus> Boluses { get; } = [];
        public List<CarbIntake> CarbIntakes { get; } = [];
        public List<BolusCalculation> BolusCalculations { get; } = [];
        public List<TempBasal> TempBasals { get; } = [];
        public List<List<TempBasal>> TempBasalBatches { get; } = [];

        /// <summary>The ids each batch of <see cref="TempBasalBatches"/> was told to keep besides its own.</summary>
        public List<IReadOnlySet<string>?> TempBasalsKept { get; } = [];

        /// <summary>The store refuses a glucose batch that holds a reading from before this time.</summary>
        public DateTime? FailGlucoseBefore { get; set; }

        public List<TempBasal> RedatedTempBasals { get; } = [];
        public List<BolusCalculation> RedatedBolusCalculations { get; } = [];
        public List<DeviceEvent> DeviceEvents { get; } = [];
        public List<DeviceStatus> DeviceStatuses { get; } = [];
        public List<StateSpan> StateSpans { get; } = [];
        public List<SystemEvent> SystemEvents { get; } = [];
        public List<Profile> Profiles { get; } = [];
        public bool FailProfiles { get; set; }
        public bool FailRedates { get; set; }

        /// <summary>Whether the stored watermarks move to the newest record published, as the store's do.</summary>
        public bool FollowsPublishes { get; init; }
        public bool GlucoseWatermarkFails { get; init; }

        /// <summary>A glucose and treatment record stored with a clock that ran ahead.</summary>
        public DateTime? Misdated { get; init; }

        /// <summary>The newest of <paramref name="stored"/> and <see cref="Misdated"/> the store reads under <paramref name="notAfter"/>.</summary>
        private DateTime? Latest(DateTime? stored, DateTime notAfter) =>
            new[] { stored, Misdated }.Where(at => at <= notAfter).Max();

        public DateTime? NewestTreatment =>
            Boluses.Select(r => r.Timestamp)
                .Concat(CarbIntakes.Select(r => r.Timestamp))
                .Concat(BolusCalculations.Select(r => r.Timestamp))
                .Select(t => (DateTime?)t).Max();

        public bool PublishedAnything =>
            SensorGlucoses.Count + Boluses.Count + CarbIntakes.Count + BolusCalculations.Count +
            TempBasals.Count + DeviceEvents.Count + DeviceStatuses.Count + StateSpans.Count +
            SystemEvents.Count + Profiles.Count > 0;

        public bool IsAvailable => true;
        public IConnectorStateStore State { get; init; } = new InMemoryConnectorStateStore();
        public IUnreadRecordKeeper Unread { get; } = new InMemoryUnreadRecordKeeper();
        public IGlucosePublisher Glucose => this;
        public ITreatmentPublisher Treatments => this;
        public IDevicePublisher Device => this;
        public IMetadataPublisher Metadata => this;
        public ICopiedRecords Copied { get; } = new NothingCopied();
        public int SkippedDeleted => 0;

        public int Refused => 0;
        public int HeldByAnotherSource => 0;

        private static Task<bool> Record<T>(List<T> sink, IEnumerable<T> records)
        {
            sink.AddRange(records);
            return Task.FromResult(true);
        }

        public Task<bool> PublishEntriesAsync(IEnumerable<Entry> entries, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<int?> PublishRecentEntriesAsync(IEnumerable<Entry> entries, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult<int?>(0);
        public Task<IReadOnlyDictionary<string, DateTime>> GetStoredEntryIdsAsync(string source, DateTime from, DateTime to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, DateTime>>(new Dictionary<string, DateTime>());
        public Task<IReadOnlyList<DateTime>> GetHeldSensorGlucoseTimesAsync(string source, DateTime from, DateTime to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DateTime>>([]);
        public Task<HeldLegacyIds> GetHeldSensorGlucoseIdsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default) =>
            Task.FromResult(HeldLegacyIds.None);
        public Task<int> DeleteSensorGlucoseAsync(string source, IReadOnlySet<string> legacyIds, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(0);
        public Task<int> DeleteEntriesAsync(string source, IReadOnlySet<string> legacyIds, CancellationToken ct = default) =>
            Task.FromResult(0);
        public Task<bool> PublishSensorGlucoseAsync(IEnumerable<SensorGlucose> records, string source, WriteOrigin origin, CancellationToken ct = default) =>
            records.Any(r => r.Timestamp < FailGlucoseBefore) ? Task.FromResult(false) : Record(SensorGlucoses, records);
        public Task<DateTime?> GetLatestEntryTimestampAsync(string source, DateTime notAfter, CancellationToken ct = default) =>
            GlucoseWatermarkFails ? Task.FromException<DateTime?>(new HttpRequestException("watermark store down")) :
            Task.FromResult(Latest(FollowsPublishes && SensorGlucoses.Count > 0
                ? SensorGlucoses.Max(r => r.Timestamp)
                : latestEntry, notAfter));
        public Task<DateTime?> GetLatestSensorGlucoseTimestampAsync(string source, DateTime notAfter, CancellationToken ct = default) =>
            Task.FromResult(latestEntry);

        public Task<bool> PublishTreatmentsAsync(IEnumerable<Treatment> treatments, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Action? BeforeBoluses { get; set; }
        public Task<bool> PublishBolusesAsync(IEnumerable<Bolus> records, string source, WriteOrigin origin, CancellationToken ct = default)
        {
            BeforeBoluses?.Invoke();
            return Record(Boluses, records);
        }
        public Task<bool> PublishCarbIntakesAsync(IEnumerable<CarbIntake> records, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Record(CarbIntakes, records);
        public Task<bool> PublishBGChecksAsync(IEnumerable<BGCheck> records, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<bool> PublishBolusCalculationsAsync(IEnumerable<BolusCalculation> records, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Record(BolusCalculations, records);
        public Task<bool> PublishTempBasalsAsync(
            IEnumerable<TempBasal> records, string source, WriteOrigin origin, CancellationToken ct = default, IReadOnlySet<string>? kept = null, bool reconcile = true,
            Func<string, SourcePosition?>? positionOf = null, bool scheduleAsRead = false)
        {
            TempBasalsKept.Add(kept);
            TempBasalsPositionOf.Add(positionOf);
            TempBasalsReconciled.Add(reconcile);
            TempBasalBatches.Add([.. records]);
            return Record(TempBasals, TempBasalBatches[^1]);
        }
        public Task<bool> CompleteTempBasalsAsync(
            IEnumerable<TempBasal> records, string source, WriteOrigin origin, CancellationToken ct = default,
            DateTime? resumedAt = null) =>
            Task.FromResult(true);
        public List<bool> TempBasalsReconciled { get; } = [];
        public List<Func<string, SourcePosition?>?> TempBasalsPositionOf { get; } = [];
        public List<IReadOnlySet<string>?> TempBasalsKeepLengthOf { get; } = [];
        public List<Bolus> RedatedBoluses { get; } = [];
        public List<CarbIntake> RedatedCarbIntakes { get; } = [];
        public List<BGCheck> RedatedBGChecks { get; } = [];
        public List<DeviceEvent> RedatedDeviceEvents { get; } = [];

        public Task<bool> RedateTempBasalsAsync(
            IEnumerable<TempBasal> records, string source, CancellationToken ct = default, IReadOnlySet<string>? keepLengthOf = null, IReadOnlyDictionary<string, DateTime>? movesFrom = null)
        {
            TempBasalsKeepLengthOf.Add(keepLengthOf);
            return FailRedates ? Task.FromResult(false) : Record(RedatedTempBasals, records);
        }

        public Task<bool> RedateBolusesAsync(IEnumerable<Bolus> records, string source, CancellationToken ct = default) =>
            FailRedates ? Task.FromResult(false) : Record(RedatedBoluses, records);
        public Task<bool> RedateCarbIntakesAsync(IEnumerable<CarbIntake> records, string source, CancellationToken ct = default) =>
            FailRedates ? Task.FromResult(false) : Record(RedatedCarbIntakes, records);
        public Task<bool> RedateBasalInjectionsAsync(IEnumerable<BasalInjection> records, string source, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task<bool> RedateBGChecksAsync(IEnumerable<BGCheck> records, string source, CancellationToken ct = default) =>
            FailRedates ? Task.FromResult(false) : Record(RedatedBGChecks, records);
        public Task<bool> RecordAidConfigurationAsync(Settings document, string source, CancellationToken ct = default) => Task.FromResult(true);

        public Task<bool> RedateDeviceEventsAsync(IEnumerable<DeviceEvent> records, string source, CancellationToken ct = default) =>
            FailRedates ? Task.FromResult(false) : Record(RedatedDeviceEvents, records);
        public List<PumpSnapshot> RedatedPumpSnapshots { get; } = [];
        public Task<bool> RedatePumpSnapshotsAsync(IEnumerable<PumpSnapshot> records, string source, CancellationToken ct = default) =>
            FailRedates ? Task.FromResult(false) : Record(RedatedPumpSnapshots, records);
        public Task<bool> RedateBolusCalculationsAsync(IEnumerable<BolusCalculation> records, string source, CancellationToken ct = default) =>
            FailRedates ? Task.FromResult(false) : Record(RedatedBolusCalculations, records);
        public Task<bool> PublishBasalInjectionsAsync(IEnumerable<BasalInjection> records, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<DateTime?> GetLatestTreatmentTimestampAsync(string source, DateTime notAfter, CancellationToken ct = default) =>
            Task.FromResult(Latest(FollowsPublishes && NewestTreatment is { } newest ? newest : latestTreatment, notAfter));
        public Task<DateTime?> GetLatestTreatmentTimestampAsync(SyncDataType type, string source, DateTime notAfter, CancellationToken ct = default) =>
            Task.FromResult(type == SyncDataType.TempBasals
                ? TempBasals.Select(span => (DateTime?)span.StartTimestamp).Where(at => at <= notAfter).Max()
                : Latest(latestTreatment, notAfter));
        public Task<DateTime?> GetMovedTreatmentPointAsync(SyncDataType? type, string source, CancellationToken ct = default) =>
            Task.FromResult<DateTime?>(null);

        public Task<IReadOnlyList<StoredTreatmentKey>> GetOpenSpanTreatmentsAsync(string source, StoredTreatmentKey? after, int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StoredTreatmentKey>>([]);

        public Task<IReadOnlyList<StoredTreatmentKey>> GetClosedSpanTreatmentsAsync(string source, DateTime from, DateTime before, StoredTreatmentKey? after, int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StoredTreatmentKey>>([]);

        public Task<IReadOnlyDictionary<string, DateTime>> GetStoredTreatmentIdsAsync(string source, DateTime from, DateTime to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, DateTime>>(new Dictionary<string, DateTime>());

        public Task<IReadOnlyDictionary<Treatment, StoredTreatmentKey>> GetKeptDosesAsync(string source, IReadOnlyCollection<Treatment> treatments, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<Treatment, StoredTreatmentKey>>(new Dictionary<Treatment, StoredTreatmentKey>());

        public Task<int> ReturnFoodsAsync(string source, bool complete, CancellationToken ct = default) => Task.FromResult(0);
        public Task<IReadOnlyDictionary<string, CarbIntake>> GetStoredCarbIntakesAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, CarbIntake>>(new Dictionary<string, CarbIntake>());

        public Task<IReadOnlyDictionary<string, Bolus>> GetStoredBolusesAsync(string source, IReadOnlyCollection<string> legacyIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, Bolus>>(
                Boluses.Where(bolus => legacyIds.Contains(bolus.LegacyId)).GroupBy(bolus => bolus.LegacyId!)
                    .ToDictionary(rows => rows.Key, rows => rows.Last()));

        public Task<IReadOnlyList<Bolus>> GetStoredBolusesAsync(string source, DateTime from, DateTime to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Bolus>>([]);

        public Task<IReadOnlyDictionary<string, BasalInjection>> GetStoredBasalInjectionsAsync(string source, IReadOnlyCollection<string> legacyIds, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<BasalInjection>> GetStoredBasalInjectionsAsync(string source, DateTime from, DateTime to, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<int> ReplaceChangedBasalInjectionsAsync(IReadOnlyList<ChangedRecord<BasalInjection>> changes, string source, WriteOrigin origin, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<DeletedCarbs>> GetDeletedCarbIntakesAsync(string source, DateTime from, DateTime to, TimeSpan sameMeal, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<HeldLegacyIds> GetHeldCarbIntakeIdsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<CarbIntake>> GetStoredCarbIntakesAsync(string source, DateTime from, DateTime to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CarbIntake>>([]);

        public Task<int> ReplaceChangedBolusesAsync(IReadOnlyList<ChangedRecord<Bolus>> changes, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(0);

        public Task<int> ReplaceChangedCarbIntakesAsync(IReadOnlyList<ChangedRecord<CarbIntake>> changes, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(0);

        public Task<int?> PublishRecentTreatmentsAsync(IEnumerable<Treatment> treatments, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult<int?>(0);

        public Task<int> DeleteTreatmentsAsync(string source, IReadOnlySet<string> legacyIds, CancellationToken ct = default) =>
            Task.FromResult(0);

        public Task<bool> PublishMealCarbsAsync(IEnumerable<CarbIntake> records, IReadOnlyList<MealEntry> entries, string source, WriteOrigin origin, CancellationToken ct = default) =>
            PublishCarbIntakesAsync(records, source, origin, ct);

        public Task<int> DeleteTempBasalsAsync(string source, IReadOnlySet<string> legacyIds, CancellationToken ct = default) =>
            Task.FromResult(0);

        public Task<int> DeleteUnchangedBolusesAsync(IReadOnlyList<Bolus> rows, string source, CancellationToken ct = default) =>
            Task.FromResult(0);
        public Task<int> DeleteUnchangedCarbIntakesAsync(IReadOnlyList<CarbIntake> rows, string source, CancellationToken ct = default) =>
            Task.FromResult(0);

        /// <summary>The spans whose stored rows were to take their rate and length, each with how many spans were published by then.</summary>
        public List<(TempBasal Span, int PublishedBefore)> CorrectedTempBasals { get; } = [];
        public bool FailCorrections { get; set; }

        public Task<int> CorrectTempBasalsAsync(IEnumerable<TempBasal> records, string source, WriteOrigin origin, CancellationToken ct = default)
        {
            if (FailCorrections)
                throw new ConnectorStoreUnavailableException("The store is down.", new InvalidOperationException());
            var corrected = records.ToList();
            CorrectedTempBasals.AddRange(corrected.Select(span => (span, TempBasals.Count)));
            return Task.FromResult(corrected.Count);
        }

        public Task<int> WithdrawTreatmentsAsync(SyncDataType type, string source, IReadOnlySet<string> keys, CancellationToken ct = default) =>
            Task.FromResult(0);

        public Task<int> DeleteBolusesAsync(string source, IReadOnlySet<string> legacyIds, CancellationToken ct = default) =>
            Task.FromResult(0);

        public Task<bool> PublishDeviceStatusAsync(IEnumerable<DeviceStatus> deviceStatuses, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Record(DeviceStatuses, deviceStatuses);
        public Task<int?> PublishRecentDeviceStatusAsync(IEnumerable<DeviceStatus> deviceStatuses, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult<int?>(0);
        public Task<bool> PublishDeviceEventsAsync(IEnumerable<DeviceEvent> records, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Record(DeviceEvents, records);
        public Task<IReadOnlyDictionary<string, DateTime>> GetStoredDeviceStatusIdsAsync(string source, DateTime from, DateTime to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, DateTime>>(new Dictionary<string, DateTime>());
        public Task<int> DeleteDeviceStatusesAsync(string source, IReadOnlySet<string> ids, CancellationToken ct = default) =>
            Task.FromResult(0);
        public Task<DateTime?> GetLatestDeviceStatusTimestampAsync(string source, DateTime notAfter, CancellationToken ct = default) =>
            Task.FromResult<DateTime?>(null);

        public Task<bool> PublishProfilesAsync(IEnumerable<Profile> profiles, string source, WriteOrigin origin, CancellationToken ct = default) =>
            FailProfiles ? Task.FromResult(false) : Record(Profiles, profiles);
        public Task<bool> HoldsProfileAsync(string source, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<IReadOnlyList<BasalSchedule>> GetStoredBasalSchedulesAsync(string source, IReadOnlyCollection<string> profileNames, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BasalSchedule>>([]);
        public Task<bool> PublishFoodAsync(IEnumerable<Food> foods, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<IReadOnlyList<ConnectorFoodEntry>?> PublishConnectorFoodEntriesAsync(IEnumerable<ConnectorFoodEntryImport> entries, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ConnectorFoodEntry>?>([]);
        public Task<IReadOnlyDictionary<string, string?>> GetTakenFoodEntryIdsAsync(string source, IReadOnlyCollection<string> externalEntryIds, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string>> GetMealNamesAsStoredAsync(IReadOnlyCollection<string> mealNames, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, StoredFoodEntry>> GetStoredFoodEntriesAsync(string source, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, StoredFoodEntry>>(new Dictionary<string, StoredFoodEntry>());
        public Task<IReadOnlyDictionary<string, string?>> GetLinkedCarbIntakesAsync(IReadOnlyCollection<string> externalEntryIds, string source, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?>());
        public Task<IReadOnlyList<ConnectorFoodEntry>> GetFoodEntriesByIdAsync(IReadOnlyCollection<string> externalEntryIds, string source, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ConnectorFoodEntry>>([]);
        public Task<IReadOnlyList<string>?> FindMissingConnectorFoodEntriesAsync(IEnumerable<string> presentExternalEntryIds, DateTimeOffset from, DateTimeOffset to, string source, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>?>([]);
        public Task<int> WithdrawConnectorFoodEntriesAsync(string source, IReadOnlySet<string> externalEntryIds, CancellationToken ct = default) =>
            Task.FromResult(0);

        public Task<int?> ReconcileConnectorFoodEntriesAsync(IEnumerable<string> presentExternalEntryIds, DateTimeOffset from, DateTimeOffset to, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult<int?>(0);
        public Task<bool> PublishActivityAsync(IEnumerable<Activity> activities, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<int?> PublishRecentActivityAsync(IEnumerable<Activity> activities, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult<int?>(0);
        public Task<IReadOnlyDictionary<string, DateTime>> GetStoredActivityIdsAsync(string source, DateTime from, DateTime to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, DateTime>>(new Dictionary<string, DateTime>());
        public Task<int> DeleteActivityAsync(string source, IReadOnlySet<string> ids, CancellationToken ct = default) =>
            Task.FromResult(0);
        public Task<bool> PublishStateSpansAsync(IEnumerable<StateSpan> stateSpans, string source, WriteOrigin origin, CancellationToken ct = default) =>
            FailStateSpans ? Task.FromResult(false) : Record(StateSpans, stateSpans);

        public bool FailStateSpans { get; set; }

        /// <summary>The open spans the store answers with, by id.</summary>
        public Dictionary<string, DateTime> OpenStateSpans { get; } = [];

        /// <summary>The categories each read of the open spans asked for.</summary>
        public List<StateSpanCategory> OpenStateSpanReads { get; } = [];

        public Task<IReadOnlyDictionary<string, DateTime>> GetOpenStateSpansAsync(string source, StateSpanCategory category, CancellationToken ct = default)
        {
            OpenStateSpanReads.Add(category);
            return Task.FromResult<IReadOnlyDictionary<string, DateTime>>(new Dictionary<string, DateTime>(OpenStateSpans));
        }
        public Task<int> WithdrawActivitiesAsync(string source, IReadOnlySet<string> ids, CancellationToken ct = default) =>
            Task.FromResult(0);
        public Task<int> WithdrawBodyWeightsAsync(string source, IReadOnlySet<string> ids, CancellationToken ct = default) =>
            Task.FromResult(0);
        public Task<int> WithdrawStepCountsAsync(string source, IReadOnlySet<string> ids, CancellationToken ct = default) =>
            Task.FromResult(0);
        public Task<int> WithdrawHeartRatesAsync(string source, IReadOnlySet<string> ids, CancellationToken ct = default) =>
            Task.FromResult(0);
        public Task<int> WithdrawSystemEventsAsync(string source, IReadOnlySet<string> ids, CancellationToken ct = default) =>
            Task.FromResult(0);
        public Task<int> WithdrawStateSpansAsync(string source, StateSpanCategory category, IReadOnlySet<string> originalIds, CancellationToken ct = default) =>
            Task.FromResult(0);

        public Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedAsync(IReadOnlyCollection<string> originalIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StateSpan>>([]);
        public Task<IReadOnlySet<string>> GetTakenStateSpanKeysAsync(IReadOnlyCollection<string> originalIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
        public Task<bool> PublishProfileActivationsAsync(IEnumerable<ProfileActivation> activations, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<bool> PublishSystemEventsAsync(IEnumerable<SystemEvent> systemEvents, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Record(SystemEvents, systemEvents);
        public Task<bool> PublishNotesAsync(IEnumerable<Note> records, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<MirroredRows?> MirrorPatientDevicesAsync(IReadOnlyList<PatientDevice> devices, IReadOnlyCollection<Guid> copiedBefore, string source, CancellationToken ct = default) =>
            Task.FromResult<MirroredRows?>(MirroredRows.None);
        public Task<MirroredRows?> MirrorPatientInsulinsAsync(IReadOnlyList<PatientInsulin> insulins, IReadOnlyCollection<Guid> copiedBefore, string source, CancellationToken ct = default) =>
            Task.FromResult<MirroredRows?>(MirroredRows.None);
        public Task<bool> HasPatientDevicesAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> HasPatientInsulinsAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> PublishPatientDevicesAsync(IEnumerable<PatientDevice> devices, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<bool> PublishBodyWeightsAsync(IEnumerable<BodyWeight> records, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<bool> PublishStepCountsAsync(IEnumerable<StepCount> records, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<bool> PublishHeartRatesAsync(IEnumerable<HeartRate> records, string source, WriteOrigin origin, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<bool> PublishSleepSessionsAsync(IEnumerable<SleepSession> records, string source, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<DateTime?> GetLatestActivityTimestampAsync(string source, DateTime notAfter, CancellationToken ct = default) =>
            Task.FromResult<DateTime?>(null);
        public Task<DateTime?> GetLatestStateSpanTimestampAsync(string source, DateTime notAfter, CancellationToken ct = default) =>
            Task.FromResult<DateTime?>(null);
    }

    /// <summary>
    /// Passes every call to <paramref name="inner"/> except the bare-key owner's, which it serves from
    /// <paramref name="inner"/> without the faults the tests set on it, so they reach the state a run can do without.
    /// </summary>
    private sealed class BareKeyOwnerSparedState(InMemoryConnectorStateStore inner) : IConnectorStateStore
    {
        public Task<IReadOnlyDictionary<string, DateTime>> ResumeAsync(string source, CancellationToken cancellationToken = default) =>
            inner.ResumeAsync(source, cancellationToken);

        public Task SetResumeAsync(string source, IReadOnlyDictionary<string, DateTime?> changes, CancellationToken cancellationToken = default) =>
            inner.SetResumeAsync(source, changes, cancellationToken);

        public Task<JsonNode?> VendorAsync(string source, string key, CancellationToken cancellationToken = default)
        {
            if (key != BareKeyOwner.StateKey)
                return inner.VendorAsync(source, key, cancellationToken);
            lock (inner.Vendor)
                return Task.FromResult(inner.Vendor.TryGetValue(key, out var value) ? value.DeepClone() : null);
        }

        public Task SetVendorAsync(string source, string key, JsonNode? value, CancellationToken cancellationToken = default)
        {
            if (key != BareKeyOwner.StateKey)
                return inner.SetVendorAsync(source, key, value, cancellationToken);
            lock (inner.Vendor)
                inner.Vendor[key] = value!.DeepClone();
            return Task.CompletedTask;
        }

        public Task ClearAsync(string source, ConnectorStateSlots slots, CancellationToken cancellationToken = default) =>
            inner.ClearAsync(source, slots, cancellationToken);
    }

    private sealed class Fixture
    {
        public RecordingPublisher Publisher { get; }
        public List<CapturedRequest> Requests { get; } = [];
        private readonly TandemConnectorService _service;
        private readonly TandemConnectorConfiguration _config;
        private readonly Dictionary<string, string> _responses;
        private readonly CancellationTokenSource? _cancellation;
        private readonly CapturingHandler _handler;

        /// <summary>The connector's state when the fixture's own publisher is used.</summary>
        public InMemoryConnectorStateStore State { get; }

        /// <summary>How many times a run wrote the zone in use.</summary>
        public int ZoneWrites { get; private set; }

        public Fixture(
            string? pumperJson = null,
            string pumpLogsJson = PumpLogsJson,
            DateTime? latestEntry = null,
            DateTime? latestTreatment = null,
            bool servesEveryWindow = false,
            TimeProvider? clock = null,
            bool namesPumper = true,
            string? timesOutOn = null,
            CancellationTokenSource? cancellation = null,
            Action<CancellationToken>? stateOnRead = null,
            Action<CancellationToken>? stateOnWrite = null,
            bool watermarksFollowPublishes = false,
            bool glucoseWatermarkFails = false,
            DateTime? misdated = null,
            IConnectorPublisher? publisher = null,
            double timezoneOffset = TimezoneOffsetHours,
            string? timeZoneId = null,
            ITherapySettingsResolver? therapySettings = null,
            ILogger<TandemConnectorService>? logger = null,
            ITimezoneTimelineService? timezoneTimeline = null,
            bool honoursEventCodes = false,
            bool ownerStateFaults = false,
            string? leavesUnanswered = null,
            string region = "US",
            string pumpSerialNumber = "11111111", // tconnectsync's "no serial chosen" sentinel
            bool ignoreZeroUnitBasal = false,
            SyncDataType[]? only = null,
            HttpStatusCode? unansweredWith = null,
            Action? beforeAnswer = null,
            bool nothingStored = false)
        {
            _cancellation = cancellation;
            // Default watermarks put the catch-up start just before the pump's available range so
            // the sync window is deterministic (no dependence on "now" via the initial-sync floor).
            if (!nothingStored)
            {
                latestEntry ??= Utc(2026, 5, 13, 0, 0, 0);
                latestTreatment ??= Utc(2026, 5, 13, 0, 0, 0);
            }

            _config = new TandemConnectorConfiguration
            {
                Email = "email@example.com",
                Password = "password",
                Region = region,
                PumpSerialNumber = pumpSerialNumber,
                IgnoreZeroUnitBasal = ignoreZeroUnitBasal,
                TimezoneOffset = timezoneOffset,
                TimeZoneId = timeZoneId,
            };
            if (only is not null)
                _config.Only(only);

            State = new InMemoryConnectorStateStore
            {
                BeforeRead = stateOnRead,
                BeforeWrite = stateOnWrite,
                OnWrite = key =>
                {
                    if (key == ConnectorTimeZone.VendorStateKey)
                        ZoneWrites++;
                },
            };
            Publisher = new RecordingPublisher(latestEntry, latestTreatment)
            {
                FollowsPublishes = watermarksFollowPublishes,
                GlucoseWatermarkFails = glucoseWatermarkFails,
                Misdated = misdated,
                State = ownerStateFaults ? State : new BareKeyOwnerSparedState(State),
            };
            _responses = new Dictionary<string, string>
            {
                ["/api/reports/bff/pumper/"] = pumperJson ?? PumperJson,
                ["/api/reports/bff/pump-logs/"] = pumpLogsJson,
            };
            _handler = new CapturingHandler(
                _responses, Requests, servesEveryWindow, timesOutOn, cancellation, honoursEventCodes, leavesUnanswered,
                unansweredWith, beforeAnswer);

            _service = new TandemConnectorService(
                new HttpClient(_handler),
                new ConnectorServerResolver<TandemConnectorConfiguration>(null, null, null),
                logger ?? NullLogger<TandemConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                new FakeTandemAuthTokenProvider(namesPumper),
                clock ?? TimeProvider.System,
                publisher ?? Publisher,
                therapySettings,
                timezoneTimeline);
        }


        /// <inheritdoc cref="CapturingHandler.Answers"/>
        public Func<string, HttpResponseMessage?> Answers
        {
            init => _handler.Answers = value;
        }

        public void ServePumpLogs(string pumpLogsJson) => _responses["/api/reports/bff/pump-logs/"] = pumpLogsJson;

        public void AnswerEveryWindow() => _handler.AnswersEveryWindow = true;

        public void SwitchOn(params SyncDataType[] types) => _config.Only(types);

        public void ServePumper(string pumperJson) => _responses["/api/reports/bff/pumper/"] = pumperJson;

        public Task<TandemPumpHistory?> ReadHistoryAsync(
            IReadOnlyList<(DateOnly From, DateOnly To)> pumpDates, Action<TandemWindowRead> windowRead) =>
            _service.ReadPumpHistoryAsync(_config, pumpDates, windowRead, CancellationToken.None);

        public Task<SyncResult> RunScheduledAsync() =>
            _service.SyncDataAsync(_config, _cancellation?.Token ?? CancellationToken.None);

        public Task<SyncResult> RunAsync(SyncRequest? request = null) =>
            _service.SyncDataAsync(request ?? new SyncRequest(), _config, _cancellation?.Token ?? CancellationToken.None);
    }
}
