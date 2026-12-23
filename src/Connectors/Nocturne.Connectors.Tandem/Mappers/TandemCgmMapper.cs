using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Tandem.Mappers;

/// <summary>
/// Maps decoded CGM data events (Dexcom G6/G7, Libre 2/3) to <see cref="SensorGlucose"/> records.
/// Mirrors <c>tconnectsync</c>'s <c>process_cgm_reading.py</c>: each reading is timestamped by its
/// embedded EGV timestamp (which is correct for back-filled readings) rather than the event's
/// store time, and out-of-range readings are reported as the Nightscout LOW/HIGH sentinels.
/// </summary>
/// <remarks>
/// An EGV timestamp later than the event's store time by more than the clock tolerance is not
/// believed (<see cref="ReadingAt"/>): the pump cannot store a reading before it was taken, and the
/// store time is what bounds a published record by now.
/// </remarks>
public sealed class TandemCgmMapper(ILogger logger, TandemPumpClock clock, TandemPumpKey pump)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<TandemConnectorConfiguration>();

    // Sentinels for out-of-range readings, mirroring the Tandem Source frontend's
    // CgmBuilder.determineGlucoseValue (via tconnectsync's determine_glucose_value).
    private const double GlucoseLimitLow = 40;
    private const double GlucoseLimitHigh = 400;
    private const double GlucoseValueLow = 39;
    private const double GlucoseValueHigh = 401;

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TandemPumpClock _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    public List<SensorGlucose> Map(IEnumerable<TandemPumpEvent> events)
    {
        var records = new List<SensorGlucose>();

        foreach (var ev in events)
        {
            if (ResolveGlucoseValue(ev) is not { } glucose)
                continue;

            var (timestamp, utcOffset) = ReadingAt(ev, _clock).At;

            records.Add(new SensorGlucose
            {
                Timestamp = timestamp,
                UtcOffset = utcOffset,
                Device = TandemMapHelpers.Source,
                SyncIdentifier = LegacyIds.Of("cgm", TandemMapHelpers.EventKey(pump, ev)),
                LegacyId = LegacyIds.Of("cgm", TandemMapHelpers.EventKey(pump, ev)),
                Mgdl = glucose.Mgdl,
                OutsideSensorRange = glucose.Outside,
                TrendRate = ev.Num("Rate"),
            });
        }

        _logger.LogDebug("Mapped {Count} Tandem CGM readings", records.Count);
        return records;
    }

    /// <summary>
    /// When the reading in <paramref name="ev"/> was taken, and whether it carried an EGV timestamp that
    /// was not believed, so the store time stands in for it.
    /// </summary>
    public static (TimelineInstant At, bool EgvRejected) ReadingAt(TandemPumpEvent ev, TandemPumpClock clock)
    {
        var stored = clock.Resolve(ev);
        if (ev.Raw("EGV TimeStamp") is not { } egvSeconds || egvSeconds <= 0)
            return (stored, false);

        var egv = clock.Resolve(ev, egvSeconds);
        return egv.Utc > stored.Utc + DeviceClockSkew.Tolerance ? (stored, true) : (egv, false);
    }

    /// <summary>
    /// The value to publish for a reading: the LOW (39) / HIGH (401) sentinel for special or
    /// out-of-range statuses, the raw display value otherwise, or null to skip. The side
    /// of the sensor's range comes only from the pump's own special-high or special-low status: a precise
    /// status does not say it, whatever the value. The raw
    /// glucoseValueStatus values (0 precise, 1 special-high, 2 special-low) are consistent across
    /// the G6/G7/FSL2/FSL3 schemas even though each names its enum members differently.
    /// </summary>
    private static (double Mgdl, SensorRangeSide? Outside)? ResolveGlucoseValue(TandemPumpEvent ev)
    {
        var display = ev.Num("currentGlucoseDisplayValue") ?? 0;
        return ev.Raw("glucoseValueStatus") switch
        {
            1 => (GlucoseValueHigh, SensorRangeSide.Above),
            2 => (GlucoseValueLow, SensorRangeSide.Below),
            0 when display < GlucoseLimitLow => (GlucoseValueLow, null),
            0 when display > GlucoseLimitHigh => (GlucoseValueHigh, null),
            // Other/absent status with no usable display value (e.g. G7's "Do Not Show"): skip
            // rather than publish a 0 reading.
            _ when display <= 0 => null,
            _ => (display, null),
        };
    }
}
