using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Tandem.Mappers;

/// <summary>
/// Maps the newest Tandem daily-basal event in a window, by the pump's sequence, to a <see cref="DeviceStatus"/> snapshot
/// carrying pump battery and IOB. Mirrors <c>tconnectsync</c>'s <c>process_device_status.py</c>,
/// including its battery-charge-percent computation.
/// </summary>
public sealed class TandemDeviceStatusMapper(ILogger logger, TandemPumpClock clock, TandemPumpKey pump)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<TandemConnectorConfiguration>();

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TandemPumpClock _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    public List<DeviceStatus> Map(IEnumerable<TandemPumpEvent> events)
    {
        var latest = events
            .Where(e => e.Name == "LID_DAILY_BASAL")
            .OrderByDescending(e => (e.SequenceGroup, e.SeqNum))
            .FirstOrDefault();

        if (latest == null)
            return [];

        var (utc, utcOffset) = _clock.Resolve(latest);
        var batteryPercent = BatteryChargePercent(latest);
        var voltage = latest.Num("batteryLipoMilliVolts") is { } milliVolts and > 0 ? milliVolts / 1000.0 : (double?)null;

        var status = new DeviceStatus
        {
            // A status is stored under its id across the tenant, and two pumps can write the same
            // sequence numbers, so the id names the pump (its assignment id) as well as the event. It stays
            // unqualified by the serial: a stored status already names the pump.
            Id = LegacyIds.Of("devicestatus", pump.AssignmentId, TandemMapHelpers.EventKey(latest.SequenceGroup, latest.SeqNum)),
            Device = TandemMapHelpers.Source,
            Mills = utc.ToMills(),
            CreatedAt = IsoTimestamp.Format(utc),
            UtcOffset = utcOffset,
            Pump = new PumpStatus
            {
                Manufacturer = "Tandem",
                Clock = IsoTimestamp.Format(utc),
                Battery = batteryPercent is null && voltage is null
                    ? null
                    : new PumpBattery
                    {
                        Percent = batteryPercent is { } charge ? (int)Math.Round(100 * charge) : null,
                        Voltage = voltage,
                    },
                Iob = new PumpIob { Iob = latest.Num("iob") },
            },
        };

        _logger.LogDebug("Mapped Tandem device status (battery {Percent:P0})", batteryPercent);
        return [status];
    }

    /// <summary>
    /// The id a status of <paramref name="dailyBasal"/> was stored under before its id named the pump.
    /// </summary>
    internal static string IdWithoutPump(TandemPumpEvent dailyBasal) =>
        LegacyIds.Of("devicestatus", TandemMapHelpers.EventKey(dailyBasal.SequenceGroup, dailyBasal.SeqNum));

    /// <summary>
    /// Battery charge percent from the MSB/LSB raw fields:
    /// (256·(MSB−14) + LSB) / (3·256). Ported from tconnectsync's transform.
    /// Null when a byte is missing, and for a charge below 0, which bytes the pump did not fill read as.
    /// </summary>
    private static double? BatteryChargePercent(TandemPumpEvent ev) =>
        ev.Raw("batteryChargePercentMSBRaw") is { } msb && ev.Raw("batteryChargePercentLSBRaw") is { } lsb
        && (256.0 * (msb - 14) + lsb) / (3.0 * 256) is var charge and >= 0
            ? charge
            : null;
}
