using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Models;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Mappers;

public class TandemDeviceStatusBatteryTests
{
    [Theory]
    [InlineData("\"batteryChargePercentMSBRaw\": 15, \"batteryChargePercentLSBRaw\": 128, \"batteryLipoMilliVolts\": 4000", 50, 4.0)]
    [InlineData("\"batteryChargePercentMSBRaw\": 14, \"batteryChargePercentLSBRaw\": 0, \"batteryLipoMilliVolts\": 3500", 0, 3.5)]
    [InlineData("\"batteryChargePercentMSBRaw\": 15, \"batteryChargePercentLSBRaw\": 0", 33, null)]
    [InlineData("\"batteryChargePercentLSBRaw\": 0, \"batteryLipoMilliVolts\": 4000", null, 4.0)]
    [InlineData("\"batteryChargePercentMSBRaw\": 15, \"batteryLipoMilliVolts\": 4000", null, 4.0)]
    [InlineData("\"batteryChargePercentMSBRaw\": 0, \"batteryChargePercentLSBRaw\": 0, \"batteryLipoMilliVolts\": 0", null, null)]
    public void A_battery_value_the_pump_did_not_give_is_unknown(string battery, int? percent, double? voltage)
    {
        var status = Map(battery).Pump!;

        status.Battery?.Percent.Should().Be(percent);
        status.Battery?.Voltage.Should().Be(voltage);
        (status.Battery is null).Should().Be(percent is null && voltage is null);
        status.Iob!.Iob.Should().Be(1.5);
    }

    private static Nocturne.Core.Models.DeviceStatus Map(string battery) =>
        new TandemDeviceStatusMapper(
                NullLogger.Instance, TandemPumpClock.Of(new TandemTimeResolver(0), [], []), TandemTestPump.Bare)
            .Map([TandemEventDecoder.Decode(JsonSerializer.Deserialize<TandemPumpLogEvent>(
                $$$"""{"eventCode": 81, "sequenceNumber": 1, "pumpDateTime": "2026-05-14T00:00:00", "eventProperties": {"iob": 1.5, {{{battery}}}}}""")!)])
            .Single();
}
