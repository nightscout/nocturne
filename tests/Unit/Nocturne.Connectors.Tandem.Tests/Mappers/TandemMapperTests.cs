using System.Text.Json;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Tests.EventParser;
using Nocturne.Core.Models.V4;
using Xunit;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Connectors.Tandem.Tests.Mappers;

public class TandemMapperTests
{
    private const long Raw = 504921600L; // 2024-01-01T00:00:00Z
    private static readonly TandemTimeResolver Time = new(0);

    [Fact]
    public void CgmMapper_maps_reading_using_egv_timestamp()
    {
        var blob = TandemEventBuilder.ToBase64(
            new TandemEventBuilder(256, Raw + 600, seqNum: 5) // store time differs from EGV time
                .UInt16(4, 142)
                .UInt32(8, (uint)Raw));
        var events = TandemEventDecoder.Decode(blob);

        var glucose = new TandemCgmMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare).Map(events);

        glucose.Should().HaveCount(1);
        glucose[0].Mgdl.Should().Be(142);
        glucose[0].Timestamp.Should().Be(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        glucose[0].SyncIdentifier.Should().Be("tandem_cgm_5");
    }

    [Fact]
    public void CgmMapper_reports_low_sentinel_for_zero_precise_reading()
    {
        // A precise-status reading below the reportable range (display 0) is published as the
        // LOW sentinel 39, mirroring the Tandem Source frontend.
        var blob = TandemEventBuilder.ToBase64(
            new TandemEventBuilder(256, Raw, seqNum: 6).UInt16(4, 0).UInt32(8, (uint)Raw));

        new TandemCgmMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare).Map(TandemEventDecoder.Decode(blob))
            .Should().ContainSingle().Which.Mgdl.Should().Be(39);
    }

    [Theory]
    [InlineData(1, 0, 401, SensorRangeSide.Above)]
    [InlineData(2, 38, 39, SensorRangeSide.Below)]
    [InlineData(0, 0, 39, null)]
    [InlineData(0, 401, 401, null)]
    [InlineData(0, 40, 40, null)]
    [InlineData(0, 400, 400, null)]
    [InlineData(6, 39, 39, null)]
    public void CgmMapper_takes_the_side_of_the_sensors_range_from_the_pumps_status_and_never_from_the_value(
        ushort status, ushort display, double mgdl, SensorRangeSide? side)
    {
        var blob = TandemEventBuilder.ToBase64(
            new TandemEventBuilder(256, Raw, seqNum: 6).UInt16(2, status).UInt16(4, display).UInt32(8, (uint)Raw));

        var reading = new TandemCgmMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare)
            .Map(TandemEventDecoder.Decode(blob)).Should().ContainSingle().Subject;

        reading.Mgdl.Should().Be(mgdl);
        reading.OutsideSensorRange.Should().Be(side);
    }

    [Fact]
    public void CgmMapper_skips_zero_display_values_with_unknown_status()
    {
        // Status 6 ("Do Not Show" on G7) is neither precise nor special; with no usable display
        // value the reading is skipped rather than published as 0.
        var blob = TandemEventBuilder.ToBase64(
            new TandemEventBuilder(256, Raw, seqNum: 6).UInt16(2, 6).UInt16(4, 0).UInt32(8, (uint)Raw));

        new TandemCgmMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare).Map(TandemEventDecoder.Decode(blob))
            .Should().BeEmpty();
    }

    [Fact]
    public void BolusMapper_reassembles_bolus_with_carbs_and_calculation()
    {
        var completed = new TandemEventBuilder(20, Raw, seqNum: 100)
            .UInt16(0, 42)     // BolusID
            .UInt16(2, 3)      // CompletionStatus -> Completed
            .Float32(4, 1.5f)  // IOB
            .Float32(8, 2.5f)  // InsulinDelivered
            .Float32(12, 2.5f); // InsulinRequested
        var msg1 = new TandemEventBuilder(64, Raw, seqNum: 99)
            .UInt16(2, 42)     // BolusID
            .UInt16(4, 120)    // BG
            .UInt16(6, 30)     // CarbAmount
            .Float32(8, 1.5f)  // IOB
            .UInt32(12, 10000); // CarbRatio raw -> 10 g/u

        var events = TandemEventDecoder.Decode(TandemEventBuilder.ToBase64(completed, msg1));

        var result = new TandemBolusMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare).Map(events);

        result.Boluses.Should().ContainSingle();
        var bolus = result.Boluses[0];
        bolus.Insulin.Should().Be(2.5);
        bolus.BolusType.Should().Be(BolusType.Normal);
        bolus.SyncIdentifier.Should().Be("tandem_bolus_42");

        result.CarbIntakes.Should().ContainSingle();
        result.CarbIntakes[0].Carbs.Should().Be(30);
        result.CarbIntakes[0].CorrelationId.Should().Be(bolus.CorrelationId);
        new TandemBolusMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare).Map(events)
            .Boluses[0].CorrelationId.Should().Be(bolus.CorrelationId).And.NotBeNull("every sync names the same group");

        result.BolusCalculations.Should().ContainSingle();
        var calc = result.BolusCalculations[0];
        calc.CarbInput.Should().Be(30);
        calc.BloodGlucoseInput.Should().Be(120);
        calc.InsulinOnBoard.Should().BeApproximately(1.5, 1e-4);
        calc.CarbRatio.Should().BeApproximately(10, 1e-4);
    }

    [Fact]
    public void BasalMapper_spans_each_delivery_to_the_next()
    {
        var first = new TandemEventBuilder(279, Raw, seqNum: 1).UInt16(6, 1000); // 1000 mU/hr -> 1.0 U/hr
        var second = new TandemEventBuilder(279, Raw + 300, seqNum: 2).UInt16(6, 500);
        var events = TandemEventDecoder.Decode(TandemEventBuilder.ToBase64(first, second));
        var windowEnd = Time.ToUtc(Raw + 600);

        var basals = new TandemBasalMapper(NullLogger.Instance, TandemPumpClock.Of(Time, [], []), TandemTestPump.Bare)
            .Map(events, windowEnd, ignoreZeroUnitBasal: false).Spans;

        basals.Should().HaveCount(2);
        basals[0].Rate.Should().Be(1.0);
        basals[0].EndTimestamp.Should().Be(Time.ToUtc(Raw + 300));
        basals[1].Rate.Should().Be(0.5);
        basals[1].EndTimestamp.Should().Be(windowEnd);
    }

    private static TandemPumpEvent Ev(int code, int sequence, string properties, int group = 0, string at = "2026-05-14T10:00:00") =>
        TandemEventDecoder.Decode(JsonSerializer.Deserialize<TandemPumpLogEvent>(
            $$$"""{"eventCode": {{{code}}}, "sequenceGroup": {{{group}}}, "sequenceNumber": {{{sequence}}}, "pumpDateTime": "{{{at}}}", "eventProperties": {{{properties}}}}""")!);

    private static readonly TandemPumpClock Clock = TandemPumpClock.Of(Time, [], []);

    [Theory]
    [InlineData(1, 0, 401)]
    [InlineData(0, 39, 39)]
    [InlineData(0, 40, 40)]
    [InlineData(0, 400, 400)]
    [InlineData(0, 450, 401)]
    public void A_reading_outside_40_to_400_is_39_or_401_and_one_at_either_limit_is_as_measured(int status, int display, double mgdl)
    {
        var reading = Ev(399, 1, $$"""{"glucoseValueStatus": {{status}}, "currentGlucoseDisplayValue": {{display}}}""");

        new TandemCgmMapper(NullLogger.Instance, Clock, TandemTestPump.Bare).Map([reading])
            .Should().ContainSingle().Which.Mgdl.Should().Be(mgdl);
    }

    [Fact]
    public void A_field_the_event_leaves_out_is_unknown()
    {
        new TandemCgmMapper(NullLogger.Instance, Clock, TandemTestPump.Bare)
            .Map([Ev(399, 1, """{"glucoseValueStatus": 0, "currentGlucoseDisplayValue": 120}""")])
            .Should().ContainSingle().Which.TrendRate.Should().BeNull();
        StatusOf(Ev(81, 1, """{"batteryChargePercentMSBRaw": 15, "batteryChargePercentLSBRaw": 0, "batteryLipoMilliVolts": 3850}"""))
            .Pump!.Iob!.Iob.Should().BeNull();
    }

    private static TandemBolusResult MapBolus(params TandemPumpEvent[] events) =>
        new TandemBolusMapper(NullLogger.Instance, Clock, TandemTestPump.Bare).Map(events);

    private const string Completion = """{"bolusId": 7, "completionStatus": 3, "insulinDelivered": 2, "insulinRequested": 2}""";

    [Theory]
    [InlineData(0, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(6, true)]
    public void A_bolus_the_pump_decided_on_is_automatic(int options, bool automatic) =>
        MapBolus(Ev(65, 1, $$"""{"bolusId": 7, "options": {{options}}, "standardPercent": 100}"""), Ev(20, 2, Completion))
            .Boluses.Should().ContainSingle().Which.Automatic.Should().Be(automatic);

    [Theory]
    [InlineData(0, 0, BolusType.Square)]
    [InlineData(1, 1, BolusType.Dual)]
    [InlineData(25, 1, BolusType.Dual)]
    [InlineData(null, 1, BolusType.Dual)]
    public void An_extended_bolus_is_square_only_when_the_pump_says_nothing_is_given_at_once(int? percentNow, int unitsNow, BolusType type)
    {
        List<TandemPumpEvent> events =
        [
            Ev(20, 2, $$"""{"bolusId": 7, "completionStatus": 3, "insulinDelivered": {{unitsNow}}, "insulinRequested": {{unitsNow}}}"""),
            Ev(21, 3, """{"bolusId": 7, "completionStatus": 3, "insulinDelivered": 3, "insulinRequested": 3}"""),
        ];
        if (percentNow is { } percent)
            events.Add(Ev(65, 1, $$"""{"bolusId": 7, "options": 5, "standardPercent": {{percent}}, "duration": 120}"""));

        MapBolus([.. events]).Boluses.Should().ContainSingle().Which.BolusType.Should().Be(type);
    }

    [Fact]
    public void A_correction_with_no_bg_or_carbs_entered_has_neither_and_no_duration_and_is_linked_to_its_calculation()
    {
        var result = MapBolus(
            Ev(64, 1, """{"bolusId": 7, "bolusType": 3, "carbAmount": 0, "bg": 0, "iob": 1.5}"""),
            Ev(65, 2, """{"bolusId": 7, "options": 4, "standardPercent": 100, "duration": 0}"""),
            Ev(20, 3, Completion));

        var bolus = result.Boluses.Should().ContainSingle().Subject;
        var calculation = result.BolusCalculations.Should().ContainSingle().Subject;
        bolus.Duration.Should().BeNull();
        calculation.BloodGlucoseInput.Should().BeNull();
        calculation.CarbInput.Should().BeNull();
        calculation.CorrelationId.Should().NotBeNull().And.Be(bolus.CorrelationId);
    }

    [Fact]
    public void A_calculation_known_only_by_its_last_message_keeps_its_carb_insulin()
    {
        var result = MapBolus(
            Ev(66, 1, """{"bolusId": 7, "foodBolusSize": 2.5, "correctionBolusSize": 0, "totalBolusSize": 2.5}"""), Ev(20, 2, Completion));

        var calculation = result.BolusCalculations.Should().ContainSingle().Subject;
        calculation.InsulinRecommendationForCarbs.Should().Be(2.5);
        calculation.BloodGlucoseInput.Should().BeNull();
    }

    [Fact]
    public void A_bolus_with_no_request_message_has_no_carbs()
    {
        var result = MapBolus(Ev(20, 1, Completion));

        result.Boluses.Should().ContainSingle();
        result.CarbIntakes.Should().BeEmpty();
    }

    [Fact]
    public void One_gram_of_carbs_is_stored_with_its_bolus_and_its_calculation()
    {
        var result = MapBolus(Ev(64, 1, """{"bolusId": 7, "carbAmount": 1}"""), Ev(20, 2, Completion));

        result.CarbIntakes.Should().ContainSingle().Which.Carbs.Should().Be(1);
        result.BolusCalculations.Should().ContainSingle().Which.CarbInput.Should().Be(1);
    }

    [Fact]
    public void The_notes_of_a_bolus_say_that_the_person_declined_the_correction() =>
        MapBolus(Ev(65, 1, """{"bolusId": 7, "options": 4, "standardPercent": 100, "declinedCorrection": 1}"""), Ev(20, 2, Completion))
            .Boluses.Should().ContainSingle().Which.AdditionalProperties!["notes"].Should().Be("BLE Standard Bolus (Declined Correction)");

    [Fact]
    public void A_bolus_that_was_requested_and_not_completed_gives_no_record()
    {
        var result = MapBolus(Ev(64, 1, """{"bolusId": 7, "bolusType": 3, "carbAmount": 45, "bg": 151, "iob": 1.5}"""));

        result.Boluses.Should().BeEmpty();
        result.WithoutAmount.Should().BeEmpty();
        result.CarbIntakes.Should().BeEmpty();
        result.BolusCalculations.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"bolusId": 6, "carbAmount": 45}""")]
    [InlineData("""{"carbAmount": 45}""")]
    public void A_request_never_completed_or_with_no_bolus_id_hides_no_bolus_after_it(string request) =>
        MapBolus(Ev(64, 1, request), Ev(20, 2, Completion))
            .Boluses.Should().ContainSingle().Which.Insulin.Should().Be(2);

    private static List<double?> RatesOf(bool ignoreZero, params TandemPumpEvent[] events) =>
        [.. new TandemBasalMapper(NullLogger.Instance, Clock, TandemTestPump.Bare)
            .Map(events, new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc), ignoreZero).Spans.Select(span => span.Rate)];

    [Theory]
    [InlineData(10, 0.01)]
    [InlineData(50, 0.05)]
    [InlineData(10_000, 10)]
    public void Ignoring_zero_basal_keeps_a_rate_of_a_hundredth_of_a_unit_and_more(int milliunits, double kept) =>
        RatesOf(ignoreZero: true, Ev(279, 1, $$"""{"commandedRateSource": 1, "commandedRate": {{milliunits}}}""")).Should().Equal(kept);

    [Fact]
    public void A_known_rate_replaced_within_the_second_is_kept() =>
        RatesOf(
            ignoreZero: false,
            Ev(279, 1, """{"commandedRateSource": 1, "commandedRate": 1000}"""),
            Ev(279, 2, """{"commandedRateSource": 2, "commandedRate": 500}""")).Should().Equal(1.0, 0.5);

    private static DeviceStatus StatusOf(params TandemPumpEvent[] events) =>
        new TandemDeviceStatusMapper(NullLogger.Instance, Clock, TandemTestPump.Bare).Map(events).Should().ContainSingle().Subject;

    [Theory]
    [InlineData(14, 0, 0)]
    [InlineData(14, 192, 25)]
    [InlineData(15, 128, 50)]
    [InlineData(17, 0, 100)]
    public void The_battery_is_read_from_its_two_bytes_and_the_voltage_from_millivolts(int high, int low, int percent)
    {
        var pump = StatusOf(Ev(81, 1, $$"""{"batteryChargePercentMSBRaw": {{high}}, "batteryChargePercentLSBRaw": {{low}}, "batteryLipoMilliVolts": 3850}""")).Pump!;

        pump.Battery!.Percent.Should().Be(percent);
        pump.Battery.Voltage.Should().Be(3.85);
    }

    [Fact]
    public void The_newest_status_is_the_last_the_pump_logged_whatever_its_clock_or_number()
    {
        var status = StatusOf(
            Ev(81, 900, """{"iob": 1}""", group: 0, at: "2026-05-14T12:00:00"),
            Ev(81, 5, """{"iob": 2}""", group: 1, at: "2026-05-14T09:00:00"),
            Ev(81, 4, """{"iob": 3}""", group: 1, at: "2026-05-14T10:00:00"));

        status.Pump!.Iob!.Iob.Should().Be(2);
    }

    [Theory]
    [InlineData(5, """{"alarmId": 2}""", SystemEventType.Alarm, SystemEventCategory.Pump, "OCCLUSION_ALARM")]
    [InlineData(6, """{"malfId": 9}""", SystemEventType.Hazard, SystemEventCategory.Pump, "Malfunction")]
    [InlineData(171, """{"dalertId": 3}""", SystemEventType.Warning, SystemEventCategory.Cgm, "CGM Alert (CGM Low)")]
    [InlineData(460, """{"dalertId": 3}""", SystemEventType.Warning, SystemEventCategory.Cgm, "Libre CGM Alert (CGM Low)")]
    public void An_alarm_a_malfunction_and_a_cgm_alert_are_told_as_what_they_are(
        int code, string properties, SystemEventType type, SystemEventCategory category, string description)
    {
        var record = new TandemSystemEventMapper(NullLogger.Instance, Clock, TandemTestPump.Bare).Map([Ev(code, 1, properties)])
            .Should().ContainSingle().Subject;

        record.EventType.Should().Be(type);
        record.Category.Should().Be(category);
        record.Description.Should().Be(description);
    }

    [Theory]
    [InlineData(5, """{"alarmId": 23}""")]
    [InlineData(171, """{"dalertId": 31}""")]
    [InlineData(460, """{"dalertId": 31}""")]
    public void A_second_reminder_to_resume_and_a_cgm_alert_of_an_unknown_kind_give_no_event(int code, string properties) =>
        new TandemSystemEventMapper(NullLogger.Instance, Clock, TandemTestPump.Bare).Map([Ev(code, 1, properties)]).Should().BeEmpty();

    [Fact]
    public void A_tubing_fill_tells_the_units_it_was_primed_with() =>
        new TandemDeviceEventMapper(NullLogger.Instance, Clock, TandemTestPump.Bare).Map([Ev(63, 1, """{"primeSize": 12.5}""")])
            .Should().ContainSingle().Which.Notes.Should().Be("Tubing Filled (12.5u primed)");

    [Fact]
    public void A_cartridge_fill_with_no_insulin_volume_tells_the_older_field() =>
        new TandemDeviceEventMapper(NullLogger.Instance, Clock, TandemTestPump.Bare).Map([Ev(33, 1, """{"insulinVolume": 0, "v2Volume": 200}""")])
            .Should().ContainSingle().Which.Notes.Should().Be("Cartridge Filled (200u filled)");
}
